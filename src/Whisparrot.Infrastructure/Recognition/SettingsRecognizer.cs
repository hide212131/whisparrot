using Whisparrot.Core;
using Whisparrot.Core.Settings;
using Whisparrot.Infrastructure.Network;
using Whisparrot.Infrastructure.Settings;

namespace Whisparrot.Infrastructure.Recognition;

/// <summary>
/// 録音開始時の設定から認識の構えを作る（クラウド文字起こし設計 §3.1: 設定変更は次のセッションから）。
/// local はローカル認識（既存の準備確認と認識）へ委譲し、cloud は URL / モデル / キーを復号・検証して不変の値を捕捉する。
/// 準備でネットワーク疎通・ワーカー起動・ローカルモデル取得をしない。設定値自体は変更しない。
/// <para>
/// ローカルで <c>local_engine = nemotron</c>（または <c>haas</c>）のときは、連続認識（<paramref name="continuous"/>）を単体の通常録音へ渡す（Nemotron 設計 §2・§3）。
/// 準備中なら連続認識を選び（録音側が有界バッファで待つ）、使用不能（モデルなし・破損・取得中・ワーカーなし・障害）ならその回だけ Whisper へ切り替える。
/// Whisper も使えなければ録音を始めない。設定の自動書き換えとクラウドへの暗黙の送信はしない。
/// 連続認識は単体の通常録音とエンジンモード（voice/1）の両方が使う。ファイル入力（<see cref="PrepareBatch"/>）は従来どおり Whisper（一括）。
/// </para>
/// </summary>
public sealed class SettingsRecognizer(
    Func<AppSettings> settings, ISecretProtector protector, NetworkContext network, IRecognizer local, TimeSpan? cloudDeadline = null,
    IContinuousRecognizer? continuous = null, IContinuousRecognizer? haas = null) : IRecognitionSource
{
    public RecognitionSetup PrepareBatch() => Prepare(allowContinuous: false);

    public RecognitionSetup Prepare() => Prepare(allowContinuous: true);

    private RecognitionSetup Prepare(bool allowContinuous)
    {
        var recognition = settings().Recognition;
        if (recognition.Engine == RecognitionEngine.Local)
        {
            if (allowContinuous && recognition.LocalEngine == LocalEngine.Nemotron && continuous is not null) return PrepareContinuous(continuous);
            // Haas は単体モードの通常録音とエンジンモード（voice/1）で使う。haas を渡さない呼び出し側（ファイル入力など）では、選択中でも Whisper のまま。
            if (allowContinuous && recognition.LocalEngine == LocalEngine.Haas && haas is not null) return PrepareContinuous(haas);
            return new FixedRecognitionSource(local).Prepare();
        }

        switch (CloudRecognitionConfig.Prepare(recognition, protector))
        {
            case CloudRecognitionConfig.Ready ready:
                var deadline = cloudDeadline ?? CloudTranscriber.Deadline;
                var transcriber = new CloudTranscriber(network, ready.Endpoint, ready.Model, ready.ApiKey, deadline, ready.Language);
                return new RecognitionSetup.Ready(RecognitionEngine.Cloud, transcriber.RecognizeAsync, deadline);
            case CloudRecognitionConfig.Unconfigured u:
                return new RecognitionSetup.Unconfigured(u.Reason);
            default:
                return new RecognitionSetup.Unconfigured("クラウド認識の設定を読み込めません");
        }
    }

    private RecognitionSetup PrepareContinuous(IContinuousRecognizer engine)
    {
        var status = engine.Status;
        var whisper = new FixedRecognitionSource(local);
        if (status.State != ContinuousState.Unusable)
        {
            // 準備済み・準備中。Whisper の確認（モデルの検証）はここでは行わない。切り替えが要るときだけ Coordinator が BatchProblem を呼ぶ。
            return new RecognitionSetup.Ready(RecognitionEngine.Local, local.RecognizeAsync, null, null, engine, null, local.CheckReady);
        }
        var problem = local.CheckReady();
        var reason = status.Reason ?? "使用できません";
        if (problem is not null)
            return new RecognitionSetup.Unconfigured($"{engine.DisplayName} を使えません（{reason}）。Whisper も準備できていません（{problem}）。設定で確認してください");
        var ready = (RecognitionSetup.Ready)whisper.Prepare();
        return ready with { Fallback = new RecognitionFallback($"{engine.DisplayName} を使えないため、今回は Whisper で認識します（{reason}）", status.Code ?? engine.FailedCode, engine.EngineId) };
    }
}
