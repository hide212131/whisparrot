using Whisparrot.Core.Update;
using Whisparrot.Infrastructure.Models;

namespace Whisparrot.Infrastructure.Nemotron;

public enum NemotronModelStatus { Ok, Missing, SizeMismatch, HashMismatch }

/// <summary>設計 §3: 固定した GGUF（NVIDIA 配布元リビジョン ea30d66d）。配置先は <c>models\</c>。</summary>
public static class NemotronModel
{
    public const string FileName = "nemotron-3.5-asr-streaming-0.6b.q8_0.gguf";
    public const long Size = 742_090_464;
    public const string Sha256 = "3fc991d3badad7277c11030a7519832cddaf2057aafed6d4b25147e953a070b1";

    /// <summary><see cref="ModelManager"/> での識別子。Whisper のモデル ID（<c>ModelIds</c>）とは別に持ち、設定の <c>recognition.model</c> には使わない。</summary>
    public const string Id = "nemotron-3.5-asr-streaming-0.6b-q8_0";

    /// <summary>NVIDIA 配布元の固定リビジョン（設計 §3）。可変の <c>main</c> は使わない。</summary>
    public const string Revision = "ea30d66debe3740a08b573244286791d423d6b3e";

    public static Uri Url { get; } = new($"https://huggingface.co/nvidia/nemotron-3.5-asr-streaming-0.6b/resolve/{Revision}/{FileName}");

    /// <summary>モデルカードとライセンス（OpenMDW-1.1）。設定の取得画面から利用者が確認する。</summary>
    public static Uri ModelCardUrl { get; } = new("https://huggingface.co/nvidia/nemotron-3.5-asr-streaming-0.6b");

    public const string License = "OpenMDW-1.1";

    public static ModelCatalog Catalog() => ModelCatalog.Of(new ModelEntry(Id, FileName, Url, Revision, Size, Sha256, License));

    public static string DefaultPath => Path.Combine(AppPaths.ModelsDirectory, FileName);

    /// <summary>サイズを先に見て（安価）、一致したときだけ SHA-256 を計算する。</summary>
    public static async Task<NemotronModelStatus> VerifyAsync(string path, CancellationToken ct = default)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return NemotronModelStatus.Missing;
        if (info.Length != Size) return NemotronModelStatus.SizeMismatch;
        return await Sha256Digest.MatchesAsync(path, Sha256, ct).ConfigureAwait(false) ? NemotronModelStatus.Ok : NemotronModelStatus.HashMismatch;
    }
}
