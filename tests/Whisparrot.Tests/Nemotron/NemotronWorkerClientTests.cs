using Whisparrot.Infrastructure.Nemotron;

namespace Whisparrot.Tests.Nemotron;

public sealed class NemotronWorkerClientTests
{
    private static readonly NemotronInit Init = new("C:\\models\\m.gguf");
    private static float[] Pcm(int n) => new float[n];

    private static Task<NemotronWorkerClient> Start(FakeNemotronWorker fake, uint gen = 1) =>
        NemotronWorkerClient.StartAsync(fake, "C:\\w\\nemo-speech-worker.exe", Init, gen, TimeSpan.FromSeconds(5), default);

    private static async Task<List<NemotronEvent>> Drain(NemotronRecording rec)
    {
        var l = new List<NemotronEvent>();
        await foreach (var e in rec.Events.ReadAllAsync()) l.Add(e);
        return l;
    }

    private static async Task Stream(NemotronRecording rec, int frames, int tail = 0)
    {
        long pos = 0;
        for (var i = 0; i < frames; i++) { await rec.SendAsync(pos, Pcm(5120), default); pos += 5120; }
        if (tail > 0) await rec.SendAsync(pos, Pcm(tail), default);
    }

    [Fact]
    public async Task Handshake_returns_ready_timings_and_worker_sees_hello_init_in_order()
    {
        var fake = new FakeNemotronWorker();
        await using var client = await Start(fake, 3);
        Assert.Equal(1000, client.Ready.WarmupMs);
        Assert.Equal(3u, client.Generation);
        Assert.Equal(["Hello", "Init"], fake.Seen.Take(2));
    }

    [Fact]
    public async Task Recording_streams_partials_finals_and_flushes_the_short_tail()
    {
        var fake = new FakeNemotronWorker { FinalEveryFrames = 2 };
        await using var client = await Start(fake);
        var rec = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        Assert.Equal(1234, rec.Begun!.CreateUs);
        var events = Drain(rec);
        await Stream(rec, 3, tail: 1000); // 端数チャンク
        var ended = await rec.FinishAsync(TimeSpan.FromSeconds(5), default);
        var list = await events;
        Assert.Equal(3 * 5120 + 1000, ended.Samples);
        Assert.Equal(4, list.OfType<NemotronPartialEvent>().Count());
        var finals = list.OfType<NemotronFinalEvent>().Select(f => f.Value).ToList();
        Assert.Equal([1L, 2L], finals.Select(f => f.Utterance)); // 2 フレーム目で確定 + 端数の flush
        Assert.Equal(4, rec.Steps.Count);
        Assert.Equal(1000, rec.Steps[^1].Samples);
        Assert.Equal(5.0, rec.Steps[0].StepUs / 1000.0);
    }

    [Fact]
    public async Task Pcm_must_be_contiguous_and_within_the_frame_limit()
    {
        await using var client = await Start(new FakeNemotronWorker());
        var rec = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        await rec.SendAsync(0, Pcm(5120), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rec.SendAsync(4000, Pcm(5120), default)); // 重なり
        await Assert.ThrowsAsync<InvalidOperationException>(() => rec.SendAsync(6000, Pcm(5120), default)); // 欠落
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rec.SendAsync(5120, Pcm(5121), default));
        await rec.SendAsync(5120, Pcm(5120), default); // 失敗した試行は位置を進めない
    }

    [Fact]
    public async Task Two_consecutive_recordings_do_not_mix_state_and_late_results_are_dropped()
    {
        var fake = new FakeNemotronWorker { SendStaleAfterEnded = true, FinalEveryFrames = 100 };
        await using var client = await Start(fake);

        var r1 = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        var e1 = Drain(r1);
        await Stream(r1, 2);
        await r1.FinishAsync(TimeSpan.FromSeconds(5), default);
        var l1 = await e1;

        var r2 = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        var e2 = Drain(r2);
        await Stream(r2, 2);
        var ended2 = await r2.FinishAsync(TimeSpan.FromSeconds(5), default);
        var l2 = await e2;

        Assert.NotEqual(r1.Id, r2.Id);
        Assert.All(l1.OfType<NemotronFinalEvent>(), f => Assert.StartsWith("r1-", f.Value.Text));
        Assert.All(l2.OfType<NemotronFinalEvent>(), f => Assert.StartsWith("r2-", f.Value.Text));
        Assert.DoesNotContain(l1.Concat(l2).OfType<NemotronPartialEvent>(), p => p.Value.Text == "late");
        Assert.Equal(2 * 5120, ended2.Samples);
        Assert.True(client.StaleDropped >= 1);
        Assert.Null(client.Fault);
    }

    [Fact]
    public async Task Begin_while_previous_recording_is_active_is_refused()
    {
        await using var client = await Start(new FakeNemotronWorker());
        await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default));
    }

    [Fact]
    public async Task Wrong_ack_position_faults_the_client_and_kills_the_worker()
    {
        var fake = new FakeNemotronWorker { AckPositionOffset = 1 };
        await using var client = await Start(fake);
        var rec = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        await rec.SendAsync(0, Pcm(5120), default);
        await Assert.ThrowsAnyAsync<Exception>(() => rec.SendAsync(5120, Pcm(5120), default));
        Assert.IsType<NemotronProtocolException>(client.Fault);
        Assert.True(fake.Process!.Killed);
        await Assert.ThrowsAsync<NemotronProtocolException>(() => client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(1), default));
    }

    [Fact]
    public async Task Decoded_position_ahead_of_the_sent_audio_is_a_protocol_violation()
    {
        var fake = new FakeNemotronWorker { PartialProcessedOffset = 1 };
        await using var client = await Start(fake);
        var rec = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        await rec.SendAsync(0, Pcm(5120), default);
        await Assert.ThrowsAnyAsync<Exception>(() => rec.SendAsync(5120, Pcm(5120), default));
        Assert.True(fake.Process!.Killed);
    }

    [Fact]
    public async Task Wrong_generation_from_the_worker_faults()
    {
        var fake = new FakeNemotronWorker();
        await using var client = await Start(fake, 4);
        fake.GenerationOverride = 5;
        var rec = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(1), default).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : null);
        Assert.Null(rec);
        Assert.NotNull(client.Fault);
        Assert.True(fake.Process!.Killed);
    }

    [Fact]
    public async Task Unresponsive_worker_is_recovered_after_the_ack_timeout()
    {
        var fake = new FakeNemotronWorker { SkipAck = true };
        await using var client = await Start(fake);
        var rec = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        rec.AckTimeout = TimeSpan.FromMilliseconds(200);
        await rec.SendAsync(0, Pcm(5120), default);
        await Assert.ThrowsAsync<TimeoutException>(() => rec.SendAsync(5120, Pcm(5120), default));
        Assert.True(fake.Process!.Killed);
    }

    [Fact]
    public async Task Worker_exit_mid_recording_fails_the_recording_without_a_retry()
    {
        var fake = new FakeNemotronWorker { ExitOnFirstAudio = true };
        await using var client = await Start(fake);
        var rec = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        var events = Drain(rec);
        await rec.SendAsync(0, Pcm(5120), default);
        await Assert.ThrowsAsync<NemotronProtocolException>(() => events);
        Assert.NotNull(client.Fault);
    }

    [Fact]
    public async Task Invalid_frame_length_from_the_worker_faults()
    {
        var fake = new FakeNemotronWorker { OversizedFrame = true };
        await using var client = await Start(fake);
        var rec = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        var events = Drain(rec);
        await rec.SendAsync(0, Pcm(5120), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => events);
        Assert.True(fake.Process!.Killed);
    }

    [Fact]
    public async Task Fatal_worker_error_faults_the_client()
    {
        var fake = new FakeNemotronWorker { FatalOnBegin = true };
        await using var client = await Start(fake);
        await Assert.ThrowsAnyAsync<Exception>(() => client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(2), default));
        Assert.NotNull(client.Fault);
    }

    [Fact]
    public async Task Abort_that_returns_quickly_lets_the_model_be_reused()
    {
        var fake = new FakeNemotronWorker();
        await using var client = await Start(fake);
        var r1 = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        await r1.SendAsync(0, Pcm(5120), default);
        Assert.True(await r1.AbortAsync(TimeSpan.FromSeconds(2), default));
        Assert.False(fake.Process!.Killed);
        var r2 = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        await r2.SendAsync(0, Pcm(5120), default);
        Assert.Equal(5120, (await r2.FinishAsync(TimeSpan.FromSeconds(5), default)).Samples);
    }

    [Fact]
    public async Task Abort_without_a_reply_kills_the_worker()
    {
        var fake = new FakeNemotronWorker { IgnoreAbort = true };
        await using var client = await Start(fake);
        var r1 = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(5), default);
        await r1.SendAsync(0, Pcm(5120), default);
        Assert.False(await r1.AbortAsync(TimeSpan.FromMilliseconds(200), default));
        Assert.True(fake.Process!.Killed);
        Assert.NotNull(client.Fault);
    }

    [Fact]
    public async Task Startup_that_never_becomes_ready_times_out_and_kills_the_worker()
    {
        var launcher = new SilentLauncher();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            NemotronWorkerClient.StartAsync(launcher, "C:\\w\\x.exe", Init, 1, TimeSpan.FromMilliseconds(200), default));
        Assert.True(launcher.Process!.Killed);
    }

    private sealed class SilentLauncher : INemotronLauncher
    {
        public FakeNemotronWorker.FakeProcess? Process;

        public INemotronProcess Launch(string exePath)
        {
            var a = new System.IO.Pipelines.Pipe();
            var b = new System.IO.Pipelines.Pipe();
            Process = new FakeNemotronWorker.FakeProcess(a.Writer.AsStream(), b.Reader.AsStream(), a, b);
            return Process;
        }
    }

    [Fact]
    public async Task Bench_run_reports_steps_text_and_finish_latency()
    {
        var fake = new FakeNemotronWorker { FinalEveryFrames = 4 };
        await using var client = await Start(fake);
        var m = await NemotronBench.RunOnceAsync(client, Pcm(5120 * 8 + 100), new NemotronBenchOptions(), default);
        Assert.Equal(9, m.Steps);
        Assert.Equal(3, m.Finals); // 4, 8 フレーム目と端数の flush
        Assert.Equal(5.0, m.StepAvgMs, 3);
        Assert.StartsWith("r1-u1。", m.Text);
        Assert.True(m.FirstPartialAtMs >= 0);
        Assert.Empty(m.FinalLagMs); // 最速入力では遅れを出さない
    }

    [Fact]
    public async Task Bench_abort_then_full_run_reuses_the_worker()
    {
        var fake = new FakeNemotronWorker();
        await using var client = await Start(fake);
        var (reused, _) = await NemotronBench.AbortAfterAsync(client, Pcm(5120 * 4), 0.5, default);
        Assert.True(reused);
        var m = await NemotronBench.RunOnceAsync(client, Pcm(5120 * 2), new NemotronBenchOptions(), default);
        Assert.Equal(2, m.Steps);
        Assert.StartsWith("r2-", m.Text); // 取消した録音（r1）の本文が混ざらない
    }
}
