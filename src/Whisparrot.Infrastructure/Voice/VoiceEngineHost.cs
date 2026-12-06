using System.IO.Pipes;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Hane;

namespace Whisparrot.Infrastructure.Voice;

/// <summary>Hane から匿名パイプで一度だけ渡される接続情報（設計 §2.1）。トークンは引数・環境変数に載せない。</summary>
public sealed record VoiceHandoff(string PipeName, string Token, int ParentPid)
{
    public static async Task<VoiceHandoff?> ReadAsync(Stream stream, CancellationToken ct)
    {
        JsonObject o;
        try { o = await HaneWire.ReadAsync(stream, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or HaneWire.FrameException or EndOfStreamException or ObjectDisposedException) { return null; }
        var name = o["pipeName"] is JsonValue n && n.TryGetValue<string>(out var ns) ? ns : null;
        var token = o["token"] is JsonValue t && t.TryGetValue<string>(out var ts) ? ts : null;
        var pid = o["parentPid"] is JsonValue p && p.TryGetValue<int>(out var pi) ? pi : 0;
        return VoiceProtocol.IsPipeName(name) && VoiceProtocol.IsToken(token) && pid > 0 ? new VoiceHandoff(name!, token!, pid) : null;
    }
}

public sealed class VoiceEngineOptions
{
    /// <summary>フレーム 1 件の書き込み期限。超えたら接続を失ったものとして静かに終了する。</summary>
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>接続から <c>hello.ok</c> を受けるまでの期限。</summary>
    public TimeSpan HelloTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>接続先パイプのサーバー側 PID。Windows 以外（テスト）では差し替える。</summary>
    public Func<NamedPipeClientStream, uint?> ServerPid { get; init; } = static p => HaneNative.ServerProcessId(p.SafePipeHandle);

    public int OwnPid { get; init; } = Environment.ProcessId;

    /// <summary><c>capture.begin</c> を録音へ渡す直前に呼ぶ。設定をセッション開始時の状態へ固定するために使う（設計 §6）。</summary>
    public Action? BeforeCapture { get; init; }

    /// <summary>
    /// 認識の子プロセスを回収する。セッションが終わるたび（<c>session.end</c> を出した後・取消・切断を含む）と、接続が終わるときに呼ぶ。
    /// 何度呼んでも効果は重ならない。次の <c>capture.begin</c> は直前の回収が終わってから受け付ける。
    /// </summary>
    public Func<Task>? ReleaseRecognizer { get; init; }

    /// <summary><c>hello.ok</c> を受けて録音制御を受け付け始めた直後に呼ぶ（接続ごとに一度）。認識の先行準備に使う。接続・ハンドシェイクを待たせないので、重い処理は背景で行うこと。</summary>
    public Action? OnHandshake { get; init; }

    /// <summary>
    /// ローカル診断（設計 B §2・§3）。接続の拒否・契約違反・書き込み期限切れ・接続喪失・送れなかったイベントを固定コードで記録する。
    /// 記録するのは接続段階・sessionId・件数・経過時間だけで、本文・文脈・接続先・トークンは含めない。書き込みの成功は Hane の受信確認ではなく、書き込み成功を受信として扱わない。
    /// </summary>
    public IDiagnosticLog Diagnostics { get; init; } = NullDiagnosticLog.Instance;
}

/// <summary>
/// エンジン側の接続（設計 §2）。親（Hane）の専用パイプへつなぎ、サーバー PID を親と照合してから <c>hello</c> を送り、<c>hello.ok</c> の後にだけ録音制御を受ける。
/// エンジン → Hane は区間イベント、Hane → エンジンは <c>capture.begin / stop / cancel</c> だけ。切断・契約違反・書き込み期限切れでは録音を解放して静かに終わる（終了コード 0）。
/// 認証前の失敗は録音を始めず終了コード <see cref="ExitHandshake"/>。
/// </summary>
public sealed class VoiceEngineHost(SessionCoordinator coordinator, VoiceEngineOptions? options = null)
{
    public const int ExitOk = 0;
    public const int ExitHandshake = 2;

    private readonly VoiceEngineOptions _o = options ?? new();
    private readonly Channel<Outgoing> _outbox = Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });
    private readonly long _startTs = System.Diagnostics.Stopwatch.GetTimestamp();
    private int _pending; // 積んだが書き終えていないフレームの数（診断のキュー深さ）

    /// <summary>送信待ちのフレーム。<paramref name="Ts"/> は積んだ時刻（キュー滞留の計測用）。</summary>
    private readonly record struct Outgoing(JsonObject Frame, long Ts);
    private EventSink? _active; // 読み取りスレッドとコーディネーターのスレッドの両方から見る
    private Task _release = Task.CompletedTask; // 直近のセッション終了時の回収（_lock の下で読み書きする）
    private readonly object _lock = new();

    private static long MsSince(long ts) => (long)((System.Diagnostics.Stopwatch.GetTimestamp() - ts) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

    private void Log(string sessionId, string stage, string outcome, string? reason = null, long? sinceTs = null, long? stageMs = null, long? budgetMs = null, int? queueDepth = null, int? seq = null)
    {
        try { _o.Diagnostics.Write(new DiagnosticEntry("engine", sessionId, MsSince(sinceTs ?? _startTs), stage, outcome, reason, seq, StageMs: stageMs, BudgetMs: budgetMs, QueueDepth: queueDepth)); }
        catch { /* 診断の失敗で接続・録音を止めない */ }
    }

    public async Task<int> RunAsync(VoiceHandoff handoff, CancellationToken ct)
    {
        using var pipe = new NamedPipeClientStream(".", handoff.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Anonymous);
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(_o.HelloTimeout);
            await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            Log("", "link", "hello_failed", ex is OperationCanceledException or TimeoutException ? RecoveryCodes.HelloTimeout : RecoveryCodes.ConnectFailed, budgetMs: (long)_o.HelloTimeout.TotalMilliseconds);
            return ExitHandshake;
        }

        // 接続先が親でなければトークンを送らない。
        if (_o.ServerPid(pipe) != (uint)handoff.ParentPid)
        {
            Log("", "link", "hello_failed", RecoveryCodes.ServerMismatch);
            return ExitHandshake;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            using (var hello = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                hello.CancelAfter(_o.HelloTimeout);
                await HaneWire.WriteAsync(pipe, VoiceProtocol.Hello(handoff.Token, _o.OwnPid), hello.Token).ConfigureAwait(false);
                var reply = await HaneWire.ReadAsync(pipe, hello.Token).ConfigureAwait(false);
                if (VoiceProtocol.ParseCommand(reply)?.Type != "hello.ok")
                {
                    Log("", "link", "hello_failed", RecoveryCodes.HelloRejected);
                    return ExitHandshake;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or HaneWire.FrameException or OperationCanceledException or ObjectDisposedException)
        {
            Log("", "link", "hello_failed", ex is OperationCanceledException ? RecoveryCodes.HelloTimeout : RecoveryCodes.ConnectionLost, budgetMs: (long)_o.HelloTimeout.TotalMilliseconds);
            return ExitHandshake;
        }

        Log("", "link", "connected");
        var writer = Task.Run(() => WriteLoopAsync(pipe, cts));
        try
        {
            try { _o.OnHandshake?.Invoke(); } catch { /* 先行準備の失敗で接続を止めない */ }
            await ReadLoopAsync(pipe, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HaneWire.FrameException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            // どの終わり方でも録音を解放する（取消 → 以後のイベントは破棄される）。
            string? lost;
            lock (_lock) { lost = _active?.SessionId; _active = null; }
            coordinator.Cancel();
            _outbox.Writer.TryComplete();
            cts.Cancel();
            try { await writer.ConfigureAwait(false); } catch { }
            // 接続喪失後に送れなかったイベントは、ローカル終端として一度だけ記録する。書き込み成功は Hane の受信確認ではない。
            var unsent = 0;
            while (_outbox.Reader.TryRead(out _)) { unsent++; Interlocked.Decrement(ref _pending); }
            if (lost is not null) Log(lost, "link", "session_lost", RecoveryCodes.ConnectionLost);
            if (unsent > 0) Log(lost ?? "", "link", "events_unsent", RecoveryCodes.EventsUnsent, queueDepth: unsent);
            Log("", "link", "disconnected");
            await ReleaseRecognizerAsync().ConfigureAwait(false); // 認識の子を残さない
        }
        return ExitOk;
    }

    private async Task ReadLoopAsync(Stream pipe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var frame = await HaneWire.ReadAsync(pipe, ct).ConfigureAwait(false);
            var cmd = VoiceProtocol.ParseCommand(frame);
            if (cmd is null) { Log("", "link", "contract_violation", RecoveryCodes.ProtocolRejected); return; } // 契約違反: 閉じる
            switch (cmd.Type)
            {
                case "capture.begin":
                    EventSink sink;
                    lock (_lock)
                    {
                        if (_active is not null)
                        {
                            Log(cmd.SessionId!, "session", "begin_rejected", RecoveryCodes.SessionActive); // 同時に一セッション。契約違反として閉じる
                            return;
                        }
                        sink = _active = new EventSink(this, cmd.SessionId!);
                    }
                    await PendingReleaseAsync().ConfigureAwait(false); // 前のセッションの子が消えてから始める
                    try { _o.BeforeCapture?.Invoke(); } catch { /* 設定を読み直せなくても直前の固定値で続ける */ }
                    coordinator.BeginCapture(sink, cmd.Context, cmd.SessionId);
                    break;
                case "capture.stop":
                    if (IsActive(cmd.SessionId!)) coordinator.Stop(); // 終了済み・未知の ID は何もしない
                    else Log(cmd.SessionId!, "link", "stale_command", RecoveryCodes.UnknownSession);
                    break;
                case "capture.cancel":
                    if (IsActive(cmd.SessionId!)) coordinator.Cancel();
                    else Log(cmd.SessionId!, "link", "stale_command", RecoveryCodes.UnknownSession);
                    break;
                default:
                    Log("", "link", "contract_violation", RecoveryCodes.ProtocolRejected);
                    return; // 認証後の hello.ok など
            }
        }
    }

    private bool IsActive(string sessionId)
    {
        lock (_lock) return _active is { } a && a.SessionId == sessionId;
    }

    private async Task WriteLoopAsync(Stream pipe, CancellationTokenSource cts)
    {
        try
        {
            await foreach (var (frame, ts) in _outbox.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Interlocked.Decrement(ref _pending);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                timeout.CancelAfter(_o.WriteTimeout);
                try
                {
                    await HaneWire.WriteAsync(pipe, frame, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or HaneWire.FrameException or ObjectDisposedException)
                {
                    // 書き込み期限切れと接続喪失を区別する。どちらもこのフレームは Hane に届いたか分からない（書き込み成功も受信確認ではない）。
                    var deadline = ex is OperationCanceledException && !cts.IsCancellationRequested;
                    Log(SessionOf(frame), "link", "write_failed", deadline ? RecoveryCodes.WriteDeadline : RecoveryCodes.ConnectionLost,
                        stageMs: MsSince(ts), budgetMs: (long)_o.WriteTimeout.TotalMilliseconds, queueDepth: Volatile.Read(ref _pending), seq: SeqOf(frame));
                    throw;
                }
                var waited = MsSince(ts);
                if ((string?)frame["type"] == "session.end") Log(SessionOf(frame), "link", "end_written", stageMs: waited, queueDepth: Volatile.Read(ref _pending)); // 積んでから書き終えるまで
                else if (waited >= SlowFrameMs) Log(SessionOf(frame), "link", "frame_slow", stageMs: waited, queueDepth: Volatile.Read(ref _pending), seq: SeqOf(frame));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or HaneWire.FrameException or ObjectDisposedException)
        {
            cts.Cancel(); // 書けない: 接続を失ったものとして読み取りを止める
        }
    }

    private const long SlowFrameMs = 1000;

    private static string SessionOf(JsonObject frame) => frame["sessionId"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static int? SeqOf(JsonObject frame) => frame["seq"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

    private void Release(EventSink sink)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_active, sink)) return;
            _release = StartRelease(); // 次の capture.begin はこの回収を待つ（_active を空ける前に記録する）
            _active = null;
        }
    }

    private Task StartRelease()
    {
        try { return _o.ReleaseRecognizer?.Invoke() ?? Task.CompletedTask; }
        catch { return Task.CompletedTask; }
    }

    private async Task PendingReleaseAsync()
    {
        Task pending;
        lock (_lock) pending = _release;
        try { await pending.ConfigureAwait(false); } catch { }
    }

    private async Task ReleaseRecognizerAsync()
    {
        try { await PendingReleaseAsync().ConfigureAwait(false); } catch { }
        try { await StartRelease().ConfigureAwait(false); } catch { }
    }

    /// <summary>1 セッション分のイベント。<c>eventNo</c> は 1 から連続し、<c>session.end</c> の後は何も出さない。コーディネーターのスレッドからだけ呼ばれる。</summary>
    private sealed class EventSink(VoiceEngineHost host, string sessionId) : ISegmentSink
    {
        private int _eventNo;
        private bool _ended;
        private bool _dropLogged;
        private readonly long _startTs = System.Diagnostics.Stopwatch.GetTimestamp();

        public string SessionId { get; } = sessionId;

        public void SessionStarted() => Send(new JsonObject { ["type"] = "session.start" });

        public void RawSegment(int seq, RawStatus status, string? text, bool polishPending, string? code)
        {
            var o = new JsonObject { ["type"] = "segment.raw", ["seq"] = seq };
            switch (status)
            {
                case RawStatus.Ok:
                    o["status"] = "ok";
                    o["text"] = text;
                    o["polish"] = polishPending ? "pending" : "off";
                    break;
                case RawStatus.Silent:
                    o["status"] = "silent";
                    break;
                default:
                    o["status"] = "failed";
                    o["code"] = code;
                    break;
            }
            Send(o);
        }

        public void PolishedSegment(int seq, string? text, string? code)
        {
            var o = new JsonObject { ["type"] = "segment.polished", ["seq"] = seq };
            if (text is not null) { o["status"] = "ok"; o["text"] = text; }
            else { o["status"] = "failed"; o["code"] = code; }
            Send(o);
        }

        public void SessionEnded(EndStatus status, int lastSeq, string? code)
        {
            var o = new JsonObject { ["type"] = "session.end", ["status"] = VoiceProtocol.EndStatusName(status), ["lastSeq"] = lastSeq };
            if (code is not null) o["code"] = code;
            Send(o);
            _ended = true;
            host.Release(this);
        }

        private void Send(JsonObject o)
        {
            if (_ended) return;
            o["sessionId"] = SessionId;
            o["eventNo"] = ++_eventNo;
            Interlocked.Increment(ref host._pending);
            if (host._outbox.Writer.TryWrite(new Outgoing(o, System.Diagnostics.Stopwatch.GetTimestamp()))) return;
            Interlocked.Decrement(ref host._pending);
            // 接続を失って送れない。ローカル終端として一度だけ記録する。
            if (_dropLogged) return;
            _dropLogged = true;
            host.Log(SessionId, "link", "event_dropped", RecoveryCodes.ConnectionLost, sinceTs: _startTs, seq: SeqOf(o));
        }
    }
}
