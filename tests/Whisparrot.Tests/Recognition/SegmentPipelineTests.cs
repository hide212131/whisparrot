using System.Collections.Concurrent;
using System.IO.Pipes;
using Whisparrot.Core;
using Whisparrot.Core.Settings;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Tests.Recognition;

/// <summary>
/// 親（<see cref="WhisperRecognizer"/> の区間専用の動作）と子の本体（<see cref="SegmentWorkerLoop"/>）を実パイプでつなぐ。ネイティブだけを偽の認識器にして、
/// 「Ready は状態の初期化に成功してから」「子・モデル・状態は一セッションで一度」「要求と応答の対応」「復元不能は回収」を、プロトコルの両端で確かめる。
/// </summary>
[Collection("PerfTrace")] // PerfTrace.Sink は静的なので、差し替えるテスト同士は直列にする
public sealed class SegmentPipelineTests : IDisposable
{
    private readonly string _model = Path.Combine(Path.GetTempPath(), "whisparrot-model-" + Guid.NewGuid().ToString("N") + ".bin");

    public SegmentPipelineTests() => File.WriteAllBytes(_model, new byte[16]);
    public void Dispose() { try { File.Delete(_model); } catch { } }

    private sealed class Proc(CancellationTokenSource killed, Task body) : IWorkerProcess
    {
        public bool Killed { get; private set; }
        public bool HasExited => body.IsCompleted || Killed;
        public int? ExitCode => HasExited ? 0 : null;
        public void Kill() { Killed = true; killed.Cancel(); }
        public async Task WaitForExitAsync(CancellationToken ct) => await body.WaitAsync(ct).ConfigureAwait(false);
        public void Dispose() { }
    }

    private sealed class FakeProcessor : ISegmentProcessor
    {
        public int Inits, Resets, Runs;
        public Func<int, float[], SegmentRun>? OnRun { get; init; }
        public Exception? InitError { get; init; }
        public Exception? ResetError { get; init; }
        public TimeSpan InitState() { if (InitError is not null) throw InitError; Inits++; return TimeSpan.FromMilliseconds(15); }
        public TimeSpan ResetState() { Resets++; if (ResetError is not null) throw ResetError; return TimeSpan.FromMilliseconds(15); }
        public Task<SegmentRun> RunAsync(float[] samples)
        {
            Runs++;
            try { return Task.FromResult(OnRun?.Invoke(Runs, samples) ?? new SegmentRun($"文{(int)samples[0]}", TimeSpan.Zero, TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(100), 40)); }
            catch (Exception ex) { return Task.FromException<SegmentRun>(ex); }
        }
        public void Dispose() { }
    }

    private sealed class Launcher(FakeProcessor processor, int threads = 2) : IWorkerLauncher
    {
        public int Launches;
        public List<Proc> Procs { get; } = [];
        public ConcurrentQueue<int> ExitCodes { get; } = new();
        public ConcurrentQueue<WorkerStartInfo> Infos { get; } = new();

        public IWorkerProcess Launch(WorkerStartInfo info)
        {
            Interlocked.Increment(ref Launches);
            Infos.Enqueue(info);
            var cts = new CancellationTokenSource();
            var body = Task.Run(async () =>
            {
                try
                {
                    var pipe = new NamedPipeClientStream(".", info.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                    await using (pipe)
                    {
                        await pipe.ConnectAsync(5000, cts.Token);
                        await WorkerProtocol.WriteAsync(pipe, FrameType.Hello, Convert.FromHexString(info.Nonce), default);
                        using var engine = new SegmentEngine(processor);
                        ExitCodes.Enqueue(await SegmentWorkerLoop.RunAsync(pipe, engine, info.Segment!, st => new ReadyInfo(info.Backend, info.Backend, "", new() { ["state_init_ms"] = (long)st.TotalMilliseconds })).WaitAsync(cts.Token));
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            });
            var p = new Proc(cts, body);
            lock (Procs) Procs.Add(p);
            return p;
        }
    }

    private WhisperRecognizer Make(Launcher l) =>
        new(new WhisperRecognizerOptions(_model, ["cpu"], new HashSet<string> { "cpu" },
            Segment: new LocalSegmentOptions(() => "ja", 2, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5))), l);

    private WhisperRecognizer Make(Launcher l, Func<int>? interval) =>
        new(new WhisperRecognizerOptions(_model, ["cpu"], new HashSet<string> { "cpu" },
            Segment: new LocalSegmentOptions(() => "ja", 2, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), interval)), l);

    private static RecognitionRequest Req(float v, string lang = "ja") { var a = new float[16000]; Array.Fill(a, v); return new(new PcmAudio(a), lang); }

    [Fact]
    public async Task One_child_and_one_state_serve_the_whole_session_in_order_A_B_A()
    {
        var p = new FakeProcessor();
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        Assert.Equal(1, p.Inits); // Ready の前に状態の初期化が済んでいる
        Assert.Equal("文1", (await r.RecognizeAsync(Req(1), default)).Text);
        Assert.Equal("文2", (await r.RecognizeAsync(Req(2), default)).Text);
        Assert.Equal("文1", (await r.RecognizeAsync(Req(1), default)).Text);
        Assert.Equal((1, 1, 0, 3), (l.Launches, p.Inits, p.Resets, p.Runs)); // 子・状態の作成は一度、要求ごとの作り直しなし
    }

    [Fact]
    public async Task Ready_is_never_sent_when_the_state_cannot_be_initialized()
    {
        var p = new FakeProcessor { InitError = new InvalidOperationException("whisper_init_state failed") };
        var l = new Launcher(p);
        using var r = Make(l);
        await Assert.ThrowsAsync<RecognitionException>(() => r.WarmUpAsync(default));
        Assert.Equal(0, p.Runs);
        await Wait.UntilAsync(() => l.ExitCodes.Contains(3), "child exits with the state-init failure code");
    }

    [Fact]
    public async Task A_temperature_fallback_request_is_followed_by_one_reset_and_the_next_result_is_unaffected()
    {
        var p = new FakeProcessor { OnRun = (n, s) => new SegmentRun($"文{(int)s[0]}", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 900, RandomSamplingPossible: n == 2) };
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        await r.RecognizeAsync(Req(1), default);
        await r.RecognizeAsync(Req(2), default);
        await r.RecognizeAsync(Req(1), default);
        Assert.Equal((1, 1, 1), (l.Launches, p.Inits, p.Resets));
    }

    [Fact]
    public async Task A_request_with_a_different_configuration_is_refused_and_the_child_keeps_running()
    {
        var p = new FakeProcessor();
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        await Assert.ThrowsAsync<RecognitionException>(() => r.RecognizeAsync(Req(1, "en"), default)); // 親で止まる
        Assert.Equal(0, p.Runs);
        Assert.Equal("文3", (await r.RecognizeAsync(Req(3), default)).Text);
    }

    [Fact]
    public async Task A_native_error_that_can_be_recovered_fails_that_segment_only()
    {
        var p = new FakeProcessor { OnRun = (n, s) => n == 1 ? throw new InvalidOperationException("native -6") : new SegmentRun("続き", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 10) };
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        var ex = await Assert.ThrowsAsync<RecognitionException>(() => r.RecognizeAsync(Req(1), default));
        Assert.IsNotType<RecognitionFaultException>(ex);
        Assert.Equal(1, p.Resets); // 壊れた状態は再利用しない
        Assert.Equal("続き", (await r.RecognizeAsync(Req(2), default)).Text);
        Assert.Equal(1, l.Launches);
    }

    [Fact]
    public async Task An_unrecoverable_native_error_reclaims_the_child_through_the_fault_path()
    {
        var p = new FakeProcessor { OnRun = (_, _) => throw new InvalidOperationException("native"), ResetError = new InvalidOperationException("reset failed") };
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(1), default));
        Assert.True(l.Procs[0].Killed);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(1), default)); // 準備し直すまで受けない
        Assert.Equal(1, l.Launches);
    }

    [Fact]
    public async Task Reprepare_after_a_fault_starts_a_new_child_with_a_new_state()
    {
        var p = new FakeProcessor { OnRun = (_, _) => new SegmentRun("復旧", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 10) };
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        await r.ReleaseWorkerAsync(TimeSpan.FromSeconds(1));
        Assert.True(l.Procs[0].Killed);
        await r.WarmUpAsync(default);
        Assert.Equal((2, 2), (l.Launches, p.Inits));
        Assert.Equal("復旧", (await r.RecognizeAsync(Req(1), default)).Text);
    }

    [Theory]
    [InlineData(4, 320)]
    [InlineData(8, 640)]
    [InlineData(12, 960)]
    [InlineData(20, 1500)]
    public void The_audio_context_follows_the_configured_interval(int seconds, int expected)
    {
        Assert.Equal(expected, SegmentAudioContext.ForInterval(seconds));
        // 区間の実長を必ず覆い、モデル上限（30 秒相当）を超えない
        Assert.True(SegmentAudioContext.Covers(expected, seconds * 16000));
        Assert.InRange(expected, 1, SegmentAudioContext.ModelMax);
    }

    [Fact]
    public void The_audio_context_grows_with_the_interval_and_is_capped_at_the_model_maximum()
    {
        var previous = 0;
        for (var seconds = 1; seconds <= 20; seconds++)
        {
            var ctx = SegmentAudioContext.ForInterval(seconds);
            Assert.True(ctx >= previous);
            Assert.True(SegmentAudioContext.Covers(ctx, seconds * 16000));
            previous = ctx;
        }
        Assert.Equal(SegmentAudioContext.ModelMax, SegmentAudioContext.ForInterval(60));
        Assert.True(SegmentAudioContext.Covers(0, 30 * 16000)); // 0（モデル既定）は 30 秒相当
        Assert.False(SegmentAudioContext.Covers(0, 30 * 16000 + 1));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(12)]
    [InlineData(20)]
    public async Task The_segment_child_is_started_with_the_context_for_the_configured_interval(int seconds)
    {
        var l = new Launcher(new FakeProcessor());
        using var r = Make(l, () => seconds);
        await r.WarmUpAsync(default);
        Assert.Equal(SegmentAudioContext.ForInterval(seconds), Assert.Single(l.Infos).Segment!.AudioContext);
    }

    [Fact]
    public async Task Without_an_interval_the_segment_child_keeps_the_model_default_context()
    {
        var l = new Launcher(new FakeProcessor());
        using var r = Make(l);
        await r.WarmUpAsync(default);
        Assert.Equal(0, Assert.Single(l.Infos).Segment!.AudioContext);
    }

    [Fact]
    public async Task A_changed_interval_prepares_a_new_child_with_the_new_context_on_the_next_warm_up()
    {
        var seconds = 12;
        var l = new Launcher(new FakeProcessor());
        using var r = Make(l, () => seconds);
        await r.WarmUpAsync(default);
        await r.WarmUpAsync(default);
        Assert.Equal(1, l.Launches); // 同じ区間長なら子を作り直さない
        seconds = 8;
        await r.WarmUpAsync(default);
        Assert.Equal([SegmentAudioContext.ForInterval(12), SegmentAudioContext.ForInterval(8)], l.Infos.Select(i => i.Segment!.AudioContext));
    }

    [Fact]
    public async Task The_applied_context_and_the_inference_time_are_left_in_the_perf_trace()
    {
        var events = new ConcurrentQueue<PerfEvent>();
        var previous = PerfTrace.Sink;
        PerfTrace.Sink = events.Enqueue;
        try
        {
            var l = new Launcher(new FakeProcessor());
            using var r = Make(l, () => 12);
            await r.WarmUpAsync(default);
            await r.RecognizeAsync(Req(1), default);
        }
        finally { PerfTrace.Sink = previous; }
        var send = Assert.Single(events, e => e.Name == "request.send");
        var recv = Assert.Single(events, e => e.Name == "response.recv");
        Assert.Equal(960, send.Fields["audio_ctx"]);
        Assert.Equal(960, recv.Fields["c_audio_ctx"]);
        Assert.Equal(100, recv.Fields["c_full_ms"]); // 推論時間（偽の認識器の値）
    }

    [Fact]
    public async Task The_batch_path_never_receives_an_audio_context()
    {
        // 常駐の一括認識・ファイル入力（Segment なし）の子は、区間専用の構成（音声コンテキストを含む）を持たない。
        var l = new Launcher(new FakeProcessor());
        using var r = new WhisperRecognizer(new WhisperRecognizerOptions(_model, ["cpu"], new HashSet<string> { "cpu" }), l);
        try { await r.WarmUpAsync(default); } catch (RecognitionException) { } // 偽の子は区間のプロトコルを話すので準備は成功しなくてよい
        Assert.All(l.Infos, i => Assert.Null(i.Segment));
        Assert.NotEmpty(l.Infos);
    }

    [Fact]
    public async Task Audio_longer_than_the_shortened_context_is_rejected_instead_of_silently_truncated()
    {
        var p = new FakeProcessor();
        var l = new Launcher(p);
        using var r = Make(l, () => 4); // コンテキスト 320 ステップ = 6.4 秒
        await r.WarmUpAsync(default);
        Assert.Equal("文1", (await r.RecognizeAsync(Req(1), default)).Text);
        var tooLong = new float[7 * 16000];
        await Assert.ThrowsAsync<RecognitionException>(() => r.RecognizeAsync(new RecognitionRequest(new PcmAudio(tooLong), "ja"), default));
        Assert.Equal(1, p.Runs); // 推論に渡していない
        Assert.Equal("文2", (await r.RecognizeAsync(Req(2), default)).Text); // 子は続けて使える
        Assert.Equal(1, l.Launches);
    }

    [Fact]
    public void The_worker_arguments_carry_the_audio_context_and_reject_out_of_range_values()
    {
        string[] Args(params string[] extra) => ["--pipe", "p", "--nonce", "n", "--model", "m", "--mode", "segment", "--language", "ja", "--threads", "2", .. extra];
        Assert.Equal(768, WorkerArgs.Parse(Args("--audio-ctx", "768")).Segment!.AudioContext);
        Assert.Equal(0, WorkerArgs.Parse(Args()).Segment!.AudioContext);
        Assert.Throws<ArgumentException>(() => WorkerArgs.Parse(Args("--audio-ctx", "1501")));
        Assert.Throws<ArgumentException>(() => WorkerArgs.Parse(Args("--audio-ctx", "-1")));
        Assert.Throws<ArgumentException>(() => WorkerArgs.Parse(Args("--audio-ctx", "x")));
    }

    [Fact]
    public void The_local_interval_setting_resolves_to_the_value_that_drives_the_context()
    {
        Assert.Equal(12, StreamingSettings.Default.EffectiveLocalIntervalSeconds);
        Assert.Equal(960, SegmentAudioContext.ForInterval(StreamingSettings.Default.EffectiveLocalIntervalSeconds));
        Assert.Equal(4, (StreamingSettings.Default with { LocalIntervalSeconds = 1 }).EffectiveLocalIntervalSeconds);
        Assert.Equal(20, (StreamingSettings.Default with { LocalIntervalSeconds = 99 }).EffectiveLocalIntervalSeconds);
    }
}
