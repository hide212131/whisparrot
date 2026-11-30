namespace Whisparrot.Infrastructure.Recognition;

/// <summary>
/// エンジンのローカル区間認識の音声コンテキスト短縮（Whisper.net の実験 API <c>WithAudioContextSize</c>）。
/// エンコーダーは既定で 30 秒相当（1500 ステップ）を常に処理するので、短い区間では実長に合わせて短縮すると推論時間が縮む。
/// 品質への影響は区間長ごとに実音声で確認する（採否の記録はレポート）。常駐の一括認識・ファイル入力には使わない。
/// </summary>
internal static class SegmentAudioContext
{
    /// <summary>ステップ/秒（whisper のエンコーダー出力。30 秒 = 1500）。</summary>
    public const int StepsPerSecond = 50;

    /// <summary>whisper モデルの音声コンテキスト上限（30 秒相当）。</summary>
    public const int ModelMax = 1500;

    private const int Granularity = 64;

    /// <summary>
    /// 実長に加える余白（比率）。1.25（12 秒区間で 768）は Mac の実音声で 12・20 秒区間の一部に認識の脱落・温度フォールバックの増加が見られたため、
    /// 1.5 を採る（12 秒区間で 960、20 秒区間は上限に達して短縮なし）。数値は impl-vc-el-ctx のレポート。
    /// </summary>
    private const double Margin = 1.5;

    /// <summary>区間長（秒）に対する音声コンテキスト長。余白を足して 64 の倍数に切り上げ、モデル上限で制限する。</summary>
    public static int ForInterval(int seconds)
    {
        var steps = Math.Max(1, seconds) * StepsPerSecond * Margin;
        return Math.Min(ModelMax, (int)Math.Ceiling(steps / Granularity) * Granularity);
    }

    /// <summary>このコンテキストが音声の全長を覆うか。0（モデル既定）は 30 秒相当を覆う。</summary>
    public static bool Covers(int audioContext, int samples)
    {
        var ctx = audioContext > 0 ? audioContext : ModelMax;
        return samples <= (long)ctx * (16000 / StepsPerSecond);
    }
}
