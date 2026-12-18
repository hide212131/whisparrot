using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Whisparrot.Core;
using Whisparrot.Core.Settings;
using Whisparrot.Infrastructure.Haas;
using Whisparrot.Infrastructure.Network;
using Whisparrot.Infrastructure.Recognition;
using Whisparrot.Infrastructure.Settings;
using Whisparrot.Tests.Voice;

namespace Whisparrot.Tests.Haas;

/// <summary>
/// Haas フェーズ 2: エンジンモード（voice/1）。録音（偽）→ Coordinator のエンジン経路 → 本物の HaasEngine（偽ワーカー）→ voice/1 のイベント。
/// 区間を閉じてデコードが終わってから <c>segment.raw</c> を seq つきで送り、整文は同じ seq で後から返す。開始前に使えなければ Whisper かセッション失敗、
/// 開始後の障害は同じ録音で Whisper へ切り替えずに失敗で終える。診断は voice/1 の sessionId・区間番号つきで本文を含めない。
/// </summary>
public sealed class HaasEngineModeTests : IDisposable
{
    private const long ModelBytes = 1000;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "haas-eng-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHaasWorker _worker = new();
    private readonly FakeHaasRuntime _runtime = new();
    private readonly FakeRecognizer _whisper = new();
    private readonly CapturingLog _log = new();
    private readonly List<IDisposable> _disposables = [];
    private HaasEngine _engine = null!;

    private sealed class CapturingLog : IDiagnosticLog
    {
        private readonly ConcurrentQueue<DiagnosticEntry> _entries = new();
        public DiagnosticEntry[] Entries => _entries.ToArray();
        public void Write(DiagnosticEntry entry) => _entries.Enqueue(entry);
        public DiagnosticEntry[] Of(string stage, string outcome) => Entries.Where(e => e.Stage == stage && e.Outcome == outcome).ToArray();
    }

    private sealed class Source(Func<RecognitionSetup> prepare) : IRecognitionSource
    {
        public RecognitionSetup Prepare() => prepare();
    }

    public HaasEngineModeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
        _engine?.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private HaasEngine NewEngine(Func<HaasMemorySnapshot?>? memory = null)
    {
        var model = Path.Combine(_dir, "m.safetensors");
        File.WriteAllBytes(model, new byte[ModelBytes]);
        _engine = new HaasEngine(_runtime, model, _worker, null, (_, _) => Task.FromResult(HaasModelStatus.Ok), TimeSpan.FromSeconds(5), ModelBytes, 1, memory: memory)
        {
            Diagnostics = _log,
            LogComponent = "engine",
        };
        return _engine;
    }

    private static StreamingLimits Fast(Func<StreamingLimits, StreamingLimits>? tweak = null)
    {
        var l = new StreamingLimits { Tick = TimeSpan.FromMilliseconds(10) };
        return tweak?.Invoke(l) ?? l;
    }

    /// <summary>Haas を選んだ設定で、本物の SettingsRecognizer（Haas ＋ 偽 Whisper）を使う。</summary>
    private SettingsRecognizer Recognizer()
    {
        var s = AppSettings.Default with { Recognition = AppSettings.Default.Recognition with { LocalEngine = LocalEngine.Haas } };
        var net = new NetworkContext(() => ProxyConfig.Environment, ProxyEnvironment.Empty);
        return new SettingsRecognizer(() => s, new DpapiSecretProtector(), net, _whisper, null, null, _engine);
    }

    private async Task<VoiceTestHost> StartAsync(Func<string, CancellationToken, Task<PolishResult>>? polish = null, StreamingLimits? limits = null, bool prepared = true, TimeSpan? polishTimeout = null)
    {
        if (_engine is null) NewEngine();
        if (prepared) await _engine.EnsureReadyAsync(default);
        var rig = new EngineRig(polish: polish, polishTimeout: polishTimeout, limits: limits ?? Fast(), source: Recognizer());
        rig.Coordinator.Diagnostics = _log;
        var host = await VoiceTestHost.StartAsync(rig, diagnostics: _log);
        _disposables.Add(rig);
        return host;
    }

    private static void Feed(VoiceTestHost h, float[] pcm)
    {
        for (var i = 0; i < pcm.Length; i += 5120) h.Rig.Recorder.PushData(pcm.AsSpan(i, Math.Min(5120, pcm.Length - i)).ToArray());
    }

    private static float[] Utterance() => Signal.Concat(Signal.Tone(1.2), Signal.Silence(1));

    private static JsonObject Raw(VoiceTestHost h, string id, int seq) => h.ForSession(id).Single(e => (string?)e["type"] == "segment.raw" && (int?)e["seq"] == seq);
    private static Task UntilRaw(VoiceTestHost h, string id, int seq) => h.UntilAsync(_ => h.ForSession(id).Any(e => (string?)e["type"] == "segment.raw" && (int?)e["seq"] == seq), $"raw {seq}");
    private static void AssertContract(VoiceTestHost h, string id) => Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
    private static JsonObject End(VoiceTestHost h, string id) => h.ForSession(id).Single(e => (string?)e["type"] == "session.end");

    // ── 区間 → 原文 → 整文 ──

    [Fact]
    public async Task A_closed_segment_is_sent_as_a_raw_only_after_its_decode_and_the_polished_text_follows_with_the_same_seq()
    {
        _worker.DecodeDelayMs = 300;
        await using var h = await StartAsync(polish: (s, _) => Task.FromResult(PolishResult.Success("整:" + s)));
        var id = await h.BeginAsync();
        Feed(h, Utterance());
        await Wait.UntilAsync(() => _worker.Decoded.Count == 1, "decode started");
        Assert.DoesNotContain(h.ForSession(id), e => (string?)e["type"] == "segment.raw"); // デコード中は原文を出さない
        await UntilRaw(h, id, 1);
        Assert.Equal("s1", (string?)Raw(h, id, 1)["text"]);
        Assert.Equal("pending", (string?)Raw(h, id, 1)["polish"]);
        Feed(h, Signal.Concat(Signal.Tone(1.2), Signal.Silence(0.2)));
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal("s2", (string?)Raw(h, id, 2)["text"]);
        var polished = h.ForSession(id).Where(e => (string?)e["type"] == "segment.polished").ToDictionary(e => (int)e["seq"]!, e => (string?)e["text"]);
        Assert.Equal("整:s1", polished[1]);
        Assert.Equal("整:s2", polished[2]);
        var end = End(h, id);
        Assert.Equal("completed", (string?)end["status"]);
        Assert.Equal(2, (int?)end["lastSeq"]);
        Assert.Equal(2, h.ForSession(id).Count(e => (string?)e["type"] == "segment.raw")); // 二重送出なし
        Assert.Equal(2, _worker.Decoded.Count);                                             // 二重デコードなし
        Assert.Equal(0, _whisper.Calls);
    }

    [Fact]
    public async Task Polish_gets_the_previous_raw_tail_up_to_200_characters_as_read_only_context()
    {
        _worker.TextFor = (seg, _) => seg == 1 ? new string('あ', 250) : "次";
        await using var h = await StartAsync(polish: (s, _) => Task.FromResult(PolishResult.Success(s)));
        var id = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, id, 1);
        Feed(h, Signal.Concat(Signal.Tone(1.2), Signal.Silence(0.2)));
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        var inputs = h.Rig.PolishInputs.ToArray();
        Assert.True(inputs.Single(i => i.Utterance.StartsWith('あ')).Context?.Previous is null or ""); // 最初の区間に直前の文脈はない
        var second = inputs.Single(i => i.Utterance == "次");
        Assert.Equal(PolishContext.PreviousMaxScalars, second.Context!.Previous.Length);
        Assert.All(second.Context.Previous, c => Assert.Equal('あ', c));
    }

    [Fact]
    public async Task The_polish_deadline_counts_from_the_raw_registration_not_from_the_segment_close()
    {
        // デコード 500 ms ＋ 整文 100 ms。期限が区間を閉じた時点から数えられると 3 秒（ここでは 450 ms）を超えて原文へ落ちる。
        _worker.DecodeDelayMs = 500;
        var limits = Fast(l => l with { ContinuousPolishCutoff = TimeSpan.FromMilliseconds(450) });
        await using var h = await StartAsync(polish: async (s, _) => { await Task.Delay(100); return PolishResult.Success("整:" + s); }, limits: limits);
        var id = await h.BeginAsync();
        Feed(h, Utterance());
        await h.StopAsync(id);
        await h.UntilEndAsync(id, 10000);
        var polished = h.ForSession(id).Single(e => (string?)e["type"] == "segment.polished");
        Assert.Equal("整:s1", (string?)polished["text"]);
        Assert.Equal("completed", (string?)End(h, id)["status"]);
    }

    [Fact]
    public async Task A_polish_that_misses_the_three_second_cutoff_falls_back_to_the_raw_with_a_timeout_code()
    {
        var limits = Fast(l => l with { ContinuousPolishCutoff = TimeSpan.FromMilliseconds(150) });
        await using var h = await StartAsync(polish: (_, ct) => new TaskCompletionSource<PolishResult>().Task.WaitAsync(ct), limits: limits);
        var id = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, id, 1);
        await h.UntilAsync(_ => h.ForSession(id).Any(e => (string?)e["type"] == "segment.polished"), "polished");
        var polished = h.ForSession(id).Single(e => (string?)e["type"] == "segment.polished");
        Assert.Equal("failed", (string?)polished["status"]);
        Assert.Equal("timeout", (string?)polished["code"]);
        Assert.Equal(1, (int?)polished["seq"]);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal("completed", (string?)End(h, id)["status"]); // 整文の失敗だけでセッションは失敗にしない
        Assert.Equal("s1", (string?)Raw(h, id, 1)["text"]);
    }

    [Fact]
    public async Task A_silent_segment_result_takes_a_seq_and_is_sent_as_silent()
    {
        _worker.TextFor = (seg, _) => seg == 1 ? "  " : "二つめ";
        await using var h = await StartAsync();
        var id = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, id, 1);
        Assert.Equal("silent", (string?)Raw(h, id, 1)["status"]);
        Feed(h, Signal.Concat(Signal.Tone(1.2), Signal.Silence(0.2)));
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal("二つめ", (string?)Raw(h, id, 2)["text"]);
        Assert.Equal(2, (int?)End(h, id)["lastSeq"]);
    }

    [Fact]
    public async Task Silence_alone_ends_completed_with_last_seq_zero_and_no_decode()
    {
        await using var h = await StartAsync();
        var id = await h.BeginAsync();
        Feed(h, Signal.Concat(Signal.Silence(2), Signal.Noise(2, 0.004)));
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        var end = End(h, id);
        Assert.Equal("completed", (string?)end["status"]);
        Assert.Equal(0, (int?)end["lastSeq"]);
        Assert.Empty(_worker.Decoded);
    }

    [Fact]
    public async Task A_second_session_on_the_same_connection_reuses_the_prepared_worker()
    {
        await using var h = await StartAsync();
        var a = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, a, 1);
        await h.StopAsync(a);
        await h.UntilEndAsync(a);
        var b = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, b, 1);
        await h.StopAsync(b);
        await h.UntilEndAsync(b);
        AssertContract(h, b);
        Assert.Equal(1, _worker.LaunchCount);
        Assert.Equal(1, (int?)Raw(h, b, 1)["seq"]); // seq は録音ごとに 1 から
    }

    [Fact]
    public async Task The_start_is_announced_while_the_worker_is_still_preparing_and_the_buffered_audio_is_decoded_after_ready()
    {
        await using var h = await StartAsync(prepared: false);
        var id = await h.BeginAsync(); // 準備を待たずに session.start
        Assert.Contains(h.ForSession(id), e => (string?)e["type"] == "session.start");
        Feed(h, Utterance());
        await UntilRaw(h, id, 1);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal("s1", (string?)Raw(h, id, 1)["text"]);
    }

    // ── 停止予算 ──

    [Fact]
    public void The_default_stop_budgets_fit_inside_the_hane_35_second_watch()
    {
        var l = new StreamingLimits();
        Assert.Equal(TimeSpan.FromSeconds(25), l.Flush);
        Assert.Equal(TimeSpan.FromSeconds(30), l.EngineColdDrain);
        Assert.True(l.EngineColdDrain < TimeSpan.FromSeconds(33));
    }

    [Fact]
    public async Task A_decode_that_never_returns_is_cut_at_the_stop_budget_and_the_session_ends_failed_without_waiting_for_the_recovery()
    {
        await using var h = await StartAsync(limits: Fast(l => l with { Flush = TimeSpan.FromMilliseconds(400), SendWindow = TimeSpan.FromMilliseconds(100) }));
        var id = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, id, 1);
        _worker.HangOnDecode = true;
        Feed(h, Utterance());
        await Wait.UntilAsync(() => _worker.Decoded.Count == 2, "second decode started");
        var sw = Stopwatch.StartNew();
        await h.StopAsync(id);
        await h.UntilEndAsync(id, 3000);
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(2000), $"ended after {sw.Elapsed}"); // 回収の猶予（abort 3 秒）を待たない
        AssertContract(h, id);
        var end = End(h, id);
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("timeout", (string?)end["code"]);
        Assert.Equal(1, (int?)end["lastSeq"]);
        Assert.Equal(1, h.ForSession(id).Count(e => (string?)e["type"] == "segment.raw"));
    }

    [Fact]
    public async Task Stopping_while_the_worker_is_not_ready_uses_the_shorter_engine_cold_budget()
    {
        _worker.NeverReady = true;
        var limits = Fast(l => l with { ContinuousColdDrain = TimeSpan.FromSeconds(20), EngineColdDrain = TimeSpan.FromMilliseconds(300) });
        await using var h = await StartAsync(limits: limits, prepared: false);
        var id = await h.BeginAsync();
        Feed(h, Signal.Tone(1));
        var sw = Stopwatch.StartNew();
        await h.StopAsync(id);
        await h.UntilEndAsync(id, 3000);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2.5), $"ended after {sw.Elapsed}");
        AssertContract(h, id);
        var end = End(h, id);
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal(0, (int?)end["lastSeq"]);
    }

    // ── 取消・切断 ──

    [Fact]
    public async Task Cancel_ends_cancelled_discards_the_pending_decode_and_keeps_the_worker_for_the_next_session()
    {
        _worker.DecodeDelayMs = 400;
        await using var h = await StartAsync();
        var a = await h.BeginAsync();
        Feed(h, Utterance());
        await Wait.UntilAsync(() => _worker.Decoded.Count == 1, "decode started");
        await h.CancelAsync(a);
        await h.UntilEndAsync(a, 3000);
        var end = End(h, a);
        Assert.Equal("cancelled", (string?)end["status"]);
        Assert.DoesNotContain(h.ForSession(a), e => (string?)e["type"] == "segment.raw"); // 遅れて返った結果は捨てる
        await Task.Delay(600);
        Assert.Equal("session.end", (string?)h.ForSession(a)[^1]["type"]); // 終端の後にイベントを出さない
        var b = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, b, 1);
        await h.StopAsync(b);
        await h.UntilEndAsync(b);
        AssertContract(h, b);
        Assert.Equal(1, _worker.LaunchCount); // 取消の後も同じワーカーを使える
    }

    [Fact]
    public async Task A_lost_connection_releases_the_recording_without_further_events()
    {
        await using var h = await StartAsync();
        var a = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, a, 1);
        h.Disconnect();
        await h.Engine!.WaitAsync(TimeSpan.FromSeconds(5));
        await Wait.UntilAsync(() => h.Rig.Coordinator.Snapshot.State == SessionState.Idle, "recording released");
        Assert.Equal(1, h.ForSession(a).Count(e => (string?)e["type"] == "segment.raw"));
    }

    // ── 開始前の判断 ──

    [Fact]
    public async Task An_unusable_haas_uses_whisper_for_that_session_only_and_logs_the_haas_reason()
    {
        NewEngine();
        _runtime.Available = false; // ランタイムなし → Haas は使用不能
        await using var h = await StartAsync(prepared: false);
        var a = await h.BeginAsync();
        Assert.Contains(h.ForSession(a), e => (string?)e["type"] == "session.start");
        h.Rig.Segment(1);
        await UntilRaw(h, a, 1);
        Assert.Equal("こんにちは", (string?)Raw(h, a, 1)["text"]); // Whisper の区間
        await h.StopAsync(a);
        await h.UntilEndAsync(a);
        AssertContract(h, a);
        Assert.Equal(0, _worker.LaunchCount);
        var fb = Assert.Single(_log.Of("recognizer", "fallback"));
        Assert.Equal(a, fb.SessionId);
        Assert.Equal(RecoveryCodes.HaasRuntimeMissing, fb.Reason);
        Assert.Equal("engine", fb.Component);
    }

    [Fact]
    public async Task When_neither_haas_nor_whisper_is_usable_the_session_ends_failed_without_a_start()
    {
        NewEngine();
        _runtime.Available = false;
        _whisper.NotReady = "Whisper なし";
        await using var h = await StartAsync(prepared: false);
        var id = await h.BeginAsync();
        var end = Assert.Single(h.ForSession(id));
        Assert.Equal("session.end", (string?)end["type"]);
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("recognition_failed", (string?)end["code"]);
        Assert.Equal(0, (int?)end["lastSeq"]);
        Assert.Equal(0, h.Rig.Recorder.StreamStarts); // マイクを開かない
        Assert.Equal(id, Assert.Single(_log.Of("session", "begin_rejected")).SessionId);
    }

    // ── 開始後の障害 ──

    [Fact]
    public async Task A_worker_killed_while_recording_ends_the_session_failed_quickly_without_switching_to_whisper()
    {
        await using var h = await StartAsync();
        var id = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, id, 1);
        var sw = Stopwatch.StartNew();
        _worker.Process!.Kill(); // 次の区間を待っている間に子が落ちる
        await h.UntilEndAsync(id, 3000);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"ended after {sw.Elapsed}");
        AssertContract(h, id);
        var end = End(h, id);
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("recognition_failed", (string?)end["code"]);
        Assert.Equal(1, (int?)end["lastSeq"]);
        Assert.Equal("s1", (string?)Raw(h, id, 1)["text"]); // 送出済みの原文は残り、再送されない
        Assert.Equal(1, h.ForSession(id).Count(e => (string?)e["type"] == "segment.raw"));
        Assert.Equal(0, _whisper.Calls);
        Assert.Equal(1, h.Rig.Recorder.StreamStarts);
        var failed = Assert.Single(_log.Of("recognizer", "failed"));
        Assert.Equal(id, failed.SessionId);
        Assert.Equal(RecoveryCodes.HaasWorkerExit, failed.Reason);
        Assert.Equal(2, failed.Seq); // 失敗した区間（次に確定するはずだった番号）
        Assert.Contains(_log.Of("stream", "failed"), e => e.SessionId == id && e.Reason == "recognition_failed");
    }

    [Fact]
    public async Task A_decode_error_ends_the_session_failed_and_the_engine_diagnostics_carry_the_session_id_the_seq_and_no_text()
    {
        _worker.TextFor = (seg, _) => "秘密の本文" + seg;
        await using var h = await StartAsync();
        var id = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, id, 1);
        _worker.DecodeErrorCode = "decode_failed";
        Feed(h, Utterance());
        await h.UntilEndAsync(id, 3000);
        AssertContract(h, id);
        var end = End(h, id);
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal(1, (int?)end["lastSeq"]);
        Assert.Equal(0, _whisper.Calls);
        var seg = Assert.Single(_log.Of("haas", "segment_failed"));
        Assert.Equal(id, seg.SessionId);
        Assert.Equal(2, seg.Seq);
        Assert.Equal(RecoveryCodes.HaasDecodeFailed, seg.Reason);
        Assert.Contains(_log.Of("haas", "segment_decoded"), e => e.SessionId == id && e.Seq == 1);
        Assert.All(_log.Entries, e =>
        {
            Assert.Equal("engine", e.Component);
            if (e.Reason is not null) Assert.True(RecoveryCodes.IsKnown(e.Reason), e.Reason);
            Assert.DoesNotContain("秘密", e.ToString());
        });
    }

    [Fact]
    public async Task A_worker_that_fails_to_become_ready_after_the_start_ends_the_session_failed()
    {
        _worker.InitErrorCode = "init_failed";
        await using var h = await StartAsync(prepared: false);
        var id = await h.BeginAsync();
        Feed(h, Signal.Tone(1));
        await h.UntilEndAsync(id, 5000);
        AssertContract(h, id);
        var end = End(h, id);
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("recognition_failed", (string?)end["code"]);
        Assert.Equal(0, _whisper.Calls);
    }

    [Fact]
    public async Task After_a_failed_session_the_next_one_gets_a_fresh_worker_or_falls_back_before_starting()
    {
        await using var h = await StartAsync();
        var a = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, a, 1);
        _worker.Process!.Kill();
        await h.UntilEndAsync(a, 3000);
        await Wait.UntilAsync(() => _worker.LaunchCount >= 2, "worker re-prepared in the background"); // 再準備は次の録音のため
        var b = await h.BeginAsync();
        Feed(h, Utterance());
        await UntilRaw(h, b, 1);
        await h.StopAsync(b);
        await h.UntilEndAsync(b);
        Assert.Equal("completed", (string?)End(h, b)["status"]);
    }

    // ── 先行準備 ──

    [Fact]
    public async Task The_handshake_hook_can_prepare_in_the_background_without_waiting_for_the_worker()
    {
        _worker.NeverReady = true; // 準備が終わらなくてもハンドシェイクは進む
        NewEngine();
        var rig = new EngineRig(source: Recognizer());
        _disposables.Add(rig);
        var started = false;
        await using var h = await VoiceTestHost.StartAsync(rig, onHandshake: () => { started = true; _engine.PrepareInBackground(); });
        Assert.True(started);
        Assert.NotNull(h.Hello);
        await Wait.UntilAsync(() => _worker.LaunchCount == 1, "background preparation launched the worker");
    }

    // ── 起動前のメモリ確認 ──

    [Fact]
    public void Memory_is_sufficient_only_when_both_physical_and_commit_headroom_cover_the_measured_peak()
    {
        Assert.True(HaasMemory.IsSufficient(null)); // 取得できなければ確認を省く
        Assert.True(HaasMemory.IsSufficient(new(HaasMemory.RequiredPhysical, HaasMemory.RequiredCommit)));
        Assert.False(HaasMemory.IsSufficient(new(HaasMemory.RequiredPhysical - 1, HaasMemory.RequiredCommit)));
        Assert.False(HaasMemory.IsSufficient(new(HaasMemory.RequiredPhysical, HaasMemory.RequiredCommit - 1)));
        Assert.True(HaasMemory.RequiredCommit > 4_400L * 1024 * 1024); // 実測のコミットピーク（約 4.4 GiB）より大きい
    }

    [Fact]
    public async Task Low_memory_makes_haas_unusable_without_launching_and_recovers_when_memory_is_available_again()
    {
        var low = true;
        NewEngine(() => low ? new HaasMemorySnapshot(HaasMemory.RequiredPhysical / 2, HaasMemory.RequiredCommit) : new HaasMemorySnapshot(HaasMemory.RequiredPhysical, HaasMemory.RequiredCommit));
        var status = _engine.Status;
        Assert.Equal(ContinuousState.Unusable, status.State);
        Assert.Equal(RecoveryCodes.HaasMemoryInsufficient, status.Code);
        await Assert.ThrowsAsync<RecognitionException>(() => _engine.EnsureReadyAsync(default));
        Assert.Equal(0, _worker.LaunchCount);
        Assert.Equal(0, _engine.Failures); // 失敗として数えず、使用不能も固定しない
        low = false;
        Assert.NotEqual(ContinuousState.Unusable, _engine.Status.State);
        await _engine.EnsureReadyAsync(default);
        Assert.Equal(1, _worker.LaunchCount);
    }

    [Fact]
    public async Task Memory_that_runs_out_between_the_status_check_and_the_launch_defers_the_preparation()
    {
        var calls = 0;
        NewEngine(() => ++calls <= 2 ? null : new HaasMemorySnapshot(0, 0)); // Status では足りて、起動直前の確認で足りない
        _ = _engine.Status;
        await Assert.ThrowsAnyAsync<RecognitionException>(() => _engine.EnsureReadyAsync(default));
        Assert.Equal(0, _worker.LaunchCount);
        Assert.Equal(RecoveryCodes.HaasMemoryInsufficient, _engine.LastFailureCode);
        Assert.Equal(0, _engine.Failures);
        Assert.Contains(_log.Of("haas", "prepare_deferred"), e => e.Reason == RecoveryCodes.HaasMemoryInsufficient);
    }

    [Fact]
    public async Task A_worker_that_runs_out_of_memory_while_loading_is_deferred_not_counted_and_not_pinned()
    {
        NewEngine();
        _worker.InitErrorCode = "worker_out_of_memory";
        await Assert.ThrowsAnyAsync<RecognitionException>(() => _engine.EnsureReadyAsync(default));
        Assert.Equal(RecoveryCodes.HaasMemoryInsufficient, _engine.LastFailureCode);
        Assert.Equal(0, _engine.Failures); // model_invalid なら使用不能に固定される。メモリ不足は次の機会に再試行する
        _worker.InitErrorCode = null;
        await _engine.EnsureReadyAsync(default);
    }

    [Fact]
    public async Task Low_memory_falls_back_to_whisper_for_the_engine_session_with_the_memory_reason()
    {
        NewEngine(() => new HaasMemorySnapshot(0, 0));
        await using var h = await StartAsync(prepared: false);
        var id = await h.BeginAsync();
        Assert.Contains(h.ForSession(id), e => (string?)e["type"] == "session.start");
        h.Rig.Segment(1);
        await UntilRaw(h, id, 1);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Equal(0, _worker.LaunchCount);
        Assert.Equal(RecoveryCodes.HaasMemoryInsufficient, Assert.Single(_log.Of("recognizer", "fallback")).Reason);
    }

    // ── Job Object のコミット上限 ──

    [Fact]
    public void The_worker_commit_limit_defaults_to_the_six_gib_budget_and_accepts_a_bounded_override()
    {
        Assert.Equal(6L << 30, HaasProcessLauncher.CommitLimitBytes);
        Assert.Equal(HaasProcessLauncher.CommitLimitBytes, HaasProcessLauncher.ResolveCommitLimit(null));
        Assert.Equal(HaasProcessLauncher.CommitLimitBytes, HaasProcessLauncher.ResolveCommitLimit("abc"));
        Assert.Equal(HaasProcessLauncher.CommitLimitBytes, HaasProcessLauncher.ResolveCommitLimit("1"));
        Assert.Equal(1024L << 20, HaasProcessLauncher.ResolveCommitLimit("1024"));
    }

    [Fact]
    public void A_process_in_the_commit_limited_job_cannot_commit_beyond_the_limit()
    {
        if (!OperatingSystem.IsWindows()) return;
        // 上限内の確保は成功し、上限を超える確保は失敗する（OS が拒否する）。
        static int Run(long? limitBytes, int allocMb)
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add($"Start-Sleep -Milliseconds 1500; try {{ $a = New-Object byte[] ({allocMb} * 1MB); for ($i = 0; $i -lt $a.Length; $i += 4096) {{ $a[$i] = 1 }}; exit 0 }} catch {{ exit 7 }}");
            using var p = Process.Start(psi)!;
            if (limitBytes is { } l) Assert.True(JobObject.AssignWithCommitLimit(p, l));
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60_000)) { p.Kill(); return -1; }
            return p.ExitCode;
        }
        Assert.Equal(0, Run(null, 600));                    // 上限なしなら通る
        Assert.NotEqual(0, Run(500L << 20, 900));           // 上限（500 MiB）を超える 900 MiB の確保は失敗する
    }
}
