using System.Windows;
using Whisparrot.App.Views;
using Whisparrot.App.Windows;
using Whisparrot.Core;
using Whisparrot.Core.Settings;
using Whisparrot.Infrastructure;
using Whisparrot.Infrastructure.Audio;
using Whisparrot.Infrastructure.ChatGpt;
using Whisparrot.Infrastructure.Logging;
using Whisparrot.Infrastructure.Hane;
using Whisparrot.Infrastructure.Models;
using Whisparrot.Infrastructure.Network;
using Whisparrot.Infrastructure.Haas;
using Whisparrot.Infrastructure.Nemotron;
using Whisparrot.Infrastructure.Polish;
using Whisparrot.Infrastructure.Recognition;
using Whisparrot.Infrastructure.Settings;
using Whisparrot.Infrastructure.Update;
using Whisparrot.Core.Update;

namespace Whisparrot.App;

/// <summary>トレイ常駐の組み立て（設計 §3.1 の「起動時の構成箇所」）。Core の具象への結線はここだけ。</summary>
internal static class TrayApp
{
    public static int Run(INativeResourceSource resources, bool afterUpdate = false)
    {
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        // 設定。読み込めなくても（未来 schema・壊れた JSON）起動はするが、ホットキーは有効化せず、ファイルにも触れない（設計 §8.2）。
        var settings = new SettingsService(new JsonSettingsStore(AppPaths.ConfigPath));
        var protector = new DpapiSecretProtector();
        var autostart = new AutostartService(Environment.ProcessPath!);
        var network = new NetworkContext(() => ProxyConfig.FromSettings(settings.Current.Proxy, protector), ProxyEnvironment.Capture());
        // 更新: 現在の版が SemVer として読めないとき（開発ビルド等）は確認しない（UpdateService が扱う）。
        var swapPlan = SwapPlan.For(Environment.ProcessPath!);
        var currentVersion = SemVer.TryParse(AppInfo.DisplayVersion, out var cv) ? cv : null;
        var updater = new UpdateService(settings, new ReleaseClient(network), currentVersion, swapPlan);
        WhisperRecognizer recognizer = null!;
        ModelManager models = null!;
        models = new ModelManager(AppPaths.ModelsDirectory, ModelCatalog.Embedded(), network,
            isInUse: id => recognizer?.LoadedModelPath is { } p && string.Equals(p, models.PathOf(id), StringComparison.OrdinalIgnoreCase));

        // Nemotron（単体モードのストリーミング認識）。モデルは Whisper とは別の ModelManager で NVIDIA 配布元から取得する。
        // ワーカーはトレイの寿命で 1 個だけ保持し、Nemotron を選んでいるときだけ先行準備する（選んでいなければ何も起動しない）。
        NemotronEngine nemotron = null!;
        var nemotronModels = new ModelManager(AppPaths.ModelsDirectory, NemotronModel.Catalog(), network, isInUse: _ => nemotron?.IsLoaded == true);
        nemotron = NemotronEngine.Create(NemotronEngine.DefaultWorkerPath, NemotronModel.DefaultPath, () => nemotronModels.DownloadingId is not null);
        bool WantsNemotron(AppSettings s) => s.Recognition.Engine == RecognitionEngine.Local && s.Recognition.LocalEngine == LocalEngine.Nemotron;

        // Haas（単体モードの一括認識。日本語専用・CPU）。ランタイム資産は exe に同梱した zip（開発時は exe 隣・環境変数で差し替え可）を検証して展開し、モデルは別の ModelManager で固定リビジョンから取得する。
        // ワーカーはトレイの寿命で 1 個だけ保持し、Haas を選んでいるときだけ先行準備する。
        HaasEngine haas = null!;
        var haasModels = new ModelManager(AppPaths.ModelsDirectory, HaasModel.Catalog(), network, isInUse: _ => haas?.IsLoaded == true);
        var haasRuntime = HaasRuntime.CreateDefault(AppInfo.Version, NativeRuntime.CurrentRid(), BundledHaas.Resources);
        haas = HaasEngine.Create(haasRuntime, HaasModel.DefaultPath, () => haasModels.DownloadingId is not null);
        bool WantsHaas(AppSettings s) => s.Recognition.Engine == RecognitionEngine.Local && s.Recognition.LocalEngine == LocalEngine.Haas;

        var native = new NativeRuntime(resources, AppPaths.RuntimeCacheRoot, AppInfo.Version, NativeRuntime.CurrentRid());
        var forceCpu = string.Equals(Environment.GetEnvironmentVariable("WHISPARROT_BACKEND"), "cpu", StringComparison.OrdinalIgnoreCase);
        recognizer = new WhisperRecognizer(new WhisperRecognizerOptions(
            "", forceCpu ? ["cpu"] : ["vulkan", "cpu"], native.AvailableBackends,
            ModelResolver: () =>
            {
                var id = settings.Current.Recognition.Model;
                return new ModelTarget(models.PathOf(id), models.CheckReady(id));
            }));
        var recorder = new WasapiRecorder(() => settings.Current.MicrophoneId);
        var injector = new TextInjector(() => settings.Current.Insertion);
        var chatGpt = new ChatGptAuthService(network, new ChatGptTokenStore(AppPaths.ChatGptTokenPath, protector));
        var polisher = new SettingsTextPolisher(() => settings.Current, protector, network, chatGpt);
        // 認識の選択（local / cloud）は録音開始時に固定する。ローカルの準備確認・ワーカーは既存の WhisperRecognizer のまま。
        var recognition = new SettingsRecognizer(() => settings.Current, protector, network, recognizer, continuous: nemotron, haas: haas);
        // Hane 連携（設計 §4.6）。既定 OFF。ON のときだけ、録音開始時に前景の Hane へ文脈を取りにいく。
        var haneLink = new SettingsHaneLink(() => settings.Current, new HaneClient());
        var coordinator = new SessionCoordinator(recorder, recognition, injector, polisher, haneLink, () => settings.Current.Streaming);
        // 信頼性のローカル診断（本文・文脈を含まない理由コードだけ。1 MiB × 3 世代・最長 7 日）。書き込めなくても録音・回収は続く。
        var diagnostics = new JsonlDiagnosticLog(AppPaths.DiagnosticsDirectory, AppInfo.DisplayVersion);
        coordinator.Diagnostics = diagnostics;
        nemotron.Diagnostics = diagnostics;
        haas.Diagnostics = diagnostics;

        var pill = new PillWindow();
        var recoveryWindow = new RecoveryWindow();
        var hotkey = new HotkeyService();
        using var tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = $"whisparrot {AppInfo.DisplayVersion}",
            Visible = true,
        };

        // 直近のセッションの認識先（設定画面の「今回の認識」）。ローカルの実行方式欄とは別に持つ。
        string? lastRecognition = null;
        coordinator.BackendReported += b => lastRecognition = b == "cloud" ? "クラウド" : $"ローカル（{b}）";

        // 更新の適用: 現 exe を退避→新 exe を本来のパスへ→新版を起動、のあと自分は終了する。失敗したら旧版のまま続ける。
        void ApplyUpdate()
        {
            var snap = coordinator.Snapshot;
            if (snap.State != SessionState.Idle || snap.HasPendingText)
            {
                tray.ShowBalloonTip(3000, "whisparrot", "入力の処理中です。終わってから更新してください。", System.Windows.Forms.ToolTipIcon.Info);
                return;
            }
            if (coordinator.HasUnresolvedRecovery)
            {
                // 更新で再起動すると回収できない。コピーまたは明示的な破棄を先に促す。
                tray.ShowBalloonTip(4000, "whisparrot", "未解決の入力結果があります。コピーするか破棄してから更新してください。", System.Windows.Forms.ToolTipIcon.Warning);
                recoveryWindow.Open();
                return;
            }
            UpdateLauncher.Preload();
            var result = ExeSwapper.Apply(swapPlan, () => UpdateLauncher.Start(swapPlan));
            Console.WriteLine($"update_swap={result.Outcome}");
            if (result.Outcome == SwapOutcome.Swapped) { app.Dispatcher.BeginInvoke(() => app.Shutdown()); return; }
            tray.ShowBalloonTip(6000, "whisparrot", result.Outcome == SwapOutcome.RolledBack
                ? $"更新を適用できませんでした。この版のまま続けます（{result.Detail}）" : "更新に失敗しました: " + result.Detail, System.Windows.Forms.ToolTipIcon.Warning);
        }

        SettingsWindow? settingsWindow = null;
        void OpenSettings(string? notice = null)
        {
            if (settingsWindow is not null) { settingsWindow.Activate(); return; }
            settingsWindow = new SettingsWindow(settings, protector, models, network, chatGpt, autostart,
                hk => (hotkey.TryReplace(hk, out var err), err), () => hotkey.Adopted, () => recognizer.LastBackend, notice, () => lastRecognition,
                updater, ApplyUpdate, new NemotronSettingsParts(nemotronModels, nemotron), new HaasSettingsParts(haasModels, haas, haasRuntime, BundledHaas.Notices()));
            settingsWindow.Closed += (_, _) => settingsWindow = null;
            settingsWindow.Show();
            settingsWindow.Activate();
        }

        var balloonOpensSettings = false;
        System.Windows.Forms.ToolStripItem engineItem = null!;
        void UpdateTrayText()
        {
            var hk = hotkey.Adopted;
            var name = $"whisparrot {AppInfo.DisplayVersion}";
            var cloud = settings.Current.Recognition.Engine == RecognitionEngine.Cloud;
            tray.Text = !settings.LoadResult.Usable ? $"{name}（設定エラー）"
                : hk is null ? $"{name}（ホットキー未登録: トレイから操作）" : $"{name}（{hk.Display}{(cloud ? "・クラウド認識" : "")}）";
            // 音声の送信先を、設定を開かなくても確認できるようにする（設計 §9.1）。
            var c = settings.Current.Recognition.Cloud;
            var host = CompatibleEndpointUrl.Validate(c.BaseUrl, out var u) is null && u is not null ? CompatibleEndpointUrl.DestinationHost(u) : "接続先未設定";
            engineItem.Text = cloud ? $"認識: クラウド（音声の送信先 {host}）"
                : settings.Current.Recognition.LocalEngine == LocalEngine.Nemotron ? "認識: ローカル・Nemotron（音声は送信しません）"
                : settings.Current.Recognition.LocalEngine == LocalEngine.Haas ? "認識: ローカル・Haas（音声は送信しません）" : "認識: ローカル（音声は送信しません）";
        }

        var menu = new System.Windows.Forms.ContextMenuStrip();
        engineItem = menu.Items.Add("認識");
        engineItem.Enabled = false;
        menu.Items.Add("設定", null, (_, _) => OpenSettings());
        menu.Items.Add("更新を確認", null, (_, _) => _ = updater.CheckAsync());
        var updateItem = menu.Items.Add("更新", null, (_, _) =>
        {
            if (updater.State == UpdateState.Ready) ApplyUpdate();
            else _ = updater.DownloadAsync();
        });
        updateItem.Visible = false;
        var toggleItem = menu.Items.Add("開始 / 停止", null, (_, _) => coordinator.Toggle());
        var cancelItem = menu.Items.Add("取消", null, (_, _) => coordinator.Cancel());
        // 入力結果の回収（既存の保持した一件・未投入の一件と共通）。ピルと同じ操作をトレイにも置く。メニュー項目はキーボードで選べる。
        void Balloon(string text, System.Windows.Forms.ToolTipIcon icon = System.Windows.Forms.ToolTipIcon.Info) =>
            tray.ShowBalloonTip(3000, "whisparrot", text, icon);
        void CopyRecovery(bool includeSent)
        {
            if (coordinator.Recovery is not { } v) return;
            var ok = coordinator.TryCopyRecovery(v.RecordingId, includeSent, text => { System.Windows.Clipboard.SetText(text); return true; }, out var refusal);
            // 成功しても本文は破棄まで保持する。失敗は状態を変えず、もう一度試せる。
            Balloon(ok ? "コピーしました。破棄するまで本文は保持されます" : refusal ?? "コピーできませんでした", ok ? System.Windows.Forms.ToolTipIcon.Info : System.Windows.Forms.ToolTipIcon.Warning);
        }
        void RequestReinject(bool includeSent)
        {
            if (coordinator.Recovery is not { } v) return;
            if (!hotkey.TryRegisterReinjectConfirm(out var err))
            {
                // 確認キーを登録できなければ、入力先を確実に記録できないので始めない（コピーは使える）。
                Balloon($"再投入の確認キー {HotkeyService.ReinjectKey.Display} を登録できませんでした（{err}）。コピーしてください", System.Windows.Forms.ToolTipIcon.Warning);
                return;
            }
            coordinator.RequestReinject(v.RecordingId, includeSent);
        }
        void DiscardRecovery()
        {
            if (coordinator.Recovery is not { } v) return;
            var answer = System.Windows.MessageBox.Show("この入力結果の本文を破棄します。破棄すると回収できません。よろしいですか？", "whisparrot",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer == MessageBoxResult.Yes) coordinator.DismissRecovery(v.RecordingId);
        }
        var openRecoveryItem = menu.Items.Add("入力結果を開く(&O)", null, (_, _) => recoveryWindow.Open());
        var copyRecoveryItem = menu.Items.Add("入力結果をコピー(&C)", null, (_, _) => CopyRecovery(false));
        var reinjectItem = menu.Items.Add("入力先を指定して再投入(&R)", null, (_, _) => RequestReinject(false));
        var confirmAppliedItem = menu.Items.Add("反映を確認(&A)", null, (_, _) => { if (coordinator.Recovery is { } v) coordinator.ConfirmApplied(v.RecordingId); });
        var discardRecoveryItem = menu.Items.Add("入力結果を破棄(&D)", null, (_, _) => DiscardRecovery());
        var recoveryItems = new[] { openRecoveryItem, copyRecoveryItem, reinjectItem, confirmAppliedItem, discardRecoveryItem };
        foreach (var item in recoveryItems) item.Visible = false;
        recoveryWindow.CopyRequested += (_, includeSent) => CopyRecovery(includeSent);
        recoveryWindow.ReinjectRequested += (_, includeSent) => RequestReinject(includeSent);
        recoveryWindow.ConfirmAppliedRequested += id => coordinator.ConfirmApplied(id);
        recoveryWindow.DiscardRequested += id => coordinator.DismissRecovery(id);
        pill.ResultsClicked += () => recoveryWindow.Open();
        pill.ReinjectCancelClicked += coordinator.CancelReinject;
        // 再投入の確認キーが押された: この時点の前景・フォーカスを入力先にして一度だけ送る（試行番号は登録時の回収データから）。
        hotkey.ReinjectConfirmPressed += () => app.Dispatcher.BeginInvoke(() =>
        {
            if (coordinator.Recovery is { Reinject: ReinjectPhase.AwaitingTarget } v) coordinator.ConfirmReinject(v.Attempt);
        });
        SessionSnapshot lastSnapshot = coordinator.Snapshot;
        void RenderRecovery(RecoveryView? view)
        {
            foreach (var item in recoveryItems) item.Visible = view is not null && (view.HasUnresolved || view.OnlyPlainSent);
            if (view is null || view.Reinject != ReinjectPhase.AwaitingTarget) hotkey.UnregisterReinjectConfirm(); // 確認キーは確認待ちの間だけ登録する
            if (view?.Reinject == ReinjectPhase.AwaitingTarget) recoveryWindow.Hide(); // 入力先へフォーカスを戻せるよう閉じる（本文は残る）
            else recoveryWindow.Update(view);
            pill.ShowState(lastSnapshot.State, lastSnapshot.Engine, view);
        }
        coordinator.RecoveryChanged += view => app.Dispatcher.BeginInvoke(() => RenderRecovery(view));
        // 未解決の結果があって録音を始められなかった: ピルを開き、確認・コピー後に閉じる・明示破棄を求める。
        coordinator.RecoveryPrompted += view => app.Dispatcher.BeginInvoke(() =>
        {
            RenderRecovery(view);
            recoveryWindow.Open();
        });
        // 新しい版の通知はトレイのバルーン（クリックで設定を開く）。確認の失敗は通知しない。ダウンロードの失敗・準備完了は通知する。
        updater.Changed += newlyAvailable => app.Dispatcher.BeginInvoke(() =>
        {
            var c = updater.Candidate;
            updateItem.Visible = c is not null && updater.State is UpdateState.Available or UpdateState.Ready or UpdateState.Failed;
            updateItem.Text = updater.State == UpdateState.Ready ? $"更新を適用（再起動）{c?.Tag}" : $"更新をダウンロード {c?.Tag}";
            if (newlyAvailable)
            {
                balloonOpensSettings = true;
                tray.ShowBalloonTip(5000, "whisparrot", $"新しい版 {c!.Tag} があります（クリックで設定を開く）", System.Windows.Forms.ToolTipIcon.Info);
            }
            else if (updater.State == UpdateState.Failed)
            {
                balloonOpensSettings = true;
                tray.ShowBalloonTip(5000, "whisparrot", (updater.Message ?? "更新に失敗しました") + "（クリックで設定を開く）", System.Windows.Forms.ToolTipIcon.Warning);
            }
            else if (updater.State == UpdateState.Ready)
            {
                balloonOpensSettings = true;
                tray.ShowBalloonTip(5000, "whisparrot", $"{c!.Tag} の準備ができました。設定または右クリックから再起動して更新できます", System.Windows.Forms.ToolTipIcon.Info);
            }
        });
        var resetItem = menu.Items.Add("壊れた設定ファイルを退避して初期化", null, (_, _) =>
        {
            try
            {
                var backup = settings.BackupAndReset();
                tray.ShowBalloonTip(4000, "whisparrot", $"config.json を {System.IO.Path.GetFileName(backup)} へ退避しました。再起動するとホットキーが有効になります。", System.Windows.Forms.ToolTipIcon.Info);
            }
            catch (Exception ex) { tray.ShowBalloonTip(4000, "whisparrot", ex.Message, System.Windows.Forms.ToolTipIcon.Warning); }
        });
        resetItem.Visible = settings.LoadResult.Status is SettingsLoadStatus.Corrupt or SettingsLoadStatus.Invalid;
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("終了", null, (_, _) => app.Dispatcher.BeginInvoke(() =>
        {
            if (coordinator.HasUnresolvedRecovery)
            {
                // 終了すると未解決の本文は回収できない（履歴・ファイル退避は持たない）。回収または明示破棄を促す。
                recoveryWindow.Open();
                var answer = System.Windows.MessageBox.Show("未解決の入力結果があります。終了すると回収できません。破棄して終了しますか？", "whisparrot",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes) return;
            }
            app.Shutdown();
        }));
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) app.Dispatcher.BeginInvoke(() => OpenSettings()); };

        pill.StopClicked += coordinator.Stop;
        pill.CancelClicked += coordinator.Cancel;
        recorder.LevelChanged += level => app.Dispatcher.BeginInvoke(() => pill.PushLevel(level));
        coordinator.StateChanged += s => app.Dispatcher.BeginInvoke(() =>
        {
            lastSnapshot = s;
            pill.ShowState(s.State, s.Engine, coordinator.Recovery);
        });
        // 認識の状況（準備中・遅れ・Whisper フォールバック・暫定文）。状態の更新の後に反映する（Dispatcher の順序は投入順）。
        coordinator.LiveChanged += live => app.Dispatcher.BeginInvoke(() => pill.ShowLive(live));
        // 失敗の通知は短く（3 秒以内）。クラウド認識の失敗は、通知をクリックして設定を開き原因を確認できる。
        coordinator.Noticed += n => app.Dispatcher.BeginInvoke(() =>
        {
            balloonOpensSettings = n.Kind == NoticeKind.Error && settings.Current.Recognition.Engine == RecognitionEngine.Cloud;
            tray.ShowBalloonTip(2500, "whisparrot", balloonOpensSettings ? n.Message + "（クリックで設定を開く）" : n.Message,
                n.Kind is NoticeKind.Error or NoticeKind.Warning ? System.Windows.Forms.ToolTipIcon.Warning : System.Windows.Forms.ToolTipIcon.Info);
        });
        tray.BalloonTipClicked += (_, _) => { if (balloonOpensSettings) { balloonOpensSettings = false; OpenSettings(); } };
        // 前景が Hane のときは制御チャネルで Hane の音声コンポジションへ伝え、単体は始めない。それ以外・不通は従来どおり単体。
        var router = new HotkeyRouter(new ForegroundProbe(), new HaneControlClient(), coordinator.Toggle);
        hotkey.Pressed += () => _ = router.HandleAsync();

        // 適用範囲（設計 §3.2）: ホットキー・自動起動は設定画面の保存時に即時。モデル・マイクは次のセッションから。
        // プロキシは次の通信（クライアント生成）から。ここでは待機中の認識子だけを解放する。
        settings.Changed += (old, next) => app.Dispatcher.BeginInvoke(() =>
        {
            if (!old.Hane.Enabled && next.Hane.Enabled) _ = Task.Run(HaneClient.WarmUp);
            if (old.Recognition.Model != next.Recognition.Model
                || (old.Recognition.Engine != next.Recognition.Engine && next.Recognition.Engine == RecognitionEngine.Cloud))
                recognizer.ReleaseIdleWorker();
            // Nemotron: 選んだら先行準備を始め、外したらワーカー（モデル）を回収する（録音中なら終了後）。
            if (WantsNemotron(next) && !WantsNemotron(old)) nemotron.PrepareInBackground();
            else if (!WantsNemotron(next) && WantsNemotron(old)) nemotron.ReleaseWhenIdle();
            // Haas: 同じく、選んだら先行準備を始め、外したらワーカー（モデル）を回収する。
            if (WantsHaas(next) && !WantsHaas(old)) haas.PrepareInBackground();
            else if (!WantsHaas(next) && WantsHaas(old)) haas.ReleaseWhenIdle();
            if (old.Updates.IncludePrerelease != next.Updates.IncludePrerelease) _ = updater.CheckAsync(); // チャンネルを切り替えたら候補を取り直す
            UpdateTrayText();
        });

        app.Startup += (_, _) =>
        {
            if (!settings.LoadResult.Usable)
            {
                Console.WriteLine("settings_error=" + settings.LoadResult.Status);
                UpdateTrayText();
                tray.ShowBalloonTip(6000, "whisparrot", settings.LoadResult.Describe(), System.Windows.Forms.ToolTipIcon.Error);
                return;
            }

            // 採用キーは保存しない（設定のキーは設定ウィンドウでの明示保存だけが変える）。
            var adopted = hotkey.Register(new SettingsHotkeyStore(settings).NegotiationOrder());
            UpdateTrayText();
            foreach (var (display, ok, error) in hotkey.Attempts)
                Console.WriteLine($"hotkey {display}: {(ok ? "OK" : $"FAILED win32_error={error}")}");
            Console.WriteLine($"hotkey_adopted={adopted?.Display ?? "(none)"}");
            if (adopted is null)
                tray.ShowBalloonTip(4000, "whisparrot", "ホットキーを登録できませんでした。トレイのメニューから開始/停止できます。", System.Windows.Forms.ToolTipIcon.Warning);

            // 更新: 再起動直後の起動が最後まで進んだ印（次回の通常起動で旧版の退避を片付ける）。起動時と 1 日 1 回の確認。
            if (afterUpdate) ExeSwapper.MarkHealthy(swapPlan);
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                using var daily = new PeriodicTimer(TimeSpan.FromHours(24));
                do { if (settings.Current.Updates.AutoCheck) await updater.CheckAsync(); }
                while (await daily.WaitForNextTickAsync());
            });

            if (settings.Current.Hane.Enabled) _ = Task.Run(HaneClient.WarmUp); // 初回の文脈取得を予算内に収める
            try { autostart.Apply(settings.Current.Autostart); } // exe を移動した後の修復を含む
            catch (Exception ex) { Console.WriteLine("autostart_sync_failed=" + ex.GetType().Name); }

            // Nemotron を選んでいれば、起動時にモデルの検証とワーカーの起動・ウォームアップを背景で済ませる（録音開始の処理に載せない）。
            if (WantsNemotron(settings.Current)) nemotron.PrepareInBackground();
            // Haas も同様（ランタイムの検証・展開、モデルの検証、起動・ウォームアップを背景で済ませる）。
            if (WantsHaas(settings.Current)) haas.PrepareInBackground();

            // 初回起動の導線: ローカル選択中にモデルが使えなければ設定を開く（検証は背景で行い、キャッシュも温める）。
            // クラウド選択時はローカルモデルを要求しない（案内も検証もしない）。
            if (settings.Current.Recognition.Engine == RecognitionEngine.Cloud)
            {
                Console.WriteLine("recognition_engine=cloud");
                return;
            }
            _ = Task.Run(async () =>
            {
                var id = settings.Current.Recognition.Model;
                var st = await models.GetStatusAsync(id);
                Console.WriteLine($"model_status {id}={st.State}");
                if (st.State != ModelState.Ready)
                    await app.Dispatcher.BeginInvoke(() => OpenSettings($"モデル「{id}」が使えません（{(st.State == ModelState.NotDownloaded ? "未取得" : "壊れています")}）。「ローカル認識」で取得してください。"));
            });
        };
        app.Exit += (_, _) =>
        {
            hotkey.Dispose();
            coordinator.Dispose();
            diagnostics.Dispose();
            recognizer.Dispose();
            nemotron.Dispose();
            haas.Dispose();
            recorder.Dispose();
            tray.Visible = false;
        };
        return app.Run();
    }
}
