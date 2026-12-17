using Whisparrot.Core;
using Whisparrot.Infrastructure.Haas;

namespace Whisparrot.Tests.Haas;

/// <summary>ホストの状態遷移（準備中・準備済み・使用不能）、失敗の数え方と一度だけの再起動、録音ごとの区間デコード、取消・回収。</summary>
public sealed class HaasEngineTests : IDisposable
{
    private const long ModelBytes = 1000;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "haas-eng-" + Guid.NewGuid().ToString("N"));
    private readonly string _model;
    private readonly FakeHaasWorker _worker = new();
    private readonly FakeHaasRuntime _runtime = new();
    private readonly List<DiagnosticEntry> _log = [];
    private bool _downloading;
    private HaasModelStatus _verify = HaasModelStatus.Ok;
    private int _verifyCalls;
    private HaasEngine? _engine;

    public HaasEngineTests()
    {
        Directory.CreateDirectory(_dir);
        _model = Path.Combine(_dir, "haas-ja-ternary.safetensors");
        File.WriteAllBytes(_model, new byte[ModelBytes]);
    }

    public void Dispose()
    {
        _engine?.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class Log(List<DiagnosticEntry> list) : IDiagnosticLog
    {
        public void Write(DiagnosticEntry entry) { lock (list) list.Add(entry); }
    }

    private HaasEngine Engine(TimeSpan? startTimeout = null, Func<double, TimeSpan>? decodeTimeout = null, TimeSpan? queueLimit = null, int? maxRetained = null, int threads = 3)
    {
        _engine?.Dispose();
        return _engine = new HaasEngine(_runtime, _model, _worker, () => _downloading,
            (_, _) => { Interlocked.Increment(ref _verifyCalls); return Task.FromResult(_verify); },
            startTimeout ?? TimeSpan.FromSeconds(5), ModelBytes, threads, decodeTimeout, queueLimit, maxRetained) { Diagnostics = new Log(_log) };
    }

    private string[] Outcomes { get { lock (_log) return _log.Select(e => e.Outcome).ToArray(); } }
    private string?[] Reasons { get { lock (_log) return _log.Select(e => e.Reason).ToArray(); } }

    private static async Task<List<ContinuousFinal>> Collect(IContinuousSession s)
    {
        var l = new List<ContinuousFinal>();
        await foreach (var e in s.Events.ReadAllAsync()) if (e is ContinuousFinal f) l.Add(f);
        return l;
    }

    private static async Task Feed(IContinuousSession s, float[] pcm, int chunk = 5120)
    {
        for (var i = 0; i < pcm.Length; i += chunk) await s.SendAsync(i, pcm.AsMemory(i, Math.Min(chunk, pcm.Length - i)), default);
    }

    // ── 状態 ──

    [Fact]
    public void Identity_for_diagnostics_and_ui()
    {
        var e = Engine();
        Assert.Equal("haas", e.EngineId);
        Assert.Equal("Haas", e.DisplayName);
        Assert.True(e.AnnouncesActive);
        Assert.Equal(RecoveryCodes.HaasHaneLinked, e.HaneLinkedCode);
    }

    [Fact]
    public void A_missing_model_is_unusable_with_its_code()
    {
        File.Delete(_model);
        var st = Engine().Status;
        Assert.Equal((ContinuousState.Unusable, RecoveryCodes.HaasModelMissing), (st.State, st.Code));
    }

    [Fact]
    public void A_model_of_the_wrong_size_is_invalid_without_hashing()
    {
        File.WriteAllBytes(_model, new byte[ModelBytes + 1]);
        var st = Engine().Status;
        Assert.Equal((ContinuousState.Unusable, RecoveryCodes.HaasModelInvalid), (st.State, st.Code));
        Assert.Equal(0, _verifyCalls);
    }

    [Fact]
    public void A_model_being_downloaded_is_unusable_for_this_run()
    {
        _downloading = true;
        var st = Engine().Status;
        Assert.Equal((ContinuousState.Unusable, RecoveryCodes.HaasModelDownloading), (st.State, st.Code));
    }

    [Fact]
    public void A_missing_runtime_asset_is_unusable()
    {
        _runtime.Available = false;
        var st = Engine().Status;
        Assert.Equal((ContinuousState.Unusable, RecoveryCodes.HaasRuntimeMissing), (st.State, st.Code));
    }

    [Fact]
    public async Task Before_preparation_the_state_is_preparing_and_after_it_is_ready()
    {
        var e = Engine();
        Assert.Equal(ContinuousState.Preparing, e.Status.State); // 未着手は準備中（録音側が合流して起動する）
        await e.EnsureReadyAsync(default);
        Assert.Equal(ContinuousState.Ready, e.Status.State);
        Assert.True(e.IsLoaded);
        Assert.Equal(1u, e.Generation);
        Assert.Equal(["Hello", "Init"], _worker.Seen);
        Assert.Equal((_model, "fp32", 3), (_worker.LastInit!.ModelPath, _worker.LastInit.Precision, _worker.LastInit.Threads));
    }

    [Fact]
    public async Task Preparation_started_in_the_background_is_joined_by_the_recording_request()
    {
        var e = Engine();
        e.PrepareInBackground();
        e.PrepareInBackground();
        await e.EnsureReadyAsync(default);
        await e.EnsureReadyAsync(default);
        Assert.Equal(1, _worker.LaunchCount); // 先行準備と録音からの要求は一つに合流する
        Assert.Equal(1, _runtime.EnsureCount);
        Assert.Equal(1, _verifyCalls);
    }

    [Fact]
    public async Task The_model_hash_is_not_recomputed_while_the_file_is_unchanged()
    {
        var e = Engine();
        await e.EnsureReadyAsync(default);
        e.ReleaseWhenIdle();
        await e.EnsureReadyAsync(default);
        Assert.Equal(2, _worker.LaunchCount);
        Assert.Equal(1, _verifyCalls);
        e.ReleaseWhenIdle();
        e.Invalidate();                           // 取得完了・置換: 検証結果を捨てて準備し直す（保持中のワーカーがなければ再検証する）
        await Wait.UntilAsync(() => _verifyCalls == 2, "re-verify");
    }

    [Theory]
    [InlineData(1, null, 1)]
    [InlineData(2, null, 1)]
    [InlineData(4, null, 3)]
    [InlineData(16, null, 8)]
    [InlineData(64, null, 8)]
    [InlineData(4, "2", 2)]
    [InlineData(4, "0", 3)]
    [InlineData(4, "abc", 3)]
    public void Thread_count_follows_the_design_formula(int cpus, string? env, int expected) =>
        Assert.Equal(expected, HaasEngine.ResolveThreads(cpus, env));

    [Fact]
    public void The_decode_watchdog_follows_the_design_formula()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), HaasEngine.DefaultDecodeTimeout(1));     // 下限 3 秒
        Assert.Equal(TimeSpan.FromSeconds(3), HaasEngine.DefaultDecodeTimeout(2));
        Assert.Equal(TimeSpan.FromSeconds(7), HaasEngine.DefaultDecodeTimeout(10));    // 10 × 0.5 + 2
        Assert.Equal(TimeSpan.FromSeconds(17), HaasEngine.DefaultDecodeTimeout(30));
    }

    // ── 準備の失敗 ──

    [Fact]
    public async Task A_model_that_fails_verification_is_unusable_and_is_not_started()
    {
        _verify = HaasModelStatus.HashMismatch;
        var e = Engine();
        await Assert.ThrowsAnyAsync<RecognitionException>(() => e.EnsureReadyAsync(default));
        var st = e.Status;
        Assert.Equal((ContinuousState.Unusable, RecoveryCodes.HaasModelInvalid), (st.State, st.Code));
        Assert.Equal(0, _worker.LaunchCount);
        Assert.Equal(RecoveryCodes.HaasModelInvalid, e.LastFailureCode);
    }

    [Theory]
    [InlineData(RecoveryCodes.HaasRuntimeInvalid)]
    [InlineData(RecoveryCodes.HaasRuntimeExtractFailed)]
    [InlineData(RecoveryCodes.HaasRuntimeMissing)]
    public async Task A_runtime_failure_is_unusable_with_the_reason_and_is_not_retried_in_the_background(string code)
    {
        _runtime.FailCode = code;
        var e = Engine();
        await Assert.ThrowsAnyAsync<RecognitionException>(() => e.EnsureReadyAsync(default));
        var st = e.Status;
        Assert.Equal(ContinuousState.Unusable, st.State);
        Assert.Equal(code, e.LastFailureCode);
        Assert.Equal(1, _runtime.EnsureCount);
        Assert.Equal(0, _worker.LaunchCount);
        Assert.Contains(code, Reasons);
    }

    [Fact]
    public async Task A_start_failure_is_restarted_once_and_then_the_engine_gives_up()
    {
        _worker.LaunchError = new FileNotFoundException();
        var e = Engine();
        await Assert.ThrowsAnyAsync<RecognitionException>(() => e.EnsureReadyAsync(default));
        var st = e.Status;
        Assert.Equal((ContinuousState.Unusable, RecoveryCodes.HaasWorkerStartFailed), (st.State, st.Code));
        Assert.Equal(2, _worker.LaunchCount); // 一度だけ再起動
        Assert.Contains("restart", Outcomes);
        Assert.Contains("gave_up", Outcomes);
    }

    [Fact]
    public async Task Not_ready_within_30_seconds_is_reported_as_haas_not_ready()
    {
        _worker.NeverReady = true;
        var e = Engine(startTimeout: TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<RecognitionException>(() => e.EnsureReadyAsync(default));
        Assert.Equal(RecoveryCodes.HaasNotReady, e.LastFailureCode);
        Assert.Equal(RecoveryCodes.HaasNotReady, e.Status.Code);
    }

    [Fact]
    public async Task A_user_action_clears_the_failure_record_and_prepares_again()
    {
        _runtime.FailCode = RecoveryCodes.HaasRuntimeInvalid;
        var e = Engine();
        await Assert.ThrowsAnyAsync<RecognitionException>(() => e.EnsureReadyAsync(default));
        Assert.Equal(ContinuousState.Unusable, e.Status.State);
        _runtime.FailCode = null;
        e.PrepareInBackground(); // 設定の保存・取得完了
        await e.EnsureReadyAsync(default);
        Assert.Equal(ContinuousState.Ready, e.Status.State);
        Assert.Null(e.LastFailureCode);
    }

    // ── 録音 ──

    [Fact]
    public async Task A_recording_decodes_each_closed_segment_once_in_order_and_sends_no_duplicate_audio()
    {
        var e = Engine();
        var pcm = Signal.Concat(Signal.Silence(0.5), Signal.Tone(1.5), Signal.Silence(1), Signal.Tone(2, 0.1), Signal.Silence(1), Signal.Tone(0.8, 0.3));
        var session = await e.BeginAsync(0, default);
        var finals = Collect(session);
        await Feed(session, pcm);
        await session.FinishAsync(TimeSpan.FromSeconds(10), default);
        var list = await finals;

        Assert.Equal(3, list.Count);
        Assert.Equal(["s1", "s2", "s3"], _worker.Decoded.Select(d => $"s{d.Segment}"));
        Assert.Equal(1UL, _worker.Decoded[0].Recording);
        Assert.True(list.Zip(list.Skip(1), (a, b) => b.DecodedSample > a.DecodedSample).All(x => x));
        Assert.Equal(pcm.Length, list[^1].DecodedSample);               // 停止時の残区間は末尾まで
        Assert.All(list.Take(2), f => Assert.False(f.Forced));
        // 子へ渡した音声は入力の一部だけで、同じサンプルを二度渡していない
        long prevEnd = 0;
        foreach (var (d, f) in _worker.Decoded.Zip(list))
        {
            var start = f.DecodedSample - d.Samples.Length;
            Assert.True(start >= prevEnd);
            Assert.True(d.Samples.AsSpan().SequenceEqual(pcm.AsSpan((int)start, d.Samples.Length)));
            prevEnd = f.DecodedSample;
        }
        Assert.Equal(3, _log.Count(l => l.Outcome == "segment_decoded"));
    }

    [Fact]
    public async Task A_recording_of_silence_yields_no_finals_and_never_calls_the_worker()
    {
        var e = Engine();
        var session = await e.BeginAsync(0, default);
        var finals = Collect(session);
        await Feed(session, Signal.Concat(Signal.Silence(20), Signal.Noise(10, 0.003)));
        await session.FinishAsync(TimeSpan.FromSeconds(5), default);
        Assert.Empty(await finals);
        Assert.Empty(_worker.Decoded);
    }

    [Fact]
    public async Task A_decoded_empty_text_is_passed_on_as_an_empty_final()
    {
        _worker.TextFor = (_, _) => "";
        var e = Engine();
        var session = await e.BeginAsync(0, default);
        var finals = Collect(session);
        await Feed(session, Signal.Concat(Signal.Tone(1), Signal.Silence(1)));
        await session.FinishAsync(TimeSpan.FromSeconds(5), default);
        Assert.Equal("", Assert.Single(await finals).Text); // 「実際にデコードした区間の空」は無音扱い（Coordinator 側）
    }

    [Fact]
    public async Task Consecutive_recordings_reuse_the_same_worker_with_distinct_recording_ids()
    {
        var e = Engine();
        for (var i = 0; i < 2; i++)
        {
            var session = await e.BeginAsync(0, default);
            var finals = Collect(session);
            await Feed(session, Signal.Concat(Signal.Tone(1), Signal.Silence(1)));
            await session.FinishAsync(TimeSpan.FromSeconds(5), default);
            Assert.Single(await finals);
        }
        Assert.Equal(1, _worker.LaunchCount);
        Assert.Equal([1UL, 2UL], _worker.Decoded.Select(d => d.Recording));
        Assert.Equal(1u, _worker.Decoded[1].Generation);
        Assert.Equal(0, e.Failures);
    }

    [Fact]
    public async Task PCM_must_be_contiguous()
    {
        var e = Engine();
        var session = await e.BeginAsync(0, default);
        await session.SendAsync(0, new float[5120], default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync(100, new float[5120], default));
        await session.AbortAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task A_decode_failure_ends_the_recording_with_a_fault_and_the_worker_is_rebuilt_in_the_background()
    {
        _worker.DecodeErrorCode = "decode_failed";
        var e = Engine();
        var session = await e.BeginAsync(0, default);
        var finals = Collect(session);
        var pcm = Signal.Concat(Signal.Tone(1), Signal.Silence(1.5), Signal.Tone(1));
        await Assert.ThrowsAnyAsync<Exception>(async () => { await Feed(session, pcm); await session.FinishAsync(TimeSpan.FromSeconds(5), default); await finals; });
        Assert.Equal(RecoveryCodes.HaasDecodeFailed, e.LastFailureCode);
        Assert.Equal(1, e.Failures);
        // 次の録音用に背景で一度だけ再準備する（このとき DecodeErrorCode を外せば使える）
        _worker.DecodeErrorCode = null;
        await Wait.UntilAsync(() => _worker.LaunchCount == 2, "restart");
        await e.EnsureReadyAsync(default);
        Assert.Equal(ContinuousState.Ready, e.Status.State);
    }

    [Fact]
    public async Task A_decode_timeout_is_reported_with_its_code_and_the_child_is_collected()
    {
        _worker.HangOnDecode = true;
        var e = Engine(decodeTimeout: _ => TimeSpan.FromMilliseconds(200));
        var session = await e.BeginAsync(0, default);
        var finals = Collect(session);
        await Assert.ThrowsAnyAsync<Exception>(async () => { await Feed(session, Signal.Concat(Signal.Tone(1), Signal.Silence(1))); await session.FinishAsync(TimeSpan.FromSeconds(5), default); await finals; });
        Assert.Equal(RecoveryCodes.HaasDecodeTimeout, e.LastFailureCode);
        Assert.True(_worker.Process!.Killed);
    }

    [Fact]
    public async Task The_child_dying_mid_recording_is_a_worker_exit_and_confirmed_segments_were_already_delivered()
    {
        var e = Engine();
        var session = await e.BeginAsync(0, default);
        var finals = new List<ContinuousFinal>();
        var reader = Task.Run(async () => { try { await foreach (var ev in session.Events.ReadAllAsync()) if (ev is ContinuousFinal f) finals.Add(f); } catch { } });
        await Feed(session, Signal.Concat(Signal.Tone(1), Signal.Silence(1)));   // 1 区間目が閉じて確定する
        await Wait.UntilAsync(() => { lock (finals) return finals.Count == 1; }, "first final");
        _worker.ExitOnDecode = true;
        await Assert.ThrowsAnyAsync<Exception>(async () => { await Feed2(session); await session.FinishAsync(TimeSpan.FromSeconds(5), default); });
        await reader;
        Assert.Single(finals);
        Assert.Equal(RecoveryCodes.HaasWorkerExit, e.LastFailureCode);
    }

    private static async Task Feed2(IContinuousSession s)
    {
        var pcm = Signal.Concat(Signal.Tone(1), Signal.Silence(1));
        var offset = (long)(16_000 * 2);
        for (var i = 0; i < pcm.Length; i += 5120) await s.SendAsync(offset + i, pcm.AsMemory(i, Math.Min(5120, pcm.Length - i)), default);
    }

    [Fact]
    public async Task Abort_with_no_decode_in_flight_keeps_the_worker_and_discards_results()
    {
        var e = Engine();
        var session = await e.BeginAsync(0, default);
        var finals = Collect(session);
        await Feed(session, Signal.Tone(1));
        await session.AbortAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(await finals);
        Assert.Equal(1, _worker.LaunchCount);
        var next = await e.BeginAsync(0, default); // モデルを再利用して次の録音
        await next.AbortAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, _worker.LaunchCount);
        Assert.Equal(0, e.Failures);
    }

    [Fact]
    public async Task Abort_during_a_stuck_decode_collects_the_child_and_prepares_a_new_one()
    {
        _worker.HangOnDecode = true;
        var e = Engine(decodeTimeout: _ => TimeSpan.FromSeconds(30));
        var session = await e.BeginAsync(0, default);
        await Feed(session, Signal.Concat(Signal.Tone(1), Signal.Silence(1)));
        await Wait.UntilAsync(() => _worker.Seen.Contains("Decode"), "decode started");
        var first = _worker.Process!;
        await session.AbortAsync(TimeSpan.FromMilliseconds(200));
        Assert.True(first.Killed);
        _worker.HangOnDecode = false;
        await Wait.UntilAsync(() => _worker.LaunchCount == 2, "restart");
        await e.EnsureReadyAsync(default);
    }

    [Fact]
    public async Task The_retained_audio_limit_applies_back_pressure_and_a_stalled_queue_becomes_queue_full()
    {
        _worker.HangOnDecode = true;
        // 保持上限 3 秒・待ち 300 ms: 子が応答しない間に 1 区間（約 2 秒）がデコード待ちになり、次の区間が入る余地を待ち続けて期限に達する。
        var e = Engine(decodeTimeout: _ => TimeSpan.FromSeconds(30), queueLimit: TimeSpan.FromMilliseconds(300), maxRetained: 3 * 16_000);
        var session = await e.BeginAsync(0, default);
        var pcm = Signal.Concat(Signal.Tone(1.5), Signal.Silence(1), Signal.Tone(2), Signal.Silence(1));
        await Assert.ThrowsAsync<RecognitionFaultException>(() => Feed(session, pcm));
        Assert.Equal(RecoveryCodes.HaasQueueFull, e.LastFailureCode);
    }

    [Fact]
    public async Task Back_pressure_alone_does_not_fail_when_the_worker_keeps_up()
    {
        _worker.DecodeDelayMs = 20;
        var e = Engine(maxRetained: 3 * 16_000); // 区間 1 つ（約 2.4 秒）が処理待ちの間は、次の発話の受け入れが待たされる
        var session = await e.BeginAsync(0, default);
        var finals = Collect(session);
        var parts = new List<float[]>();
        for (var i = 0; i < 6; i++) { parts.Add(Signal.Tone(1.5)); parts.Add(Signal.Silence(1)); }
        await Feed(session, Signal.Concat(parts.ToArray()));
        await session.FinishAsync(TimeSpan.FromSeconds(10), default);
        Assert.Equal(6, (await finals).Count);
        Assert.Null(e.LastFailureCode);
    }

    // ── 解放 ──

    [Fact]
    public async Task Release_when_idle_recovers_the_worker_and_a_later_request_prepares_again()
    {
        var e = Engine();
        await e.EnsureReadyAsync(default);
        e.ReleaseWhenIdle();
        Assert.False(e.IsLoaded);
        Assert.Equal(ContinuousState.Preparing, e.Status.State);
        await e.EnsureReadyAsync(default);
        Assert.Equal(2, _worker.LaunchCount);
    }

    [Fact]
    public async Task Release_during_a_recording_waits_until_it_is_collected()
    {
        var e = Engine();
        var session = await e.BeginAsync(0, default);
        var finals = Collect(session);
        e.ReleaseWhenIdle();
        Assert.True(e.IsLoaded); // 録音中は保持
        await Feed(session, Signal.Concat(Signal.Tone(1), Signal.Silence(1)));
        await session.FinishAsync(TimeSpan.FromSeconds(5), default);
        await finals;
        await Wait.UntilAsync(() => !e.IsLoaded, "released after the recording");
    }

    [Fact]
    public async Task Dispose_collects_the_worker_and_marks_the_engine_unusable()
    {
        var e = Engine();
        await e.EnsureReadyAsync(default);
        e.Dispose();
        Assert.Equal(ContinuousState.Unusable, e.Status.State);
        Assert.True(_worker.Process!.HasExited);
    }
}
