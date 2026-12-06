using System.IO.Pipes;
using Whisparrot.Core;
using Whisparrot.Core.Settings;
using Whisparrot.Infrastructure;
using Whisparrot.Infrastructure.ChatGpt;
using Whisparrot.Infrastructure.Audio;
using Whisparrot.Infrastructure.Logging;
using Whisparrot.Infrastructure.Models;
using Whisparrot.Infrastructure.Nemotron;
using Whisparrot.Infrastructure.Network;
using Whisparrot.Infrastructure.Polish;
using Whisparrot.Infrastructure.Recognition;
using Whisparrot.Infrastructure.Settings;
using Whisparrot.Infrastructure.Voice;

namespace Whisparrot.App;

/// <summary>
/// エンジンモードの起動入口（設計 §2.1 / P2）。親（Hane）が子として起動する。単一起動の mutex・グローバルホットキー・トレイ・UI・自己更新・自動起動登録・
/// 投入（前景取得・貼り付け）を持たない。録音・区間分割・認識・整文は常駐アプリと同じ部品を使う。
///   whisparrot --voice-engine --voice-handoff &lt;継承した匿名パイプのハンドル&gt;
/// 接続情報（専用パイプ名・トークン・親 PID）は、その匿名パイプから一度だけ読む。
/// </summary>
internal static class VoiceEngineCommand
{
    public const string Flag = "--voice-engine";
    private const string HandoffOption = "--voice-handoff";

    /// <summary>認識子の回収で、使用中の認識が取消に応じるのを待つ上限。超えたら待たずに子を終了する。</summary>
    private static readonly TimeSpan WorkerReleaseWait = TimeSpan.FromSeconds(3);

    public static int Run(string[] args, INativeResourceSource resources)
    {
        try
        {
            var i = Array.IndexOf(args, HandoffOption);
            if (i < 0 || i + 1 >= args.Length) return VoiceEngineHost.ExitHandshake;
            VoiceHandoff? handoff;
            using (var input = new AnonymousPipeClientStream(PipeDirection.In, args[i + 1]))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                handoff = VoiceHandoff.ReadAsync(input, timeout.Token).GetAwaiter().GetResult();
            }
            if (handoff is null) return VoiceEngineHost.ExitHandshake;

            // 設定は読み取り専用で開き、セッション開始のたびに固定し直す。
            var store = new JsonSettingsStore(AppPaths.ConfigPath, readOnly: true);
            var snapshot = store.Load().Settings;
            var protector = new DpapiSecretProtector();
            var network = new NetworkContext(() => ProxyConfig.FromSettings(snapshot.Proxy, protector), ProxyEnvironment.Capture());
            var chatGpt = new ChatGptAuthService(network, new ChatGptTokenStore(AppPaths.ChatGptTokenPath, protector));
            var polisher = new SettingsTextPolisher(() => snapshot, protector, network, chatGpt);
            // ローカル認識は常駐アプリと同じ認識ワーカー（子プロセス）を区間専用の動作で使う。子・モデル・推論状態はセッション内で再利用し、セッション終了・取消・切断・終了で回収する。
            var models = new ModelManager(AppPaths.ModelsDirectory, ModelCatalog.Embedded(), network);
            var native = new NativeRuntime(resources, AppPaths.RuntimeCacheRoot, AppInfo.Version, NativeRuntime.CurrentRid());
            var forceCpu = string.Equals(Environment.GetEnvironmentVariable("WHISPARROT_BACKEND"), "cpu", StringComparison.OrdinalIgnoreCase);
            using var local = new WhisperRecognizer(new WhisperRecognizerOptions(
                "", forceCpu ? ["cpu"] : ["vulkan", "cpu"], native.AvailableBackends,
                ModelResolver: () =>
                {
                    var id = snapshot.Recognition.Model;
                    return new ModelTarget(models.PathOf(id), models.CheckReady(id));
                },
                // 区間専用: 言語・スレッド数・音声コンテキスト（区間長から）を録音開始時に固定し、推論状態までセッション内で再利用する。常駐・ファイル入力は従来の一括認識のまま。
                Segment: new LocalSegmentOptions(() => snapshot.Recognition.Language, IntervalSeconds: () => snapshot.Streaming.EffectiveLocalIntervalSeconds)));
            // Nemotron（連続認識）。モデルを保持する認識ワーカーは接続の寿命まで 1 個だけ保ち、hello.ok の後に読み取り専用の設定から先行準備する。
            // セッションごとの回収では残し（同じ接続の二度目は準備済み）、接続が終わるとき（下の using）に回収する。モデルの取得はこの子では行わない。
            using var diagnostics = new JsonlDiagnosticLog(AppPaths.DiagnosticsDirectory, AppInfo.DisplayVersion, component: "engine");
            using var nemotron = NemotronEngine.Create(NemotronEngine.DefaultWorkerPath, NemotronModel.DefaultPath);
            nemotron.LogComponent = "engine";
            nemotron.Diagnostics = diagnostics;
            var nemotronWanted = false; // 直近に固定した設定で Nemotron を選んでいるか（先行準備の切替の検出）
            static bool Wants(AppSettings s) => s.Recognition.Engine == RecognitionEngine.Local && s.Recognition.LocalEngine == LocalEngine.Nemotron;
            var recognition = new SettingsRecognizer(() => snapshot, protector, network, local, continuous: nemotron);
            using var recorder = new WasapiRecorder(() => snapshot.MicrophoneId);
            using var coordinator = new SessionCoordinator(recorder, recognition, new NoInjector(), polisher, null, () => snapshot.Streaming) { Diagnostics = diagnostics };

            var host = new VoiceEngineHost(coordinator, new VoiceEngineOptions
            {
                // 設定の再読込は capture.begin のたびに行う。先行準備と一致すれば（準備済みなら）そのまま使い、変わっていれば切り替える。
                BeforeCapture = () =>
                {
                    snapshot = store.Load().Settings;
                    var wants = Wants(snapshot);
                    if (wants && !nemotronWanted) nemotron.PrepareInBackground();
                    else if (!wants && nemotronWanted) nemotron.ReleaseWhenIdle();
                    nemotronWanted = wants;
                },
                ReleaseRecognizer = () => local.ReleaseWorkerAsync(WorkerReleaseWait),
                OnHandshake = () =>
                {
                    nemotronWanted = Wants(snapshot);
                    if (nemotronWanted) nemotron.PrepareInBackground(); // 待たない（接続・ハンドシェイクを準備で遅らせない）
                },
                Diagnostics = diagnostics,
            });
            return host.RunAsync(handoff, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            return 1; // 静かに終了する（本文・秘密を出さない）
        }
    }

    /// <summary>エンジンモードに投入はない。呼ばれたら失敗にする（区間経路は <see cref="ISegmentSink"/> へ出す）。</summary>
    private sealed class NoInjector : ITextInjector
    {
        public Task<InjectResult> InjectAsync(string text, CancellationToken ct) =>
            Task.FromResult(new InjectResult(InjectOutcome.Failed, "エンジンモードでは入力しません"));
    }
}
