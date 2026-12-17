using Whisparrot.Core.Update;
using Whisparrot.Infrastructure.Models;

namespace Whisparrot.Infrastructure.Haas;

public enum HaasModelStatus { Ok, Missing, SizeMismatch, HashMismatch }

/// <summary>設計 §6: 固定リビジョンの Haas-ja-v1.0-Ternary の重み。配置先は <c>models\</c>。上流コード（haas.py／packing.py）と同じリビジョンを組として固定する。</summary>
public static class HaasModel
{
    public const string FileName = "haas-ja-ternary.safetensors";
    public const long Size = 174_627_045;
    public const string Sha256 = "d213d05ce39b86a345ed165eec036d3620b040c0945ca66508297b98d3b5d84f";

    /// <summary><see cref="ModelManager"/> での識別子。Whisper のモデル ID・Nemotron の ID とは別で、設定の <c>recognition.model</c> には使わない。</summary>
    public const string Id = "haas-ja-v1.0-ternary";

    public const string Revision = "ca524571ffb88d048abf3fba3211e2e2d1fad9e4";

    public static Uri Url { get; } = new($"https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/resolve/{Revision}/{FileName}");

    /// <summary>派生モデルカード（固定リビジョン）。設定の取得画面から利用者が確認する。</summary>
    public static Uri ModelCardUrl { get; } = new($"https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/tree/{Revision}");

    public static Uri LicenseUrl { get; } = new($"https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/blob/{Revision}/LICENSE");

    public const string License = "Apache-2.0";

    public static ModelCatalog Catalog() => ModelCatalog.Of(new ModelEntry(Id, FileName, Url, Revision, Size, Sha256, License));

    public static string DefaultPath => Path.Combine(AppPaths.ModelsDirectory, FileName);

    /// <summary>サイズを先に見て（安価）、一致したときだけ SHA-256 を計算する。</summary>
    public static async Task<HaasModelStatus> VerifyAsync(string path, CancellationToken ct = default)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return HaasModelStatus.Missing;
        if (info.Length != Size) return HaasModelStatus.SizeMismatch;
        return await Sha256Digest.MatchesAsync(path, Sha256, ct).ConfigureAwait(false) ? HaasModelStatus.Ok : HaasModelStatus.HashMismatch;
    }
}
