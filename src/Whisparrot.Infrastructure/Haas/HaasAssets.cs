using System.IO.Compression;
using System.Security.Cryptography;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Infrastructure.Haas;

/// <summary>
/// exe に埋め込んだランタイム資産（設計 §2 の主経路）。リソース名は <c>haas/haas-runtime-&lt;rid&gt;.zip</c> と
/// <c>haas/haas-runtime-&lt;rid&gt;.manifest.json</c>（<see cref="FileHaasAssetSource"/> と同じファイル名に <see cref="HaasAssets.ResourcePrefix"/> を付ける）。
/// 中身の検証と展開は <see cref="HaasRuntime"/> が行う（マニフェストはこのリソースが信頼元）。
/// </summary>
public sealed class EmbeddedHaasAssetSource(INativeResourceSource source, string rid) : IHaasAssetSource
{
    private string ArchiveName => $"{HaasAssets.ResourcePrefix}haas-runtime-{FileHaasAssetSource.AssetRid(rid)}.zip";
    private string ManifestName => $"{HaasAssets.ResourcePrefix}haas-runtime-{FileHaasAssetSource.AssetRid(rid)}.manifest.json";

    public bool Exists => source.Names.Contains(ArchiveName) && source.Names.Contains(ManifestName);

    public byte[] ReadManifest()
    {
        if (!Exists) throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeMissing);
        using var s = source.Open(ManifestName);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    public Stream OpenArchive()
    {
        if (!Exists) throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeMissing);
        return source.Open(ArchiveName);
    }
}

/// <summary>
/// 優先順の供給元。最初に <see cref="IHaasAssetSource.Exists"/> を満たすものを使う。
/// 既定の並びは 環境変数 → exe の隣 → 同梱リソース（前二者は開発用オーバーライド、製品の主経路は末尾の同梱リソース）。
/// </summary>
public sealed class LayeredHaasAssetSource : IHaasAssetSource
{
    private readonly (string Origin, IHaasAssetSource Source)[] _layers;

    public LayeredHaasAssetSource(params (string Origin, IHaasAssetSource Source)[] layers) => _layers = layers;

    private (string Origin, IHaasAssetSource Source)? Pick()
    {
        foreach (var l in _layers) if (l.Source.Exists) return l;
        return null;
    }

    /// <summary>現在使われる供給元の種別（"env" / "adjacent" / "embedded"。無ければ null）。診断用で、パスは含まない。</summary>
    public string? Origin => Pick()?.Origin;

    public bool Exists => Pick() is not null;

    public byte[] ReadManifest() => (Pick() ?? throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeMissing)).Source.ReadManifest();

    public Stream OpenArchive() => (Pick() ?? throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeMissing)).Source.OpenArchive();
}

public static class HaasAssets
{
    public const string ResourcePrefix = "haas/";

    /// <summary>開発用オーバーライド: この環境変数が指すフォルダの <c>haas-runtime-&lt;rid&gt;.zip</c>＋マニフェストを最優先で使う。</summary>
    public const string OverrideEnvironmentVariable = "WHISPARROT_HAAS_ASSETS";

    /// <summary>既定の供給元: 環境変数 → exe の隣 → 同梱リソース。<paramref name="embedded"/> が null なら同梱リソースの層は無い。</summary>
    public static LayeredHaasAssetSource CreateDefaultSource(string rid, INativeResourceSource? embedded, string? overrideDir, string adjacentDir)
    {
        var layers = new List<(string, IHaasAssetSource)>();
        if (!string.IsNullOrWhiteSpace(overrideDir)) layers.Add(("env", new FileHaasAssetSource(overrideDir, rid)));
        layers.Add(("adjacent", new FileHaasAssetSource(adjacentDir, rid)));
        if (embedded is not null) layers.Add(("embedded", new EmbeddedHaasAssetSource(embedded, rid)));
        return new LayeredHaasAssetSource(layers.ToArray());
    }
}

/// <summary>資産の <c>licenses/</c> 配下の 1 ファイル。<see cref="Component"/> は <c>licenses/</c> 直下の名前（"armpl-23.10" 等）、直下のファイルは空。</summary>
public sealed record HaasNoticeDocument(string Path, string Component, long Size, bool IsText)
{
    /// <summary>一覧表示用の <c>licenses/</c> からの相対パス。</summary>
    public string Display => Path[HaasNotices.Prefix.Length..];
}

/// <summary>
/// 第三者通知（ArmPL EULA §2.1(a) などの遵守事項）。展開前でも、資産の zip から <c>licenses/</c> 一式を一覧・読み出す。
/// 読み出す内容はマニフェストのサイズ・SHA-256 と照合する（一致しなければ <see cref="HaasRuntimeException"/>）。
/// </summary>
public sealed class HaasNotices(IHaasAssetSource source, string rid)
{
    public const string Prefix = "licenses/";
    private static readonly string[] BinaryExtensions = [".pdf", ".rtf"];

    /// <summary>資産が供給できる（軽量）。</summary>
    public bool Available => source.Exists;

    private HaasRuntime.Manifest LoadManifest() => HaasRuntime.ParseManifest(source.ReadManifest(), FileHaasAssetSource.AssetRid(rid));

    public IReadOnlyList<HaasNoticeDocument> List()
    {
        var m = LoadManifest();
        return m.Files.Where(f => f.Path.StartsWith(Prefix, StringComparison.Ordinal))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .Select(f =>
            {
                var rest = f.Path[Prefix.Length..];
                var slash = rest.IndexOf('/');
                return new HaasNoticeDocument(f.Path, slash < 0 ? "" : rest[..slash], f.Size, !BinaryExtensions.Contains(System.IO.Path.GetExtension(f.Path).ToLowerInvariant()));
            }).ToList();
    }

    /// <summary>この資産が Arm Performance Libraries を含む（ARM64。EULA 全文が <c>licenses/armpl-*</c> に入る）。</summary>
    public bool IncludesArmPerformanceLibraries()
    {
        try { return List().Any(d => d.Component.StartsWith("armpl-", StringComparison.Ordinal)); }
        catch (HaasRuntimeException) { return false; }
    }

    /// <summary>1 ファイルを読み出す。<paramref name="path"/> は <see cref="HaasNoticeDocument.Path"/>。マニフェストと照合する。</summary>
    public byte[] Read(string path)
    {
        var m = LoadManifest();
        if (!path.StartsWith(Prefix, StringComparison.Ordinal) || !m.ByPath.TryGetValue(path, out var expected) || !expected.Path.Equals(path, StringComparison.Ordinal))
            throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeInvalid);
        try
        {
            using var arc = source.OpenArchive();
            using var zip = new ZipArchive(arc, ZipArchiveMode.Read);
            var entry = zip.GetEntry(path) ?? throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeInvalid);
            if (entry.Length != expected.Size) throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeInvalid);
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var data = ms.ToArray();
            if (data.Length != expected.Size || !Convert.ToHexString(SHA256.HashData(data)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeInvalid);
            return data;
        }
        catch (InvalidDataException ex) { throw new HaasRuntimeException(RecoveryCodes.HaasRuntimeInvalid, ex); }
    }

    /// <summary>PDF・RTF など外部ビューアで開く文書を、検証した内容で <paramref name="directory"/> へ書き出す（既存の同内容は再利用）。書き出したパスを返す。</summary>
    public string Export(string path, string directory)
    {
        var data = Read(path);
        var target = System.IO.Path.Combine(directory, path.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
        if (!(File.Exists(target) && new FileInfo(target).Length == data.Length && SHA256.HashData(File.ReadAllBytes(target)).AsSpan().SequenceEqual(SHA256.HashData(data))))
        {
            var tmp = target + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, target, overwrite: true);
        }
        return target;
    }
}
