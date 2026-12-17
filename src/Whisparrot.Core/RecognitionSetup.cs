using Whisparrot.Core.Settings;

namespace Whisparrot.Core;

/// <summary>
/// 1 セッション分の認識の構え（クラウド文字起こし設計 §3.1）。録音開始時に確定し、途中の設定変更は次のセッションから効く。
/// <see cref="PolishSetup"/> と同じ流儀。
/// </summary>
public abstract record RecognitionSetup
{
    /// <summary>認識を始められない。録音せず、固定の理由（秘密・設定値を含まない）を利用者へ知らせる。</summary>
    public sealed record Unconfigured(string Reason) : RecognitionSetup;

    /// <summary>
    /// 認識を実行できる。<paramref name="Deadline"/> は認識開始から結果までの全体の期限で、null なら Coordinator は期限を設けない（ローカル）。
    /// 失敗は <see cref="RecognitionException"/>（メッセージは利用者向けの固定文言）、取消は <see cref="OperationCanceledException"/>。
    /// <paramref name="WarmUpAsync"/> は認識の準備（任意）。エンジンモードだけが録音の開始時に呼び、失敗ならセッションを認識失敗で終える。
    /// <paramref name="Continuous"/> は連続認識（Nemotron、設計 §2）。あれば単体の通常録音とエンジンモードは、一括・区間認識の代わりにこちらへ PCM を流す。
    /// <paramref name="Fallback"/> は、選んだ認識が使えずこの回だけ別の認識（Whisper）へ切り替えたときの理由。設定は書き換えない。
    /// <paramref name="BatchProblem"/> は <paramref name="Continuous"/> があるとき、Whisper（一括認識）へ切り替えられない理由を返す（切り替えられるなら null）。
    /// </summary>
    public sealed record Ready(
        RecognitionEngine Engine,
        Func<RecognitionRequest, CancellationToken, Task<RecognitionResult>> RecognizeAsync,
        TimeSpan? Deadline,
        Func<CancellationToken, Task>? WarmUpAsync = null,
        IContinuousRecognizer? Continuous = null,
        RecognitionFallback? Fallback = null,
        Func<string?>? BatchProblem = null) : RecognitionSetup;
}

/// <summary>選んだ認識（Nemotron・Haas）が使えず、この回だけ Whisper を使う。<paramref name="Notice"/> は利用者向け、<paramref name="Code"/> は診断の理由コード。</summary>
public sealed record RecognitionFallback(string Notice, string Code, string? Engine = null);

/// <summary>現在の設定から認識の構えを作る。例外を投げない（投げた場合は Coordinator が Unconfigured 扱いにする）。</summary>
public interface IRecognitionSource
{
    RecognitionSetup Prepare();

    /// <summary>一括の認識（ファイル入力）用。連続認識は録音（単体の通常録音・エンジンモード）専用なので、既定は <see cref="Prepare"/> と同じで、連続認識を選ぶ実装は従来の認識を返す。</summary>
    RecognitionSetup PrepareBatch() => Prepare();
}

/// <summary>既存の単一認識（ローカル）をそのまま構えにする。<see cref="IRecognizer.CheckReady"/> と認識呼出しへ委譲し、追加の期限は設けない。</summary>
public sealed class FixedRecognitionSource(IRecognizer recognizer) : IRecognitionSource
{
    public RecognitionSetup Prepare() =>
        recognizer.CheckReady() is { } problem
            ? new RecognitionSetup.Unconfigured(problem)
            : new RecognitionSetup.Ready(RecognitionEngine.Local, recognizer.RecognizeAsync, null,
                recognizer is IWarmableRecognizer warmable ? warmable.WarmUpAsync : null);
}
