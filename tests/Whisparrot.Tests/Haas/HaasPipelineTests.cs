using Whisparrot.Core;
using Whisparrot.Core.Settings;
using Whisparrot.Infrastructure.Haas;
using Whisparrot.Infrastructure.Network;
using Whisparrot.Infrastructure.Recognition;
using Whisparrot.Infrastructure.Settings;

namespace Whisparrot.Tests.Haas;

/// <summary>
/// 単体パイプライン接続: 録音（偽）→ Coordinator の連続認識経路 → 本物の HaasEngine（偽ワーカー）→ 確定区間の投入。
/// 区間の確定が一度ずつ・順番に投入されること、無音では何も入らないこと、障害でも確定済みが残ることを確かめる。
/// </summary>
public sealed class HaasPipelineTests : IDisposable
{
    private const long ModelBytes = 1000;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "haas-pipe-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHaasWorker _worker = new();
    private readonly FakeHaasRuntime _runtime = new();
    private readonly FakeStreamingRecorder _rec = new();
    private readonly FakeInjector _inj = new() { NextTarget = new FakeTarget("t") };
    private readonly HaasEngine _engine;
    private readonly SessionCoordinator _c;
    private readonly List<SessionNotice> _notices = [];
    private readonly List<string> _backends = [];

    private sealed class Source(HaasEngine e) : IRecognitionSource
    {
        public RecognitionSetup Prepare() => new RecognitionSetup.Ready(RecognitionEngine.Local, (_, _) => throw new InvalidOperationException(), null, null, e);
    }

    public HaasPipelineTests()
    {
        Directory.CreateDirectory(_dir);
        var model = Path.Combine(_dir, "m.safetensors");
        File.WriteAllBytes(model, new byte[ModelBytes]);
        _engine = new HaasEngine(_runtime, model, _worker, null, (_, _) => Task.FromResult(HaasModelStatus.Ok), TimeSpan.FromSeconds(5), ModelBytes, 1);
        _c = new SessionCoordinator(_rec, new Source(_engine), _inj, null, null, () => new StreamingSettings(false, 4))
        {
            StreamingLimits = new StreamingLimits { Tick = TimeSpan.FromMilliseconds(10) },
        };
        _c.Noticed += n => { lock (_notices) _notices.Add(n); };
        _c.BackendReported += b => { lock (_backends) _backends.Add(b); };
    }

    public void Dispose()
    {
        _c.Dispose();
        _engine.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string[] Messages { get { lock (_notices) return _notices.Select(n => n.Message).ToArray(); } }
    private Task InState(SessionState s) => Wait.UntilAsync(() => _c.Snapshot.State == s, $"state {s} (now {_c.Snapshot.State})");

    /// <summary>録音側が 320 ms ずつ渡す形で PCM を流す。</summary>
    private void Feed(float[] pcm)
    {
        for (var i = 0; i < pcm.Length; i += 5120) _rec.PushData(pcm.AsSpan(i, Math.Min(5120, pcm.Length - i)).ToArray());
    }

    [Fact]
    public async Task Each_closed_segment_is_injected_once_in_order_and_the_tail_is_flushed_on_stop()
    {
        await _engine.EnsureReadyAsync(default);
        _c.Toggle();
        await InState(SessionState.Recording);
        Assert.Equal("haas", _c.Live.Engine); // 準備済み: 「Haas で認識中」
        Assert.Equal(RecognitionNote.None, _c.Live.Note);
        Feed(Signal.Concat(Signal.Tone(1.2), Signal.Silence(1)));
        await Wait.UntilAsync(() => _inj.Segments.Count == 1, "first segment injected");
        Assert.Equal("s1", _inj.Segments[0]); // 録音中に（区間が閉じた時点で）入る
        Feed(Signal.Concat(Signal.Tone(1.2), Signal.Silence(0.2)));
        await Task.Delay(100);
        Assert.Single(_inj.Segments); // 2 つ目はまだ閉じていない
        _c.Toggle();
        await InState(SessionState.Idle);
        Assert.Equal(["s1", " s2"], _inj.Segments.ToArray()); // 2 つ目以降は連続認識の区切り（先頭の空白）が付く // 停止で残区間を一度だけ閉じる。二重投入なし
        Assert.Equal(2, _worker.Decoded.Count);
        Assert.Contains("haas", _backends);
    }

    [Fact]
    public async Task Silence_alone_produces_no_injection_and_no_notice()
    {
        await _engine.EnsureReadyAsync(default);
        _c.Toggle();
        await InState(SessionState.Recording);
        Feed(Signal.Concat(Signal.Silence(3), Signal.Noise(3, 0.004)));
        await Task.Delay(200);
        _c.Toggle();
        await InState(SessionState.Idle);
        Assert.Empty(_inj.Segments);
        Assert.Empty(_worker.Decoded);
        Assert.DoesNotContain(Messages, m => m.Contains("認識"));
    }

    [Fact]
    public async Task A_cold_start_shows_preparing_buffers_the_audio_and_catches_up_without_losing_the_first_segment()
    {
        // 先行準備なし（コールド）: 録音開始から準備を合流して始め、準備後に先頭から認識する。
        _c.Toggle();
        await InState(SessionState.Recording);
        Assert.Equal("haas", _c.Live.Engine);
        Feed(Signal.Concat(Signal.Tone(1.2), Signal.Silence(1)));
        await Wait.UntilAsync(() => _inj.Segments.Count == 1, "injected after the worker became ready");
        Assert.Equal("s1", _inj.Segments[0]);
        Assert.Equal(RecognitionNote.None, _c.Live.Note);
        _c.Toggle();
        await InState(SessionState.Idle);
        Assert.Single(_inj.Segments);
        Assert.Equal(1, _worker.LaunchCount);
    }

    [Fact]
    public async Task A_decode_failure_keeps_the_confirmed_segments_and_ends_with_a_notice()
    {
        await _engine.EnsureReadyAsync(default);
        _c.Toggle();
        await InState(SessionState.Recording);
        Feed(Signal.Concat(Signal.Tone(1.2), Signal.Silence(1)));
        await Wait.UntilAsync(() => _inj.Segments.Count == 1, "first");
        _worker.DecodeErrorCode = "decode_failed";
        Feed(Signal.Concat(Signal.Tone(1.2), Signal.Silence(1)));
        await InState(SessionState.Idle);
        Assert.Equal(["s1"], _inj.Segments.ToArray()); // 失敗した区間は入れず、確定済みだけが残る
        Assert.Contains(Messages, m => m.Contains("認識を続けられなかった"));
    }

    [Fact]
    public async Task A_stuck_worker_at_stop_ends_within_the_drain_budget_and_keeps_confirmed_text()
    {
        await _engine.EnsureReadyAsync(default);
        _c.Toggle();
        await InState(SessionState.Recording);
        Feed(Signal.Concat(Signal.Tone(1.2), Signal.Silence(1)));
        await Wait.UntilAsync(() => _inj.Segments.Count == 1, "first");
        _worker.ExitOnDecode = true;                   // 停止時の残区間でワーカーが落ちる
        Feed(Signal.Tone(1));
        _c.Toggle();
        await InState(SessionState.Idle);
        Assert.Equal(["s1"], _inj.Segments.ToArray());
        Assert.Contains(Messages, m => m.Contains("認識"));
    }

    // ── 選択とフォールバック ──

    private static SettingsRecognizer Recognizer(LocalEngine engine, IContinuousRecognizer? nemotron, IContinuousRecognizer? haas, FakeRecognizer whisper)
    {
        var s = AppSettings.Default with { Recognition = AppSettings.Default.Recognition with { LocalEngine = engine } };
        var net = new NetworkContext(() => ProxyConfig.Environment, ProxyEnvironment.Empty);
        return new SettingsRecognizer(() => s, new DpapiSecretProtector(), net, whisper, null, nemotron, haas);
    }

    private sealed class StubContinuous(ContinuousStatus status) : IContinuousRecognizer
    {
        public ContinuousStatus Status { get; set; } = status;
        public string EngineId => "haas";
        public string DisplayName => "Haas";
        public string FailedCode => RecoveryCodes.HaasWorkerExit;
        public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IContinuousSession> BeginAsync(long forceEndpointMs, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void Haas_selected_and_ready_or_preparing_is_used_and_whisper_is_not_checked()
    {
        var whisper = new FakeRecognizer { NotReady = "なし" };
        var haas = new StubContinuous(new(ContinuousState.Preparing));
        var ready = Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Haas, null, haas, whisper).Prepare());
        Assert.Same(haas, ready.Continuous);
        Assert.Null(ready.Fallback);
    }

    [Fact]
    public void Unusable_haas_falls_back_to_whisper_for_this_run_only_with_the_haas_reason_and_never_to_cloud()
    {
        var whisper = new FakeRecognizer();
        var haas = new StubContinuous(new(ContinuousState.Unusable, "Haas のモデルが未取得です", RecoveryCodes.HaasModelMissing));
        var ready = Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Haas, null, haas, whisper).Prepare());
        Assert.Null(ready.Continuous);
        Assert.Equal(RecognitionEngine.Local, ready.Engine);
        Assert.Equal(RecoveryCodes.HaasModelMissing, ready.Fallback!.Code);
        Assert.Equal("haas", ready.Fallback.Engine);
        Assert.Contains("Haas", ready.Fallback.Notice);
        Assert.Contains("今回は Whisper", ready.Fallback.Notice);
        whisper.NotReady = "Whisper なし";
        var un = Assert.IsType<RecognitionSetup.Unconfigured>(Recognizer(LocalEngine.Haas, null, haas, whisper).Prepare()); // 両方不可ならマイクを開かない
        Assert.Contains("Haas", un.Reason);
    }

    [Fact]
    public void The_unusable_fallback_code_defaults_to_the_engine_failure_code()
    {
        var haas = new StubContinuous(new(ContinuousState.Unusable, "x"));
        var ready = Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Haas, null, haas, new FakeRecognizer()).Prepare());
        Assert.Equal(RecoveryCodes.HaasWorkerExit, ready.Fallback!.Code);
    }

    [Fact]
    public void File_input_and_the_engine_mode_without_haas_stay_on_whisper()
    {
        var whisper = new FakeRecognizer();
        var haas = new StubContinuous(new(ContinuousState.Ready));
        Assert.Null(Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Haas, null, haas, whisper).PrepareBatch()).Continuous);   // ファイル入力
        Assert.Null(Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Haas, null, null, whisper).Prepare()).Continuous);        // Haas を渡さない呼び出し側（エンジンモード）
    }

    [Fact]
    public void Selecting_another_engine_never_uses_the_haas_recognizer()
    {
        var haas = new StubContinuous(new(ContinuousState.Ready));
        var nemo = new StubContinuous(new(ContinuousState.Ready));
        Assert.Null(Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Whisper, nemo, haas, new FakeRecognizer()).Prepare()).Continuous);
        Assert.Same(nemo, Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Nemotron, nemo, haas, new FakeRecognizer()).Prepare()).Continuous);
        Assert.Same(haas, Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Haas, nemo, haas, new FakeRecognizer()).Prepare()).Continuous);
    }

    // ── 設定の読み書き ──

    [Fact]
    public void Local_engine_haas_round_trips_and_other_values_are_unchanged()
    {
        var now = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        var s = AppSettings.Default with { Recognition = AppSettings.Default.Recognition with { LocalEngine = LocalEngine.Haas } };
        var json = System.Text.Encoding.UTF8.GetString(SettingsJson.Serialize(s));
        Assert.Contains("\"local_engine\": \"haas\"", json.Replace("\":\"", "\": \""));
        var back = SettingsJson.Parse(json, now);
        Assert.Equal(SettingsLoadStatus.Loaded, back.Status);
        Assert.Equal(LocalEngine.Haas, back.Settings.Recognition.LocalEngine);
        Assert.Equal(s, back.Settings);
        Assert.Equal(1, back.Settings.SchemaVersion); // schema 1 のまま
        // 既定（Whisper）は書かない。Nemotron は従来どおり。
        Assert.DoesNotContain("local_engine", System.Text.Encoding.UTF8.GetString(SettingsJson.Serialize(AppSettings.Default)));
        var nemo = AppSettings.Default with { Recognition = AppSettings.Default.Recognition with { LocalEngine = LocalEngine.Nemotron } };
        Assert.Contains("nemotron", System.Text.Encoding.UTF8.GetString(SettingsJson.Serialize(nemo)));
    }

    [Fact]
    public void An_omitted_local_engine_means_whisper_and_an_unknown_one_is_not_accepted()
    {
        var now = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(LocalEngine.Whisper, SettingsJson.Parse("{\"schema_version\":1}", now).Settings.Recognition.LocalEngine);
        var bad = SettingsJson.Parse("{\"schema_version\":1,\"recognition\":{\"local_engine\":\"haas2\"}}", now);
        Assert.NotEqual(SettingsLoadStatus.Loaded, bad.Status);
    }

    [Fact]
    public void Haas_reason_codes_are_known_fixed_codes_with_user_text()
    {
        string[] codes =
        [
            RecoveryCodes.HaasRuntimeMissing, RecoveryCodes.HaasRuntimeInvalid, RecoveryCodes.HaasRuntimeExtractFailed, RecoveryCodes.HaasModelMissing,
            RecoveryCodes.HaasModelInvalid, RecoveryCodes.HaasModelDownloading, RecoveryCodes.HaasWorkerStartFailed, RecoveryCodes.HaasNotReady,
            RecoveryCodes.HaasDecodeTimeout, RecoveryCodes.HaasDecodeFailed, RecoveryCodes.HaasWorkerExit, RecoveryCodes.HaasProtocolError,
            RecoveryCodes.HaasQueueFull, RecoveryCodes.HaasHaneLinked,
        ];
        Assert.All(codes, c =>
        {
            Assert.True(RecoveryCodes.IsKnown(c));
            Assert.Equal(c, RecoveryCodes.Normalize(c));
            Assert.StartsWith("haas_", c);
            Assert.Contains("Haas", RecoveryCodes.Describe(c));
        });
        Assert.Equal(RecoveryCodes.Unknown, RecoveryCodes.Normalize("haas_made_up"));
    }
}
