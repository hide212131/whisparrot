using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Haas;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Tests.Haas;

/// <summary>設計 §2 の配布統合: exe 同梱リソースからの資産解決、開発用オーバーライドの優先順、版別キャッシュ、第三者通知（licenses/）の読み出し。</summary>
public sealed class HaasAssetsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "haas-assets-" + Guid.NewGuid().ToString("N"));
    private string Cache => Path.Combine(_root, "cache");

    public HaasAssetsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private sealed class MemorySource(Dictionary<string, byte[]> files) : INativeResourceSource
    {
        public IReadOnlyList<string> Names => files.Keys.ToArray();
        public Stream Open(string name) => files.TryGetValue(name, out var d) ? new MemoryStream(d) : throw new FileNotFoundException(name);
    }

    private static Dictionary<string, byte[]> AssetFiles(string marker = "a", bool armpl = true)
    {
        var f = new Dictionary<string, byte[]>
        {
            ["python.exe"] = B("MZ-" + marker),
            ["app/haas_worker.py"] = B("print('w')"),
            ["licenses/THIRD-PARTY-INDEX.md"] = B("# 構成部品"),
            ["licenses/cpython-3.13/LICENSE.txt"] = B("PSF"),
        };
        if (armpl) f["licenses/armpl-23.10/Arm-Performance-Libraries-EULA-23.10.pdf"] = [0x25, 0x50, 0x44, 0x46, 0, 1, 2];
        return f;
    }

    /// <summary>zip とマニフェストを作る（<paramref name="rid"/> は資産側の表記）。</summary>
    private static (byte[] Zip, byte[] Manifest) MakeAsset(Dictionary<string, byte[]> files, string rid)
    {
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, data) in files.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                using var s = z.CreateEntry(name, CompressionLevel.Optimal).Open();
                s.Write(data);
            }
        var zip = ms.ToArray();
        var manifest = new Dictionary<string, object>
        {
            ["format"] = 1,
            ["rid"] = rid,
            ["archive"] = new Dictionary<string, object> { ["bytes"] = zip.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant() },
            ["totalBytes"] = files.Values.Sum(v => (long)v.Length),
            ["files"] = files.OrderBy(k => k.Key, StringComparer.Ordinal).Select(kv => new Dictionary<string, object>
            {
                ["path"] = kv.Key, ["size"] = kv.Value.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(kv.Value)).ToLowerInvariant(),
            }).ToList(),
        };
        return (zip, JsonSerializer.SerializeToUtf8Bytes(manifest));
    }

    private static MemorySource Embedded(Dictionary<string, byte[]> files, string rid)
    {
        var (zip, man) = MakeAsset(files, rid);
        return new MemorySource(new()
        {
            [$"haas/haas-runtime-{rid}.zip"] = zip,
            [$"haas/haas-runtime-{rid}.manifest.json"] = man,
        });
    }

    private string WriteDir(string name, Dictionary<string, byte[]> files, string rid)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var (zip, man) = MakeAsset(files, rid);
        File.WriteAllBytes(Path.Combine(dir, $"haas-runtime-{rid}.zip"), zip);
        File.WriteAllBytes(Path.Combine(dir, $"haas-runtime-{rid}.manifest.json"), man);
        return dir;
    }

    // ── 同梱リソース ──

    [Theory]
    [InlineData("win-arm64", "arm64")]
    [InlineData("win-x64", "x64")]
    public void The_embedded_source_finds_the_asset_of_its_own_rid_only(string appRid, string assetRid)
    {
        var src = Embedded(AssetFiles(), assetRid);
        Assert.True(new EmbeddedHaasAssetSource(src, appRid).Exists);
        Assert.False(new EmbeddedHaasAssetSource(src, assetRid == "arm64" ? "win-x64" : "win-arm64").Exists);
    }

    [Fact]
    public void A_missing_or_half_embedded_asset_is_not_available_and_reports_runtime_missing()
    {
        var empty = new EmbeddedHaasAssetSource(new MemorySource([]), "win-x64");
        Assert.False(empty.Exists);
        Assert.Equal(RecoveryCodes.HaasRuntimeMissing, Assert.Throws<HaasRuntimeException>(() => empty.ReadManifest()).Code);
        Assert.Equal(RecoveryCodes.HaasRuntimeMissing, Assert.Throws<HaasRuntimeException>(() => empty.OpenArchive()).Code);
        var (zip, _) = MakeAsset(AssetFiles(), "x64");
        Assert.False(new EmbeddedHaasAssetSource(new MemorySource(new() { ["haas/haas-runtime-x64.zip"] = zip }), "win-x64").Exists); // マニフェストが無い
    }

    [Fact]
    public async Task An_embedded_asset_is_extracted_into_the_version_and_rid_cache_and_reused()
    {
        var rt = new HaasRuntime(new EmbeddedHaasAssetSource(Embedded(AssetFiles(), "x64"), "win-x64"), Cache, "1.2.3", "win-x64");
        Assert.True(rt.IsAvailable);
        var first = await rt.EnsureAsync(default);
        Assert.False(first.Reused);
        Assert.StartsWith(Path.Combine(Cache, "1.2.3", "win-x64", "haas-"), first.Root);
        Assert.True(File.Exists(first.PythonExe));
        Assert.True(File.Exists(Path.Combine(first.Root, "licenses", "armpl-23.10", "Arm-Performance-Libraries-EULA-23.10.pdf")));
        var second = await rt.EnsureAsync(default);
        Assert.True(second.Reused);
        Assert.Equal(first.Root, second.Root);
    }

    [Fact]
    public async Task A_tampered_embedded_archive_is_rejected_by_the_manifest_check()
    {
        var (zip, man) = MakeAsset(AssetFiles(), "x64");
        zip[zip.Length / 2] ^= 0xFF;
        var src = new MemorySource(new() { ["haas/haas-runtime-x64.zip"] = zip, ["haas/haas-runtime-x64.manifest.json"] = man });
        var rt = new HaasRuntime(new EmbeddedHaasAssetSource(src, "win-x64"), Cache, "1.2.3", "win-x64");
        var ex = await Assert.ThrowsAsync<HaasRuntimeException>(() => rt.EnsureAsync(default));
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, ex.Code);
        Assert.DoesNotContain(Directory.Exists(Cache) ? Directory.EnumerateDirectories(Cache, "haas-*", SearchOption.AllDirectories) : [], d => !d.Contains(".tmp-") && File.Exists(Path.Combine(d, ".complete")));
    }

    // ── 優先順（開発用オーバーライド） ──

    [Fact]
    public void The_source_order_is_env_then_adjacent_then_embedded_and_falls_through_when_a_layer_is_empty()
    {
        var env = WriteDir("env", AssetFiles("env"), "x64");
        var adj = WriteDir("adj", AssetFiles("adj"), "x64");
        var emb = Embedded(AssetFiles("emb"), "x64");
        Assert.Equal("env", HaasAssets.CreateDefaultSource("win-x64", emb, env, adj).Origin);
        Assert.Equal("adjacent", HaasAssets.CreateDefaultSource("win-x64", emb, null, adj).Origin);
        Assert.Equal("adjacent", HaasAssets.CreateDefaultSource("win-x64", emb, " ", adj).Origin);
        Assert.Equal("embedded", HaasAssets.CreateDefaultSource("win-x64", emb, null, Path.Combine(_root, "none")).Origin);
        Assert.Equal("embedded", HaasAssets.CreateDefaultSource("win-x64", emb, Path.Combine(_root, "none"), Path.Combine(_root, "none")).Origin); // 環境変数が空振りでも同梱へ
        var none = HaasAssets.CreateDefaultSource("win-x64", null, null, Path.Combine(_root, "none"));
        Assert.Null(none.Origin);
        Assert.False(none.Exists);
        Assert.Equal(RecoveryCodes.HaasRuntimeMissing, Assert.Throws<HaasRuntimeException>(() => none.ReadManifest()).Code);
    }

    [Fact]
    public async Task The_override_content_is_what_gets_extracted_when_present()
    {
        var env = WriteDir("env", AssetFiles("override"), "x64");
        var src = HaasAssets.CreateDefaultSource("win-x64", Embedded(AssetFiles("bundled"), "x64"), env, Path.Combine(_root, "none"));
        var info = await new HaasRuntime(src, Cache, "1.0.0", "win-x64").EnsureAsync(default);
        Assert.Equal("MZ-override", File.ReadAllText(info.PythonExe));
    }

    // ── 版管理・キャッシュ ──

    [Fact]
    public async Task Each_app_version_gets_its_own_cache_directory_and_switching_back_re_verifies_without_corruption()
    {
        var emb = Embedded(AssetFiles(), "arm64");
        var v1 = await new HaasRuntime(new EmbeddedHaasAssetSource(emb, "win-arm64"), Cache, "0.4.2-preview.1", "win-arm64").EnsureAsync(default);
        var v2 = await new HaasRuntime(new EmbeddedHaasAssetSource(emb, "win-arm64"), Cache, "0.5.0", "win-arm64").EnsureAsync(default);
        Assert.NotEqual(v1.Root, v2.Root);
        Assert.Equal(v1.Digest, v2.Digest); // 同じ資産の内容でも、キャッシュは版ごとに分かれる
        Assert.Contains(Path.Combine("0.5.0", "win-arm64"), v2.Root);
        // 旧版へ戻す（ロールバック）。旧版のキャッシュが新版に回収されていても、再展開されて使える。
        var back = await new HaasRuntime(new EmbeddedHaasAssetSource(emb, "win-arm64"), Cache, "0.4.2-preview.1", "win-arm64").EnsureAsync(default);
        Assert.True(File.Exists(back.PythonExe));
        Assert.Contains(Path.Combine("0.4.2-preview.1", "win-arm64"), back.Root);
        Assert.True(File.Exists(Path.Combine(back.Root, ".complete")));
    }

    [Fact]
    public async Task A_changed_asset_gets_a_new_digest_directory_and_the_old_content_is_collected()
    {
        var rtA = new HaasRuntime(new EmbeddedHaasAssetSource(Embedded(AssetFiles("a"), "x64"), "win-x64"), Cache, "1.0.0", "win-x64");
        var rtB = new HaasRuntime(new EmbeddedHaasAssetSource(Embedded(AssetFiles("b"), "x64"), "win-x64"), Cache, "1.0.0", "win-x64");
        var a = await rtA.EnsureAsync(default);
        var b = await rtB.EnsureAsync(default);
        Assert.NotEqual(a.Digest, b.Digest);
        Assert.NotEqual(a.Root, b.Root);
        Assert.False(Directory.Exists(a.Root));
    }

    // ── 第三者通知 ──

    [Fact]
    public void Notices_list_the_licenses_folder_and_flag_the_armpl_eula()
    {
        var n = new HaasNotices(new EmbeddedHaasAssetSource(Embedded(AssetFiles(), "arm64"), "win-arm64"), "win-arm64");
        Assert.True(n.Available);
        var docs = n.List();
        Assert.Equal(3, docs.Count);
        Assert.DoesNotContain(docs, d => !d.Path.StartsWith("licenses/"));
        Assert.True(n.IncludesArmPerformanceLibraries());
        var pdf = Assert.Single(docs, d => !d.IsText);
        Assert.Equal("armpl-23.10", pdf.Component);
        Assert.Equal("armpl-23.10/Arm-Performance-Libraries-EULA-23.10.pdf", pdf.Display);
        Assert.Equal("", docs.Single(d => d.Path.EndsWith("THIRD-PARTY-INDEX.md")).Component);
    }

    [Fact]
    public void An_asset_without_armpl_does_not_claim_the_arm_eula()
    {
        var n = new HaasNotices(new EmbeddedHaasAssetSource(Embedded(AssetFiles(armpl: false), "x64"), "win-x64"), "win-x64");
        Assert.False(n.IncludesArmPerformanceLibraries());
    }

    [Fact]
    public void Notice_contents_are_read_verified_and_only_from_the_licenses_folder()
    {
        var n = new HaasNotices(new EmbeddedHaasAssetSource(Embedded(AssetFiles(), "x64"), "win-x64"), "win-x64");
        Assert.Equal("PSF", Encoding.UTF8.GetString(n.Read("licenses/cpython-3.13/LICENSE.txt")));
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, Assert.Throws<HaasRuntimeException>(() => n.Read("python.exe")).Code);
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, Assert.Throws<HaasRuntimeException>(() => n.Read("licenses/../python.exe")).Code);
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, Assert.Throws<HaasRuntimeException>(() => n.Read("licenses/nothing.txt")).Code);
    }

    [Fact]
    public void A_notice_whose_content_does_not_match_the_manifest_is_refused()
    {
        var files = AssetFiles();
        var (_, man) = MakeAsset(files, "x64");
        files["licenses/cpython-3.13/LICENSE.txt"] = B("XXX"); // 同じ長さで中身だけ違う zip（マニフェストは元のまま）
        var (zip, _) = MakeAsset(files, "x64");
        var n = new HaasNotices(new EmbeddedHaasAssetSource(new MemorySource(new() { ["haas/haas-runtime-x64.zip"] = zip, ["haas/haas-runtime-x64.manifest.json"] = man }), "win-x64"), "win-x64");
        Assert.Equal(RecoveryCodes.HaasRuntimeInvalid, Assert.Throws<HaasRuntimeException>(() => n.Read("licenses/cpython-3.13/LICENSE.txt")).Code);
    }

    [Fact]
    public void Export_writes_the_verified_document_and_reuses_an_identical_file()
    {
        var n = new HaasNotices(new EmbeddedHaasAssetSource(Embedded(AssetFiles(), "arm64"), "win-arm64"), "win-arm64");
        var dir = Path.Combine(_root, "notices");
        var path = n.Export("licenses/armpl-23.10/Arm-Performance-Libraries-EULA-23.10.pdf", dir);
        Assert.StartsWith(dir, path);
        Assert.Equal([0x25, 0x50, 0x44, 0x46, 0, 1, 2], File.ReadAllBytes(path));
        var stamp = File.GetLastWriteTimeUtc(path);
        Assert.Equal(path, n.Export("licenses/armpl-23.10/Arm-Performance-Libraries-EULA-23.10.pdf", dir));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Notices_are_unavailable_without_an_asset()
    {
        var n = new HaasNotices(new EmbeddedHaasAssetSource(new MemorySource([]), "win-x64"), "win-x64");
        Assert.False(n.Available);
        Assert.False(n.IncludesArmPerformanceLibraries());
    }
}
