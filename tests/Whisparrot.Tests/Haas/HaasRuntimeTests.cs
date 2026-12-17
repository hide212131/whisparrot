using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Haas;

namespace Whisparrot.Tests.Haas;

/// <summary>設計 §2: ランタイム資産の検証・展開（サイズ・SHA-256・マニフェスト照合、不正パス・一覧外・過大展開の拒否、原子的公開、破損キャッシュの再生成）。</summary>
public sealed class HaasRuntimeTests : IDisposable
{
    private const string Rid = "x64"; // 資産側の RID 表記（アプリの win-x64 は AssetRid で x64 になる）
    private readonly string _root = Path.Combine(Path.GetTempPath(), "haas-rt-" + Guid.NewGuid().ToString("N"));
    private string Assets => Path.Combine(_root, "assets");
    private string Cache => Path.Combine(_root, "cache");

    public HaasRuntimeTests() => Directory.CreateDirectory(Assets);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private static Dictionary<string, byte[]> BaseFiles() => new()
    {
        ["python.exe"] = B("MZ-python"),
        ["app/haas_worker.py"] = B("print('worker')"),
        ["Lib/site-packages/torch/__init__.py"] = B("# torch"),
        ["licenses/THIRD-PARTY-INDEX.md"] = B("notices"),
    };

    private sealed record Spec(Dictionary<string, byte[]>? ManifestFiles = null, Dictionary<string, byte[]>? ZipFiles = null, string Rid = Rid, int Format = 1,
        long? TotalBytes = null, Func<byte[], byte[]>? TamperZip = null, Action<Dictionary<string, object>>? Mutate = null, Dictionary<string, long>? SizeOverride = null);

    /// <summary>zip とマニフェストを作る。マニフェストの内容（宣言）と zip の実体を別々に指定して不整合を作れる。</summary>
    private HaasRuntime Build(Spec? spec = null, Func<string, long>? freeSpace = null, string? cache = null)
    {
        spec ??= new Spec();
        var manifestFiles = spec.ManifestFiles ?? BaseFiles();
        var zipFiles = spec.ZipFiles ?? manifestFiles;
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, data) in zipFiles.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var e = z.CreateEntry(name, CompressionLevel.Optimal);
                using var s = e.Open();
                s.Write(data);
            }
        var zip = ms.ToArray();
        // マニフェストは（改ざん前の）zip を基準にする。改ざんは zip だけに加える。
        var manifestArchive = zip;
        if (spec.TamperZip is not null) zip = spec.TamperZip(zip);
        var files = manifestFiles.OrderBy(k => k.Key, StringComparer.Ordinal).Select(kv => new Dictionary<string, object>
        {
            ["path"] = kv.Key,
            ["size"] = spec.SizeOverride is not null && spec.SizeOverride.TryGetValue(kv.Key, out var o) ? o : kv.Value.Length,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(kv.Value)).ToLowerInvariant(),
        }).ToList();
        var manifest = new Dictionary<string, object>
        {
            ["format"] = spec.Format,
            ["rid"] = spec.Rid,
            ["archive"] = new Dictionary<string, object> { ["bytes"] = manifestArchive.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(manifestArchive)).ToLowerInvariant() },
            ["totalBytes"] = spec.TotalBytes ?? manifestFiles.Sum(kv => (long)(spec.SizeOverride is not null && spec.SizeOverride.TryGetValue(kv.Key, out var o2) ? o2 : kv.Value.Length)),
            ["files"] = files,
        };
        spec.Mutate?.Invoke(manifest);
        File.WriteAllBytes(Path.Combine(Assets, $"haas-runtime-{Rid}.zip"), zip);
        File.WriteAllText(Path.Combine(Assets, $"haas-runtime-{Rid}.manifest.json"), JsonSerializer.Serialize(manifest));
        return new HaasRuntime(new FileHaasAssetSource(Assets, Rid), cache ?? Cache, "9.9.9", Rid, freeSpace);
    }

    private static async Task<string> CodeOf(Func<Task> act) => (await Assert.ThrowsAsync<HaasRuntimeException>(act)).Code;

    private IEnumerable<string> AllDirs() => Directory.Exists(Cache) ? Directory.EnumerateDirectories(Cache, "*", SearchOption.AllDirectories) : [];

    [Theory]
    [InlineData("win-arm64", "arm64")]
    [InlineData("win-x64", "x64")]
    [InlineData("x64", "x64")]
    public void The_app_rid_maps_to_the_asset_rid(string appRid, string expected) =>
        Assert.Equal(expected, FileHaasAssetSource.AssetRid(appRid));

    [Fact]
    public async Task A_valid_asset_is_extracted_verified_and_published_atomically()
    {
        var rt = Build();
        Assert.True(rt.IsAvailable);
        var info = await rt.EnsureAsync(default);
        Assert.False(info.Reused);
        Assert.True(File.Exists(info.PythonExe));
        Assert.True(File.Exists(info.WorkerScript));
        Assert.Equal("worker", Regex_Print(File.ReadAllText(info.WorkerScript)));
        Assert.True(File.Exists(Path.Combine(info.Root, ".complete")));
        Assert.StartsWith(Path.Combine(Cache, "9.9.9", Rid, "haas-"), info.Root);
        Assert.DoesNotContain(AllDirs(), d => d.Contains(".tmp-")); // 一時ディレクトリは残らない
        Assert.Equal(4, Directory.EnumerateFiles(info.Root, "*", SearchOption.AllDirectories).Count(f => !f.EndsWith(".complete")));
    }

    private static string Regex_Print(string s) => s.Replace("print('", "").Replace("')", "");

    [Fact]
    public async Task A_second_call_reuses_the_verified_directory()
    {
        var rt = Build();
        var first = await rt.EnsureAsync(default);
        var second = await rt.EnsureAsync(default);
        Assert.True(second.Reused);
        Assert.Equal(first.Root, second.Root);
    }

    [Fact]
    public async Task A_missing_asset_is_reported_as_missing_and_unavailable()
    {
        var rt = new HaasRuntime(new FileHaasAssetSource(Assets, Rid), Cache, "9.9.9", Rid);
        Assert.False(rt.IsAvailable);
        Assert.Equal(RecoveryCodes.HaasRuntimeMissing, await CodeOf(() => rt.EnsureAsync(default)));
    }

    [Fact]
    public async Task A_tampered_archive_is_rejected_before_anything_is_published()
    {
        var rt = Build(new Spec(TamperZip: z => { var c = (byte[])z.Clone(); c[c.Length / 2] ^= 0xFF; return c; }));
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => rt.EnsureAsync(default)));
        Assert.Empty(AllDirs().Where(d => Path.GetFileName(d).StartsWith("haas-")));
    }

    [Fact]
    public async Task A_truncated_archive_is_rejected()
    {
        var rt = Build(new Spec(TamperZip: z => z[..(z.Length - 10)]));
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => rt.EnsureAsync(default)));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/abs/evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("a\\b.txt")]
    [InlineData("a/./b.txt")]
    [InlineData("trailing.")]
    [InlineData("name:stream")]
    [InlineData("a//b.txt")]
    public async Task Unsafe_manifest_paths_are_rejected(string bad)
    {
        var files = BaseFiles();
        files[bad] = B("x");
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(ManifestFiles: files, ZipFiles: files)).EnsureAsync(default)));
        Assert.Empty(AllDirs().Where(d => Path.GetFileName(d).StartsWith("haas-")));
    }

    [Fact]
    public async Task Case_insensitive_duplicates_are_rejected()
    {
        // 大文字小文字だけが違う 2 エントリ（Windows では同じファイル）。zip の実体は片方でもマニフェスト側で拒否する。
        var manifestFiles = BaseFiles();
        manifestFiles["Lib/Dup.py"] = B("a");
        manifestFiles["lib/dup.py"] = B("b");
        var zipFiles = BaseFiles();
        zipFiles["Lib/Dup.py"] = B("a");
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(ManifestFiles: manifestFiles, ZipFiles: zipFiles)).EnsureAsync(default)));
    }

    [Fact]
    public async Task A_file_and_a_directory_with_the_same_name_are_rejected()
    {
        var files = BaseFiles();
        files["Lib"] = B("x"); // Lib/site-packages/... と衝突
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(ManifestFiles: files, ZipFiles: files)).EnsureAsync(default)));
    }

    [Fact]
    public async Task Required_files_must_be_listed()
    {
        var files = BaseFiles();
        files.Remove("app/haas_worker.py");
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(ManifestFiles: files)).EnsureAsync(default)));
    }

    [Fact]
    public async Task Manifest_rid_format_and_total_bytes_must_match()
    {
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(Rid: "win-arm64")).EnsureAsync(default)));
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(Format: 2)).EnsureAsync(default)));
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(TotalBytes: 1)).EnsureAsync(default)));
    }

    [Fact]
    public async Task A_malformed_manifest_is_invalid_not_a_crash()
    {
        var rt = Build();
        File.WriteAllText(Path.Combine(Assets, $"haas-runtime-{Rid}.manifest.json"), "{ not json");
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => rt.EnsureAsync(default)));
        File.WriteAllText(Path.Combine(Assets, $"haas-runtime-{Rid}.manifest.json"), "{}");
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => rt.EnsureAsync(default)));
    }

    [Fact]
    public async Task An_archive_with_an_entry_missing_from_the_manifest_is_rejected()
    {
        var zipFiles = BaseFiles();
        zipFiles["extra/unlisted.dll"] = B("evil");
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(ManifestFiles: BaseFiles(), ZipFiles: zipFiles)).EnsureAsync(default)));
        Assert.Empty(AllDirs().Where(d => Path.GetFileName(d).StartsWith("haas-")));
    }

    [Fact]
    public async Task An_archive_missing_a_listed_entry_is_rejected()
    {
        var zipFiles = BaseFiles();
        zipFiles.Remove("licenses/THIRD-PARTY-INDEX.md");
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(ManifestFiles: BaseFiles(), ZipFiles: zipFiles)).EnsureAsync(default)));
    }

    [Fact]
    public async Task An_entry_larger_than_the_manifest_declares_is_rejected()
    {
        // 宣言サイズより実体が大きい（展開量の制限）。totalBytes は宣言に合わせてある。
        var files = BaseFiles();
        var over = new Dictionary<string, long> { ["Lib/site-packages/torch/__init__.py"] = 2 };
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(ManifestFiles: files, SizeOverride: over)).EnsureAsync(default)));
    }

    [Fact]
    public async Task An_entry_with_different_content_than_the_manifest_hash_is_rejected()
    {
        var manifestFiles = BaseFiles();
        var zipFiles = BaseFiles();
        zipFiles["Lib/site-packages/torch/__init__.py"] = B("#tamper"); // 同じ長さ（7 バイト）の別内容
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, await CodeOf(() => Build(new Spec(ManifestFiles: manifestFiles, ZipFiles: zipFiles)).EnsureAsync(default)));
    }

    [Fact]
    public async Task Not_enough_free_space_is_an_extract_failure_and_leaves_nothing()
    {
        var rt = Build(freeSpace: _ => 1024);
        Assert.Equal(RecoveryCodes.HaasRuntimeExtractFailed, await CodeOf(() => rt.EnsureAsync(default)));
        Assert.Empty(AllDirs().Where(d => Path.GetFileName(d).StartsWith("haas-")));
    }

    [Fact]
    public async Task A_modified_file_in_the_cache_is_detected_and_rebuilt_from_the_verified_archive()
    {
        var rt = Build();
        var info = await rt.EnsureAsync(default);
        File.WriteAllText(info.WorkerScript, "print('tampered')");
        var again = await rt.EnsureAsync(default);
        Assert.False(again.Reused);
        Assert.Equal("worker", Regex_Print(File.ReadAllText(again.WorkerScript)));
    }

    [Fact]
    public async Task An_unlisted_file_added_to_the_cache_is_detected()
    {
        var rt = Build();
        var info = await rt.EnsureAsync(default);
        var planted = Path.Combine(info.Root, "Lib", "planted.pyd");
        File.WriteAllText(planted, "x");
        var again = await rt.EnsureAsync(default);
        Assert.False(again.Reused);
        Assert.False(File.Exists(planted));
    }

    [Fact]
    public async Task A_deleted_file_or_missing_marker_is_detected()
    {
        var rt = Build();
        var info = await rt.EnsureAsync(default);
        File.Delete(Path.Combine(info.Root, "licenses", "THIRD-PARTY-INDEX.md"));
        Assert.False((await rt.EnsureAsync(default)).Reused);
        File.Delete(Path.Combine((await rt.EnsureAsync(default)).Root, ".complete"));
        Assert.False((await rt.EnsureAsync(default)).Reused);
        Assert.True((await rt.EnsureAsync(default)).Reused);
    }

    [Fact]
    public async Task Concurrent_extraction_from_two_processes_joins_the_first_after_verifying_it()
    {
        var a = Build();
        var b = new HaasRuntime(new FileHaasAssetSource(Assets, Rid), Cache, "9.9.9", Rid);
        var results = await Task.WhenAll(a.EnsureAsync(default), b.EnsureAsync(default), a.EnsureAsync(default));
        Assert.Single(results.Select(r => r.Root).Distinct());
        Assert.DoesNotContain(AllDirs(), d => d.Contains(".tmp-") || d.Contains(".bad-"));
        Assert.True(File.Exists(results[0].PythonExe));
    }

    [Fact]
    public async Task Old_content_and_stale_temp_directories_are_collected_but_fresh_temp_is_left()
    {
        var rt = Build();
        var ridDir = Path.Combine(Cache, "9.9.9", Rid);
        var old = Path.Combine(ridDir, "haas-0000000000000000");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "python.exe"), "old");
        var staleTmp = Path.Combine(ridDir, "haas-1111111111111111.tmp-x");
        Directory.CreateDirectory(staleTmp);
        Directory.SetLastWriteTimeUtc(staleTmp, DateTime.UtcNow.AddHours(-3));
        var freshTmp = Path.Combine(ridDir, "haas-2222222222222222.tmp-y");
        Directory.CreateDirectory(freshTmp);
        var info = await rt.EnsureAsync(default);
        Assert.False(Directory.Exists(old));
        Assert.False(Directory.Exists(staleTmp));
        Assert.True(Directory.Exists(freshTmp)); // 他プロセスが展開中かもしれない
        Assert.True(Directory.Exists(info.Root));
    }

    [Fact]
    public async Task A_changed_manifest_uses_a_new_digest_directory()
    {
        var rt = Build();
        var first = await rt.EnsureAsync(default);
        var files = BaseFiles();
        files["Lib/site-packages/torch/__init__.py"] = B("# torch v2");
        var rt2 = Build(new Spec(ManifestFiles: files));
        var second = await rt2.EnsureAsync(default);
        Assert.NotEqual(first.Root, second.Root);
        Assert.False(Directory.Exists(first.Root)); // 旧内容は（使用中でなければ）回収される
    }

    [Theory]
    [InlineData("python.exe", true)]
    [InlineData("Lib/site-packages/numpy/_core/_multiarray_umath.cp313-win_arm64.pyd", true)]
    [InlineData("", false)]
    [InlineData("a/", false)]
    [InlineData("a b/c d.txt", true)]
    [InlineData("a /b", false)]
    [InlineData("con?.txt", false)]
    public void Relative_path_safety(string path, bool safe) => Assert.Equal(safe, HaasRuntime.IsSafeRelative(path));

    [Fact]
    public async Task Cancellation_is_not_reported_as_a_runtime_failure()
    {
        var rt = Build();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rt.EnsureAsync(cts.Token));
    }
}
