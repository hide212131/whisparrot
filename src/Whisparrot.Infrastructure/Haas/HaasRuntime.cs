using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Infrastructure.Haas;

/// <summary>ランタイム資産の検証・展開の失敗。<see cref="Code"/> は <see cref="RecoveryCodes"/> の固定コード（パス・例外文字列は持たない）。</summary>
public sealed class HaasRuntimeException(string code, Exception? inner = null) : Exception(code, inner)
{
    public string Code { get; } = code;
}

/// <summary>ランタイム資産（アーカイブ＋マニフェスト）の供給元。exe の隣のファイル（開発用）と exe の埋め込みリソース（製品。<see cref="EmbeddedHaasAssetSource"/>）。</summary>
public interface IHaasAssetSource
{
    /// <summary>資産が供給できる（軽量。ハッシュ計算をしない）。</summary>
    bool Exists { get; }

    /// <summary>信頼元のマニフェスト（JSON のバイト列）。</summary>
    byte[] ReadManifest();

    Stream OpenArchive();
}

/// <summary><c>&lt;dir&gt;\haas-runtime-&lt;rid&gt;.zip</c> と <c>haas-runtime-&lt;rid&gt;.manifest.json</c>。</summary>
public sealed class FileHaasAssetSource(string directory, string rid) : IHaasAssetSource
{
    /// <summary>資産の RID 表記（組み立てスクリプトは arm64 / x64）。アプリの RID（win-arm64 / win-x64）から OS 接頭辞を除く。</summary>
    internal static string AssetRid(string rid) => rid.StartsWith("win-", StringComparison.Ordinal) ? rid[4..] : rid;

    private string ArchivePath => Path.Combine(directory, $"haas-runtime-{AssetRid(rid)}.zip");
    private string ManifestPath => Path.Combine(directory, $"haas-runtime-{AssetRid(rid)}.manifest.json");

    public bool Exists => File.Exists(ArchivePath) && File.Exists(ManifestPath);

    public byte[] ReadManifest()
    {
        try { return File.ReadAllBytes(ManifestPath); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeMissing, ex); }
    }

    public Stream OpenArchive()
    {
        try { return new FileStream(ArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeMissing, ex); }
    }
}

public interface IHaasRuntime
{
    /// <summary>展開済みまたは展開できる資産がある（軽量）。</summary>
    bool IsAvailable { get; }

    /// <summary>検証済みランタイムの絶対パスを返す。必要なら検証・展開する。呼ばれるたびに全ファイルを照合する（子の世代ごとの起動前検証）。</summary>
    Task<HaasRuntimeInfo> EnsureAsync(CancellationToken ct);
}

public sealed record HaasRuntimeInfo(string Root, string Digest, bool Reused, long ArchiveHashMs, long ExtractMs, long VerifyMs)
{
    public string PythonExe => Path.Combine(Root, "python.exe");
    public string WorkerScript => Path.Combine(Root, "app", "haas_worker.py");
}

/// <summary>
/// 設計 §2 の検証・展開。マニフェスト（信頼元）に対してアーカイブのサイズ・SHA-256 を照合し、全エントリをマニフェストと突き合わせながら
/// <c>%LOCALAPPDATA%\whisparrot\runtime\&lt;version&gt;\&lt;rid&gt;\haas-&lt;digest&gt;\</c> の兄弟一時ディレクトリへストリーム展開する。
/// 絶対パス・親参照・重複名（大文字小文字を区別しない）・reparse point・一覧外のエントリ・マニフェストを超える展開量を拒否し、
/// 書いた全ファイルを読み直して照合し、完了マーカーを書いてからディレクトリごとリネームで公開する。
/// 先着の展開に合流する場合も内容を検証する。確定済みディレクトリは、呼び出しごとに全ファイルを照合する（破損・改変は作り直す）。
/// </summary>
public sealed class HaasRuntime : IHaasRuntime
{
    public const int SupportedFormat = 1;
    public const string DirPrefix = "haas-";
    internal const string MarkerFileName = ".complete";
    internal const long MaxTotalBytes = 1L << 30;       // 設計 §2: 展開後は RID ごとに 750 MB 以下が目安。異常な資産の上限として 1 GiB
    internal const int MaxFiles = 20_000;
    private static readonly string[] RequiredFiles = ["python.exe", "app/haas_worker.py"];
    private static readonly TimeSpan StaleTempAge = TimeSpan.FromHours(1);

    private readonly IHaasAssetSource _source;
    private readonly string _cacheRoot;
    private readonly string _version;
    private readonly string _rid;
    private readonly Func<string, long>? _freeSpace;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public HaasRuntime(IHaasAssetSource source, string cacheRoot, string version, string rid, Func<string, long>? freeSpace = null)
    {
        _source = source;
        _cacheRoot = cacheRoot;
        _version = version;
        _rid = rid;
        _freeSpace = freeSpace;
    }

    /// <summary>
    /// 既定の構成（設計 §2）。exe に同梱した資産（<paramref name="embedded"/>）を主経路に、版・RID 別のユーザー専用キャッシュへ検証付きで展開する。
    /// 環境変数 <see cref="HaasAssets.OverrideEnvironmentVariable"/> と exe の隣の zip は開発用オーバーライドとして先に見る。
    /// </summary>
    public static HaasRuntime CreateDefault(string version, string rid, INativeResourceSource? embedded = null) =>
        new(HaasAssets.CreateDefaultSource(rid, embedded, Environment.GetEnvironmentVariable(HaasAssets.OverrideEnvironmentVariable), AppPaths.AppDirectory),
            AppPaths.RuntimeCacheRoot, version, rid);

    public bool IsAvailable => _source.Exists;

    private string RidDirectory => Path.Combine(_cacheRoot, _version, _rid);

    public async Task<HaasRuntimeInfo> EnsureAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => EnsureCore(ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ── マニフェスト ──

    internal sealed record FileEntry(string Path, long Size, string Sha256);

    internal sealed record Manifest(string Digest, string Rid, long ArchiveBytes, string ArchiveSha256, long TotalBytes, IReadOnlyList<FileEntry> Files)
    {
        public Dictionary<string, FileEntry> ByPath { get; } = Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
    }

    internal static Manifest ParseManifest(byte[] json, string rid)
    {
        try
        {
            var digest = Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("format").GetInt32() != SupportedFormat) throw Invalid();
            if (root.GetProperty("rid").GetString() != rid) throw Invalid();
            var arc = root.GetProperty("archive");
            var archiveBytes = arc.GetProperty("bytes").GetInt64();
            var archiveSha = arc.GetProperty("sha256").GetString() ?? throw Invalid();
            var total = root.GetProperty("totalBytes").GetInt64();
            var files = new List<FileEntry>();
            foreach (var f in root.GetProperty("files").EnumerateArray())
                files.Add(new FileEntry(f.GetProperty("path").GetString() ?? throw Invalid(), f.GetProperty("size").GetInt64(), f.GetProperty("sha256").GetString() ?? throw Invalid()));
            var m = new Manifest(digest, rid, archiveBytes, archiveSha.ToLowerInvariant(), total, files);
            Validate(m, files);
            return m;
        }
        catch (HaasRuntimeException) { throw; }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeInvalid, ex);
        }
    }

    private static HaasRuntimeException Invalid() => new(RecoveryCodes.HaasRuntimeInvalid);

    private static void Validate(Manifest m, List<FileEntry> files)
    {
        if (m.ArchiveBytes <= 0 || !IsHex64(m.ArchiveSha256)) throw Invalid();
        if (files.Count == 0 || files.Count > MaxFiles) throw Invalid();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long sum = 0;
        foreach (var f in files)
        {
            if (!IsSafeRelative(f.Path) || f.Path.Equals(MarkerFileName, StringComparison.OrdinalIgnoreCase)) throw Invalid();
            if (!seen.Add(f.Path)) throw Invalid(); // 大文字小文字を区別しない重複
            if (f.Size < 0 || !IsHex64(f.Sha256)) throw Invalid();
            sum = checked(sum + f.Size);
        }
        // ファイルとディレクトリが同名になる並びを拒否（a と a/b）。
        foreach (var f in files)
        {
            var i = f.Path.IndexOf('/');
            while (i > 0)
            {
                if (seen.Contains(f.Path[..i])) throw Invalid();
                i = f.Path.IndexOf('/', i + 1);
            }
        }
        if (sum != m.TotalBytes || sum > MaxTotalBytes) throw Invalid();
        foreach (var req in RequiredFiles) if (!seen.Contains(req)) throw Invalid();
    }

    private static bool IsHex64(string s) => s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    /// <summary>マニフェスト・アーカイブのパスとして安全か。絶対パス・親参照・バックスラッシュ・ドライブ・代替ストリーム・Windows が末尾を落とす名前を拒否する。</summary>
    internal static bool IsSafeRelative(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 400) return false;
        if (path[0] == '/' || path.Contains('\\') || path.Contains(':') || path.Contains('\0')) return false;
        foreach (var c in path) if (c < 0x20 || c is '<' or '>' or '"' or '|' or '?' or '*') return false;
        foreach (var part in path.Split('/'))
        {
            if (part.Length == 0 || part is "." or "..") return false;
            if (part.EndsWith(' ') || part.EndsWith('.')) return false;
        }
        return true;
    }

    // ── 検証・展開 ──

    private HaasRuntimeInfo EnsureCore(CancellationToken ct)
    {
        if (!_source.Exists) throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeMissing);
        var manifest = ParseManifest(_source.ReadManifest(), FileHaasAssetSource.AssetRid(_rid));
        var finalDir = Path.Combine(RidDirectory, DirPrefix + manifest.Digest[..16]);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            if (Directory.Exists(finalDir))
            {
                if (IsCompleteDirectory(finalDir, manifest, ct))
                {
                    CollectGarbage(finalDir);
                    return new HaasRuntimeInfo(finalDir, manifest.Digest, true, 0, 0, sw.ElapsedMilliseconds);
                }
                // 不完全・改変済み。脇へどけて作り直す（使用中で動かせなければ失敗する）。
                var aside = finalDir + ".bad-" + Guid.NewGuid().ToString("N");
                Directory.Move(finalDir, aside);
                TryDeleteTree(aside);
            }
            var timings = Extract(manifest, finalDir, ct);
            CollectGarbage(finalDir);
            return new HaasRuntimeInfo(finalDir, manifest.Digest, false, timings.ArchiveHashMs, timings.ExtractMs, timings.VerifyMs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            if (ex is InvalidDataException) throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeInvalid, ex); // 壊れた zip
            throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeExtractFailed, ex);
        }
    }

    private (long ArchiveHashMs, long ExtractMs, long VerifyMs) Extract(Manifest m, string finalDir, CancellationToken ct)
    {
        Directory.CreateDirectory(RidDirectory);
        if (FreeBytes(RidDirectory) is { } free && free < m.TotalBytes + (64L << 20)) throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeExtractFailed, new IOException("disk full"));

        // 1. アーカイブ全体のサイズ・SHA-256（信頼元のマニフェストとの照合）
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using (var s = _source.OpenArchive())
        {
            if (s.Length != m.ArchiveBytes) throw Invalid();
            if (!Convert.ToHexString(SHA256.HashData(s)).Equals(m.ArchiveSha256, StringComparison.OrdinalIgnoreCase)) throw Invalid();
        }
        var archiveHashMs = sw.ElapsedMilliseconds;

        var tmp = finalDir + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            // 2. エントリを一覧と突き合わせながら書き出す
            sw.Restart();
            Directory.CreateDirectory(tmp);
            using (var arc = _source.OpenArchive())
            using (var zip = new ZipArchive(arc, ZipArchiveMode.Read))
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (zip.Entries.Count != m.Files.Count) throw Invalid();
                long written = 0;
                var buffer = new byte[1 << 20];
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = entry.FullName;
                    if (name.EndsWith('/') || !IsSafeRelative(name) || !m.ByPath.TryGetValue(name, out var expected) || !expected.Path.Equals(name, StringComparison.Ordinal)) throw Invalid();
                    if (!seen.Add(name) || entry.Length != expected.Size) throw Invalid();
                    // zip の unix モードがシンボリックリンクを示すエントリは拒否（外部属性の上位 16 ビット）。
                    if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000) throw Invalid();
                    var path = LocalPath(tmp, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long n = 0;
                    using (var src = entry.Open())
                    using (var dst = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                    {
                        int read;
                        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            n += read;
                            written += read;
                            if (n > expected.Size || written > m.TotalBytes) throw Invalid(); // マニフェストを超える展開量
                            hash.AppendData(buffer, 0, read);
                            dst.Write(buffer, 0, read);
                        }
                    }
                    if (n != expected.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase)) throw Invalid();
                }
                if (seen.Count != m.Files.Count) throw Invalid();
            }
            var extractMs = sw.ElapsedMilliseconds;

            // 3. 書いた内容を読み直して照合（書き込み欠損・ディスク異常の検出）。マーカーはその後に書く。
            sw.Restart();
            if (!VerifyTree(tmp, m, ct)) throw Invalid();
            File.WriteAllText(Path.Combine(tmp, MarkerFileName), m.Digest, new UTF8Encoding(false));
            var verifyMs = sw.ElapsedMilliseconds;

            // 4. 原子的に公開。先着があれば内容を検証して合流する。
            try
            {
                Directory.Move(tmp, finalDir);
            }
            catch (IOException)
            {
                if (!IsCompleteDirectory(finalDir, m, ct)) throw;
                TryDeleteTree(tmp);
            }
            return (archiveHashMs, extractMs, verifyMs);
        }
        catch
        {
            TryDeleteTree(tmp);
            throw;
        }
    }

    private long? FreeBytes(string dir)
    {
        try
        {
            if (_freeSpace is not null) return _freeSpace(dir);
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace;
        }
        catch { return null; }
    }

    private static string LocalPath(string dir, string rel) => Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));

    private static bool IsCompleteDirectory(string dir, Manifest m, CancellationToken ct)
    {
        try
        {
            var marker = Path.Combine(dir, MarkerFileName);
            if (!File.Exists(marker) || File.ReadAllText(marker, Encoding.UTF8) != m.Digest) return false;
            return VerifyTree(dir, m, ct);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>全ファイルを読み、サイズ・SHA-256 を照合する。一覧外のファイル・ディレクトリ・reparse point・欠落があれば false。</summary>
    internal static bool VerifyTree(string root, Manifest m, CancellationToken ct)
    {
        var expectedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in m.Files)
        {
            var i = f.Path.IndexOf('/');
            while (i > 0) { expectedDirs.Add(f.Path[..i]); i = f.Path.IndexOf('/', i + 1); }
        }
        var found = 0;
        var buffer = new byte[1 << 20];
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                var rel = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (entry is DirectoryInfo)
                {
                    if (!expectedDirs.Contains(rel)) return false;
                    stack.Push(entry.FullName);
                    continue;
                }
                if (rel.Equals(MarkerFileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!m.ByPath.TryGetValue(rel, out var expected) || !expected.Path.Equals(rel, StringComparison.Ordinal)) return false;
                var fi = (FileInfo)entry;
                if (fi.Length != expected.Size) return false;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
                {
                    int read;
                    while ((read = fs.Read(buffer, 0, buffer.Length)) > 0) hash.AppendData(buffer, 0, read);
                }
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
                found++;
            }
        }
        return found == m.Files.Count;
    }

    // ── 回収 ──

    /// <summary>現在の確定ディレクトリ以外（旧内容・旧版・残骸）の回収。python.exe を先に消せたものだけ残りを消すので、使用中の旧版は触らない。</summary>
    private void CollectGarbage(string currentDir)
    {
        try
        {
            if (!Directory.Exists(_cacheRoot)) return;
            foreach (var versionDir in Directory.EnumerateDirectories(_cacheRoot))
            foreach (var ridDir in SafeDirs(versionDir))
            foreach (var dir in SafeDirs(ridDir, DirPrefix + "*"))
            {
                if (string.Equals(dir, currentDir, StringComparison.OrdinalIgnoreCase)) continue;
                var name = Path.GetFileName(dir);
                if (name.Contains(".tmp-", StringComparison.Ordinal))
                {
                    if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) > StaleTempAge) TryDeleteTree(dir);
                    continue;
                }
                var exe = Path.Combine(dir, "python.exe");
                try { if (File.Exists(exe)) File.Delete(exe); }
                catch { continue; } // 使用中
                TryDeleteTree(dir);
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
