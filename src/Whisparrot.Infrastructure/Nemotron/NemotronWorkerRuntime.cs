using System.Security.Cryptography;
using System.Text;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Infrastructure.Nemotron;

/// <summary>
/// 設計 §4 の Nemotron ワーカーの展開。exe にリソース（<c>nemo/&lt;相対パス&gt;</c>）として埋め込んだ ASR ワーカー・DLL・ライセンス文書を
/// <c>%LOCALAPPDATA%\whisparrot\runtime\&lt;version&gt;\&lt;rid&gt;\nemo-worker-&lt;内容ハッシュ12桁&gt;\</c> へ検証して展開し、ワーカーの絶対パスを返す。
/// <para>
/// 未完成の展開物を参照させないため、展開は同じ親の一時ディレクトリへ全ファイルを書き、ハッシュを読み直して確認し、完了マーカーを書いてから
/// ディレクトリごとリネームで確定する。既存の確定済みディレクトリは、マーカーと全ファイルのサイズ・SHA-256 が揃うときだけ再利用する
/// （欠け・改変は作り直す）。同時起動は先に確定した方に合流する。使用中の旧ディレクトリは、実行ファイルを消せたものだけを回収する。
/// </para>
/// </summary>
public sealed class NemotronWorkerRuntime
{
    public const string ResourcePrefix = "nemo/";
    public const string WorkerFileName = "nemo-speech-worker.exe";
    internal const string DirPrefix = "nemo-worker-";
    internal const string MarkerFileName = ".complete";
    private static readonly TimeSpan StaleTempAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(30);

    private readonly INativeResourceSource _source;
    private readonly string _cacheRoot;
    private readonly string _version;
    private readonly string _rid;
    private readonly object _gate = new();
    private string? _resolved;
    private DateTime _lastFailureUtc = DateTime.MinValue;

    public NemotronWorkerRuntime(INativeResourceSource source, string cacheRoot, string version, string rid)
    {
        _source = source;
        _cacheRoot = cacheRoot;
        _version = version;
        _rid = rid;
    }

    /// <summary>直近の展開失敗の理由（診断用。パスを含まない種別のみ）。</summary>
    public string? LastError { get; private set; }

    /// <summary>ワーカーが exe に埋め込まれている。</summary>
    public bool IsEmbedded => _source.Names.Contains(ResourcePrefix + WorkerFileName);

    private string RidDirectory => Path.Combine(_cacheRoot, _version, _rid);

    /// <summary>
    /// 展開済みワーカーの絶対パス。未展開なら展開する。埋め込まれていない・展開に失敗したときは null
    /// （失敗の直後は <see cref="RetryAfterFailure"/> の間は再試行しない）。繰り返し呼んでよく、確認済みなら <c>File.Exists</c> だけで返す。
    /// </summary>
    public string? Resolve()
    {
        lock (_gate)
        {
            if (_resolved is not null && File.Exists(_resolved)) return _resolved;
            _resolved = null;
            if (!IsEmbedded) return null;
            if (DateTime.UtcNow - _lastFailureUtc < RetryAfterFailure) return null;
            try
            {
                _resolved = EnsureExtracted();
                LastError = null;
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name;
                _lastFailureUtc = DateTime.UtcNow;
            }
            return _resolved;
        }
    }

    private sealed record Entry(string Rel, string ResourceName, byte[] Data, string Sha256);

    /// <summary>展開（または検証済みの再利用）をして、ワーカー exe の絶対パスを返す。失敗は例外。</summary>
    public string EnsureExtracted()
    {
        var entries = LoadEntries();
        var manifest = BuildManifest(entries);
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest)))[..12].ToLowerInvariant();
        var finalDir = Path.Combine(RidDirectory, DirPrefix + id);

        if (!IsComplete(finalDir, entries, manifest))
        {
            Publish(finalDir, entries, manifest);
        }
        CollectGarbage(finalDir);
        return Path.Combine(finalDir, WorkerFileName);
    }

    private List<Entry> LoadEntries()
    {
        var list = new List<Entry>();
        foreach (var name in _source.Names.Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal))
        {
            var rel = name[ResourcePrefix.Length..];
            if (rel.Length == 0 || rel.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(rel) || rel.Contains(':'))
                throw new InvalidDataException("unsafe resource name");
            using var s = _source.Open(name);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var data = ms.ToArray();
            list.Add(new Entry(rel, name, data, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()));
        }
        if (!list.Any(e => e.Rel == WorkerFileName)) throw new FileNotFoundException(WorkerFileName);
        return list;
    }

    private static string BuildManifest(List<Entry> entries) =>
        string.Concat(entries.Select(e => $"{e.Rel}\t{e.Data.Length}\t{e.Sha256}\n"));

    private static string LocalPath(string dir, string rel) => Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>マーカーが現在のマニフェストと同じで、全ファイルのサイズ・SHA-256 が埋め込みの内容と一致している。</summary>
    private static bool IsComplete(string dir, List<Entry> entries, string manifest)
    {
        try
        {
            var marker = Path.Combine(dir, MarkerFileName);
            if (!File.Exists(marker) || File.ReadAllText(marker, Encoding.UTF8) != manifest) return false;
            foreach (var e in entries)
            {
                var path = LocalPath(dir, e.Rel);
                var info = new FileInfo(path);
                if (!info.Exists || info.Length != e.Data.Length) return false;
                using var fs = File.OpenRead(path);
                if (!Convert.ToHexString(SHA256.HashData(fs)).Equals(e.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void Publish(string finalDir, List<Entry> entries, string manifest)
    {
        Directory.CreateDirectory(RidDirectory);
        // 確定名に不完全・改変済みの物があれば脇へどける（使用中で動かせなければここで失敗する）。
        if (Directory.Exists(finalDir))
        {
            if (IsComplete(finalDir, entries, manifest)) return; // 検査の後に同時起動の先着が確定した
            var aside = finalDir + ".bad-" + Guid.NewGuid().ToString("N");
            Directory.Move(finalDir, aside);
            TryDeleteTree(aside);
        }

        var tmp = finalDir + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(tmp);
            foreach (var e in entries)
            {
                var path = LocalPath(tmp, e.Rel);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, e.Data);
            }
            // 書いた内容を読み直して確認（書き込み途中の欠損・ディスク異常の検出）。マーカーはその後に書く。
            foreach (var e in entries)
            {
                using var fs = File.OpenRead(LocalPath(tmp, e.Rel));
                if (fs.Length != e.Data.Length || !Convert.ToHexString(SHA256.HashData(fs)).Equals(e.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("extracted file verification failed");
            }
            File.WriteAllText(Path.Combine(tmp, MarkerFileName), manifest, new UTF8Encoding(false));

            try
            {
                Directory.Move(tmp, finalDir);
            }
            catch (IOException)
            {
                // 同時起動の先着が確定済み: 完全なら合流する。
                if (!IsComplete(finalDir, entries, manifest)) throw;
                TryDeleteTree(tmp);
            }
        }
        catch
        {
            TryDeleteTree(tmp);
            throw;
        }
    }

    /// <summary>
    /// 現在の確定ディレクトリ以外（旧内容・旧版・残骸）の回収。実行ファイルを先に消せたものだけ残りを消すので、使用中の旧版は触らない。
    /// 他プロセスが展開中の一時ディレクトリは、一定時間たったものだけ消す。失敗は無視（次回に回す）。
    /// </summary>
    private void CollectGarbage(string currentDir)
    {
        try
        {
            if (!Directory.Exists(_cacheRoot)) return;
            foreach (var versionDir in Directory.EnumerateDirectories(_cacheRoot))
            {
                foreach (var ridDir in SafeDirs(versionDir))
                {
                    foreach (var dir in SafeDirs(ridDir, DirPrefix + "*"))
                    {
                        if (string.Equals(dir, currentDir, StringComparison.OrdinalIgnoreCase)) continue;
                        var name = Path.GetFileName(dir);
                        if (name.Contains(".tmp-", StringComparison.Ordinal))
                        {
                            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) > StaleTempAge) TryDeleteTree(dir);
                            continue;
                        }
                        var exe = Path.Combine(dir, WorkerFileName);
                        try { if (File.Exists(exe)) File.Delete(exe); }
                        catch { continue; } // 使用中
                        TryDeleteTree(dir);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static IEnumerable<string> SafeDirs(string parent, string pattern = "*")
    {
        try { return Directory.GetDirectories(parent, pattern); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static void TryDeleteTree(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
