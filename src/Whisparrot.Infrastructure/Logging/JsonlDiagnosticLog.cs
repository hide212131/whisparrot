using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Whisparrot.Core;

namespace Whisparrot.Infrastructure.Logging;

/// <summary>
/// ローカル診断の JSON Lines 書き出し（docs/design-reliability.md §4）。ユーザー別のローカルデータ領域に、1 MiB × 3 世代・最長 7 日で保存する。
/// 呼び出し元は有界キューへ渡すだけで塞がれない。書き込み不可・キュー超過でも例外を投げず、間引きが起きたら復帰後に件数を一行で残す。
/// 記録項目は許可リストで固定し、本文・文脈・音声・クリップボード内容・ウィンドウ名・パス・例外の自由文を持てない
/// （<see cref="DiagnosticEntry"/> にそれらのフィールドが無く、文字列は固定形式の識別子だけを通す）。
/// 履歴機能・外部送信とは独立したローカル診断で、設定ファイルには何も書かない。
/// </summary>
public sealed partial class JsonlDiagnosticLog : IDiagnosticLog, IDisposable
{
    public const int Schema = 1;

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex Token();

    [GeneratedRegex("^[a-z0-9_-]{1,32}$")]
    private static partial Regex Short();

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex SessionIdPattern();

    private readonly string _directory;
    private readonly string _build;
    private readonly string _prefix;
    private readonly long _maxFileBytes;
    private readonly int _generations;
    private readonly TimeSpan _maxAge;
    private readonly Func<DateTime> _utcNow;
    private readonly Channel<object> _queue;
    private readonly Thread _thread;
    private readonly Mutex _mutex;
    private long _dropped;
    private bool _disposed;

    public JsonlDiagnosticLog(string directory, string build, string component = "standalone", long maxFileBytes = 1024 * 1024, int generations = 3,
        TimeSpan? maxAge = null, int queueCapacity = 1024, Func<DateTime>? utcNow = null)
    {
        _directory = directory;
        _build = Token().IsMatch(build.ToLowerInvariant().Replace('.', '_').Replace('-', '_')) ? build : "unknown";
        _prefix = $"diag-{component}";
        _maxFileBytes = maxFileBytes;
        _generations = Math.Max(1, generations);
        _maxAge = maxAge ?? TimeSpan.FromDays(7);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _queue = Channel.CreateBounded<object>(new BoundedChannelOptions(Math.Max(1, queueCapacity))
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
        // 同じユーザー内の複数プロセス（エンジン・単体）の書き込みとローテーションを直列化する。
        _mutex = new Mutex(false, $"Local\\whisparrot-diag-{_prefix}");
        _thread = new Thread(Run) { IsBackground = true, Name = "whisparrot-diag" };
        _thread.Start();
    }

    /// <summary>間引き（キュー超過・書き込み失敗）の未報告件数。</summary>
    public long PendingDropped => Interlocked.Read(ref _dropped);

    public void Write(DiagnosticEntry entry)
    {
        if (_disposed || !_queue.Writer.TryWrite(entry)) Interlocked.Increment(ref _dropped);
    }

    /// <summary>テスト用: ここまでに渡した記録が書き終わるまで待つ。</summary>
    public Task FlushAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(tcs)) tcs.TrySetResult();
        return tcs.Task;
    }

    private void Run()
    {
        var reader = _queue.Reader;
        try
        {
            while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var item))
                {
                    if (item is TaskCompletionSource tcs) { tcs.TrySetResult(); continue; }
                    if (item is DiagnosticEntry e) Append(e);
                }
            }
        }
        catch { /* 診断は録音・回収を止めない */ }
    }

    private void Append(DiagnosticEntry e)
    {
        try
        {
            var lines = new List<byte[]>();
            // 間引きの報告は復帰後（書き込みに成功する見込みがあるとき）に一行で残す。
            var dropped = Interlocked.Read(ref _dropped);
            lines.Add(Serialize(e));
            if (dropped > 0)
                lines.Add(Serialize(new DiagnosticEntry(e.Component, e.SessionId, e.ElapsedMs, "log", "dropped", QueueDepth: (int)Math.Min(dropped, int.MaxValue))));
            WriteLines(lines);
            if (dropped > 0) Interlocked.Add(ref _dropped, -dropped);
        }
        catch
        {
            Interlocked.Increment(ref _dropped); // 書き込み不可。次に書けたときに件数を出す
        }
    }

    private void WriteLines(List<byte[]> lines)
    {
        var locked = false;
        try
        {
            try { locked = _mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { locked = true; }
            if (!locked) throw new IOException("lock");
            Directory.CreateDirectory(_directory);
            var path = PathOf(0);
            foreach (var line in lines)
            {
                var size = File.Exists(path) ? new FileInfo(path).Length : 0;
                if (size > 0 && size + line.Length > _maxFileBytes) Rotate();
                using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                fs.Write(line, 0, line.Length);
            }
        }
        finally
        {
            if (locked) { try { _mutex.ReleaseMutex(); } catch { } }
        }
    }

    private string PathOf(int generation) => Path.Combine(_directory, generation == 0 ? $"{_prefix}.jsonl" : $"{_prefix}.{generation}.jsonl");

    private void Rotate()
    {
        var last = PathOf(_generations - 1);
        if (File.Exists(last)) File.Delete(last);
        for (var g = _generations - 2; g >= 0; g--)
        {
            var from = PathOf(g);
            if (File.Exists(from)) File.Move(from, PathOf(g + 1), overwrite: true);
        }
        PurgeOld();
    }

    private void PurgeOld()
    {
        var limit = _utcNow() - _maxAge;
        for (var g = 0; g < _generations; g++)
        {
            var p = PathOf(g);
            try { if (File.Exists(p) && File.GetLastWriteTimeUtc(p) < limit) File.Delete(p); }
            catch { /* 次回に回す */ }
        }
    }

    /// <summary>許可リストの項目だけを、固定形式の値で一行にする。形式に合わない文字列は書かない（reason は unknown_code に集約）。</summary>
    internal byte[] Serialize(DiagnosticEntry e)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("schema", Schema);
            w.WriteString("utc", _utcNow().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
            w.WriteNumber("elapsed_ms", Math.Max(0, e.ElapsedMs));
            w.WriteString("component", Token().IsMatch(e.Component) ? e.Component : "unknown");
            w.WriteString("build", _build);
            w.WriteString("session_id", SessionIdPattern().IsMatch(e.SessionId) ? e.SessionId : "");
            if (e.Seq is { } seq) w.WriteNumber("seq", seq);
            if (e.Attempt is { } attempt) w.WriteNumber("attempt", attempt);
            w.WriteString("stage", Token().IsMatch(e.Stage) ? e.Stage : "unknown");
            w.WriteString("outcome", Token().IsMatch(e.Outcome) ? e.Outcome : "unknown");
            if (e.Reason is not null) w.WriteString("reason", RecoveryCodes.Normalize(e.Reason));
            if (e.Effect is not null && Token().IsMatch(e.Effect)) w.WriteString("effect", e.Effect);
            if (e.Route is not null && Short().IsMatch(e.Route)) w.WriteString("route", e.Route);
            if (e.DeadlineKind is not null && Token().IsMatch(e.DeadlineKind)) w.WriteString("deadline_kind", e.DeadlineKind);
            if (e.BudgetMs is { } budget) w.WriteNumber("budget_ms", budget);
            if (e.StageMs is { } stage) w.WriteNumber("stage_ms", stage);
            if (e.QueueDepth is { } depth) w.WriteNumber("queue_depth", depth);
            if (e.OsError is { } os) w.WriteNumber("os_error", os);
            w.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.Writer.TryComplete();
        try { _thread.Join(TimeSpan.FromSeconds(2)); } catch { }
        _mutex.Dispose();
    }
}
