using System.Threading.Channels;

namespace Whisparrot.Core;

/// <summary>連続認識（Nemotron 設計 §1・§2）の準備状態。準備中と使用不能は別に扱う（準備中は待てる、使用不能はその回だけ Whisper へ）。</summary>
public enum ContinuousState
{
    /// <summary>準備済み。録音開始と同時に使える。</summary>
    Ready,

    /// <summary>モデルの検証・ワーカーの起動・ウォームアップ中、または未着手（録音開始で合流して起動する）。録音は有界バッファへ退避して待つ。</summary>
    Preparing,

    /// <summary>使用できない（モデルなし・検証失敗・取得中・ワーカーなし・障害）。<see cref="ContinuousStatus.Reason"/> は利用者向けの固定文言。</summary>
    Unusable,
}

/// <param name="Reason">利用者向けの固定文言（<see cref="ContinuousState.Unusable"/> のとき）。</param>
/// <param name="Code">診断ログ用の理由コード（<see cref="RecoveryCodes"/>）。</param>
public readonly record struct ContinuousStatus(ContinuousState State, string? Reason = null, string? Code = null);

/// <summary>連続認識の結果。本文は呼び出し側のメモリにだけ置き、ログ・診断へ出さない。</summary>
public abstract record ContinuousEvent;

/// <summary>現在の発話の全文スナップショット（暫定。ピルの表示だけに使い、区間にも外部にも出さない）。</summary>
public sealed record ContinuousPartial(string Text) : ContinuousEvent;

/// <summary>発話確定。<paramref name="DecodedSample"/> はデコード済みの録音位置、<paramref name="Forced"/> は強制終端によるもの。</summary>
public sealed record ContinuousFinal(string Text, long DecodedSample, bool Forced) : ContinuousEvent;

/// <summary>
/// ローカルの連続認識（単体モードの Nemotron）。子プロセスを保持し、トレイ起動時などに先行準備する。
/// 実装は例外を投げずに <see cref="Status"/> を返し、準備の失敗は <see cref="EnsureReadyAsync"/> が <see cref="RecognitionException"/> で伝える。
/// </summary>
public interface IContinuousRecognizer
{
    /// <summary>現在の状態。軽量で、ハッシュ計算・プロセス起動をしない（録音開始の判断で使う）。</summary>
    ContinuousStatus Status { get; }

    /// <summary>診断・表示用の識別子（"nemotron" / "haas"）。診断ログの固定語と、直近の認識先の表示に使う。</summary>
    string EngineId => "nemotron";

    /// <summary>利用者向けの名称（通知・ピル）。</summary>
    string DisplayName => "Nemotron";

    /// <summary>この認識器が直近に使用不能・障害へ至った理由コード（<see cref="RecoveryCodes"/>）。未記録なら null。診断・通知の理由に使う。</summary>
    string? LastFailureCode => null;

    /// <summary>エンジンモードの録音で、診断ログの <c>session_id</c> に使う voice/1 の sessionId。録音の開始前に呼び出し側が設定し、認識器は録音中の診断をこの識別子で記録する（本文を含めない）。</summary>
    string? SessionLogId { get => null; set { } }

    /// <summary>Hane 連携中でこの回だけ Whisper へ切り替えるときの理由コード。</summary>
    string HaneLinkedCode => RecoveryCodes.NemotronHaneLinked;

    /// <summary>準備済みで録音を始めたときも、ピルに「<see cref="DisplayName"/> で認識中」を示す（暫定文を出さない認識器向け）。</summary>
    bool AnnouncesActive => false;

    /// <summary>障害時（録音開始後の準備失敗・ワーカー異常）の理由コードの既定。</summary>
    string FailedCode => RecoveryCodes.NemotronWorkerFailed;

    /// <summary>準備を始め（未着手なら起動し、準備中なら同じ作業へ合流し）、準備済みになるまで待つ。録音側の起動要求と先行準備は同じタスクに合流する。</summary>
    Task EnsureReadyAsync(CancellationToken ct);

    /// <summary>準備済みの認識器で新しい録音ストリームを始める。前の録音が回収済みであること。</summary>
    Task<IContinuousSession> BeginAsync(long forceEndpointMs, CancellationToken ct);
}

/// <summary>1 回の録音（1 つのネイティブストリーム）。PCM は連続・1 フレームずつ（5,120 サンプル以下）。</summary>
public interface IContinuousSession
{
    /// <summary>暫定・確定の結果。ストリームの回収（ended）または障害で完了する。障害は例外つきで完了する。</summary>
    ChannelReader<ContinuousEvent> Events { get; }

    /// <summary>送信して受け入れ（ack）まで待つ。<paramref name="startSample"/> は直前の続きでなければならない。障害・無応答は例外。</summary>
    Task SendAsync(long startSample, ReadOnlyMemory<float> pcm, CancellationToken ct);

    /// <summary>末尾まで送り終えたことを伝え、最終結果の回収・解放までを待つ。</summary>
    Task FinishAsync(TimeSpan timeout, CancellationToken ct);

    /// <summary>取消。短時間で回収できれば認識器を再利用する。応答しなければ子ごと回収する。</summary>
    Task AbortAsync(TimeSpan grace);
}

/// <summary>単体ピルに添える認識状態の注記（設計 §1「準備中」・過負荷時の見せ方・フォールバック）。</summary>
public enum RecognitionNote
{
    None,

    /// <summary>認識の準備中（ワーカーの起動・ウォームアップ）。録音は続き、準備後に遅れた音声を先頭から速く認識する。</summary>
    Preparing,

    /// <summary>遅れた音声を実時間より速く認識して追いついている（準備後・負荷後）。</summary>
    CatchingUp,

    /// <summary>認識が遅れている（負荷で実時間に間に合わない）。上限に達すると録音を止める。</summary>
    Behind,

    /// <summary>Nemotron が使えないため、この回だけ Whisper で認識している。</summary>
    WhisperFallback,
}

/// <summary>
/// UI が表示する認識の状況。<paramref name="Partial"/> は現在の発話の暫定文で、ピルだけに出す（区間・外部には出さない）。
/// <paramref name="Engine"/> は連続認識の識別子（<see cref="IContinuousRecognizer.EngineId"/>）。連続認識を使わない回は null。
/// </summary>
public sealed record LiveRecognition(RecognitionNote Note, string? Partial, string? Engine = null)
{
    public static LiveRecognition None { get; } = new(RecognitionNote.None, null);
}
