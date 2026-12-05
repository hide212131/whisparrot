using Whisparrot.Core.Update;

namespace Whisparrot.Infrastructure.Nemotron;

public enum NemotronModelStatus { Ok, Missing, SizeMismatch, HashMismatch }

/// <summary>設計 §3: 固定した GGUF（NVIDIA 配布元リビジョン ea30d66d）。配置先は <c>models\</c>。</summary>
public static class NemotronModel
{
    public const string FileName = "nemotron-3.5-asr-streaming-0.6b.q8_0.gguf";
    public const long Size = 742_090_464;
    public const string Sha256 = "3fc991d3badad7277c11030a7519832cddaf2057aafed6d4b25147e953a070b1";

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
