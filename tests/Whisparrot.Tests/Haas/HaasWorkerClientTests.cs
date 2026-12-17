using Whisparrot.Core;
using Whisparrot.Infrastructure.Haas;

namespace Whisparrot.Tests.Haas;

/// <summary>ワーカーのホスト（設計 §3）: 起動・hello・init・ready、区間のデコード、世代・録音 ID・サンプル数の照合、期限と回収。</summary>
public sealed class HaasWorkerClientTests
{
    private static readonly HaasRuntimeInfo Runtime = new(@"C:\fake\haas", "0123456789abcdef", true, 0, 0, 0);
    private static readonly HaasInit Init = new(@"C:\models\haas.safetensors", "fp32", 2);

    private static Task<HaasWorkerClient> Start(FakeHaasWorker fake, uint gen = 1, double timeoutSec = 5) =>
        HaasWorkerClient.StartAsync(fake, Runtime, Init, gen, TimeSpan.FromSeconds(timeoutSec), default);

    private static async Task<string> CodeOf(Func<Task> act) => (await Assert.ThrowsAsync<HaasWorkerException>(act)).Code;

    [Fact]
    public async Task Handshake_runs_hello_then_init_and_returns_the_ready_timings()
    {
        var fake = new FakeHaasWorker();
        await using var client = await Start(fake, 3);
        Assert.Equal(["Hello", "Init"], fake.Seen.Take(2));
        Assert.Equal(3u, client.Generation);
        Assert.Equal(200, client.Ready.LoadMs);
        Assert.Equal(@"C:\models\haas.safetensors", fake.LastInit!.ModelPath);
        Assert.Equal("fp32", fake.LastInit.Precision);
        Assert.Equal(2, fake.LastInit.Threads);
    }

    [Fact]
    public async Task A_segment_is_sent_as_begin_audio_frames_decode_and_the_result_comes_back()
    {
        var fake = new FakeHaasWorker();
        await using var client = await Start(fake);
        var pcm = Enumerable.Range(0, 40_000).Select(i => (float)(i % 1000) / 1000f).ToArray();
        var r = await client.DecodeAsync(5, 2, pcm, TimeSpan.FromSeconds(5), default);
        Assert.Equal("s2", r.Text);
        Assert.Equal(40_000, r.Samples);
        Assert.Equal(["Hello", "Init", "Begin", "Audio", "Audio", "Audio", "Decode"], fake.Seen);
        var d = Assert.Single(fake.Decoded);
        Assert.Equal((ushort)2, d.Segment);
        Assert.Equal(5UL, d.Recording);
        Assert.Equal(1u, d.Generation);
        Assert.True(d.Samples.AsSpan().SequenceEqual(pcm));               // 順序・欠落・重複なし
        Assert.Equal(3, d.AudioFrames);                                   // 16,000 + 16,000 + 8,000
        Assert.True(d.MaxFrameBytes <= 64 * 1024);                        // 1 フレームは 64 KiB 以下
    }

    [Fact]
    public async Task Decodes_are_serial_and_each_result_matches_its_own_segment()
    {
        var fake = new FakeHaasWorker { DecodeDelayMs = 30, TextFor = (seg, s) => $"s{seg}:{s.Length}" };
        await using var client = await Start(fake);
        var t1 = client.DecodeAsync(1, 1, new float[1000], TimeSpan.FromSeconds(5), default);
        var t2 = client.DecodeAsync(1, 2, new float[2000], TimeSpan.FromSeconds(5), default);
        var t3 = client.DecodeAsync(1, 3, new float[3000], TimeSpan.FromSeconds(5), default);
        Assert.Equal(["s1:1000", "s2:2000", "s3:3000"], (await Task.WhenAll(t1, t2, t3)).Select(r => r.Text));
        Assert.Equal([1, 2, 3], fake.Decoded.Select(d => (int)d.Segment));
    }

    [Fact]
    public async Task A_segment_longer_than_the_limit_or_empty_is_refused_before_sending()
    {
        await using var client = await Start(new FakeHaasWorker());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.DecodeAsync(1, 1, new float[HaasProtocol.MaxSegmentSamples + 1], TimeSpan.FromSeconds(1), default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.DecodeAsync(1, 1, Array.Empty<float>(), TimeSpan.FromSeconds(1), default));
    }

    [Fact]
    public async Task The_largest_segment_480000_samples_is_accepted()
    {
        var fake = new FakeHaasWorker();
        await using var client = await Start(fake);
        var r = await client.DecodeAsync(1, 1, new float[HaasProtocol.MaxSegmentSamples], TimeSpan.FromSeconds(10), default);
        Assert.Equal(HaasProtocol.MaxSegmentSamples, r.Samples);
        Assert.Equal(30, fake.Decoded[0].AudioFrames);
    }

    [Fact]
    public async Task No_response_within_the_decode_timeout_kills_the_child_with_a_timeout_code()
    {
        var fake = new FakeHaasWorker { HangOnDecode = true };
        await using var client = await Start(fake);
        Assert.Equal(RecoveryCodes.HaasDecodeTimeout, await CodeOf(() => client.DecodeAsync(1, 1, new float[100], TimeSpan.FromMilliseconds(200), default)));
        Assert.True(fake.Process!.Killed);
        Assert.Equal(RecoveryCodes.HaasDecodeTimeout, client.FaultCode);
        Assert.Equal(RecoveryCodes.HaasDecodeTimeout, await CodeOf(() => client.DecodeAsync(1, 2, new float[100], TimeSpan.FromSeconds(1), default))); // 以後は障害
    }

    [Fact]
    public async Task The_child_exiting_during_decode_is_a_worker_exit()
    {
        var fake = new FakeHaasWorker { ExitOnDecode = true };
        await using var client = await Start(fake);
        Assert.Equal(RecoveryCodes.HaasWorkerExit, await CodeOf(() => client.DecodeAsync(1, 1, new float[100], TimeSpan.FromSeconds(5), default)));
    }

    [Fact]
    public async Task A_decode_failure_reported_by_the_worker_is_mapped_without_killing_it()
    {
        var fake = new FakeHaasWorker { DecodeErrorCode = "decode_failed" };
        await using var client = await Start(fake);
        Assert.Equal(RecoveryCodes.HaasDecodeFailed, await CodeOf(() => client.DecodeAsync(1, 1, new float[100], TimeSpan.FromSeconds(5), default)));
        Assert.Null(client.Fault);
    }

    [Fact]
    public async Task A_fatal_worker_error_faults_the_client()
    {
        var fake = new FakeHaasWorker { FatalOnDecode = true };
        await using var client = await Start(fake);
        Assert.Equal(RecoveryCodes.HaasProtocolError, await CodeOf(() => client.DecodeAsync(1, 1, new float[100], TimeSpan.FromSeconds(5), default)));
        Assert.NotNull(client.Fault);
    }

    [Fact]
    public async Task A_result_with_the_wrong_generation_or_sample_count_is_a_protocol_error()
    {
        await using (var client = await Start(new FakeHaasWorker { GenerationOverride = 99 }))
            Assert.Equal(RecoveryCodes.HaasProtocolError, await CodeOf(() => client.DecodeAsync(1, 1, new float[100], TimeSpan.FromSeconds(5), default)));
        await using (var client = await Start(new FakeHaasWorker { SamplesDelta = 1 }))
            Assert.Equal(RecoveryCodes.HaasProtocolError, await CodeOf(() => client.DecodeAsync(1, 1, new float[100], TimeSpan.FromSeconds(5), default)));
    }

    [Fact]
    public async Task A_malformed_frame_is_a_protocol_error_and_the_child_is_collected()
    {
        var fake = new FakeHaasWorker { OversizedFrame = true };
        await using var client = await Start(fake);
        Assert.Equal(RecoveryCodes.HaasProtocolError, await CodeOf(() => client.DecodeAsync(1, 1, new float[100], TimeSpan.FromSeconds(5), default)));
        Assert.True(fake.Process!.Killed);
    }

    [Fact]
    public async Task A_late_result_for_another_recording_is_dropped_and_counted()
    {
        var fake = new FakeHaasWorker { SendStaleResultFirst = true };
        await using var client = await Start(fake);
        var r = await client.DecodeAsync(7, 1, new float[100], TimeSpan.FromSeconds(5), default);
        Assert.Equal("s1", r.Text);
        Assert.Equal(1, client.StaleDropped);
    }

    [Fact]
    public async Task Not_ready_within_the_startup_limit_is_haas_not_ready_and_kills_the_child()
    {
        var fake = new FakeHaasWorker { NeverReady = true };
        Assert.Equal(RecoveryCodes.HaasNotReady, await CodeOf(() => Start(fake, timeoutSec: 0.3)));
        Assert.True(fake.Process!.Killed);
    }

    [Fact]
    public async Task A_child_that_exits_before_hello_is_a_start_failure()
    {
        Assert.Equal(RecoveryCodes.HaasWorkerStartFailed, await CodeOf(() => Start(new FakeHaasWorker { ExitOnHello = true })));
    }

    [Fact]
    public async Task A_launcher_failure_is_a_start_failure()
    {
        Assert.Equal(RecoveryCodes.HaasWorkerStartFailed, await CodeOf(() => Start(new FakeHaasWorker { LaunchError = new FileNotFoundException() })));
    }

    [Fact]
    public async Task An_init_error_is_mapped_to_its_reason()
    {
        Assert.Equal(RecoveryCodes.HaasModelInvalid, await CodeOf(() => Start(new FakeHaasWorker { InitErrorCode = "model_invalid" })));
        Assert.Equal(RecoveryCodes.HaasWorkerStartFailed, await CodeOf(() => Start(new FakeHaasWorker { InitErrorCode = "init_failed" })));
        // モデルロード中のメモリ確保失敗は model_invalid（モデル破損）ではなくメモリ不足として区別する
        Assert.Equal(RecoveryCodes.HaasMemoryInsufficient, await CodeOf(() => Start(new FakeHaasWorker { InitErrorCode = "worker_out_of_memory" })));
    }

    [Fact]
    public async Task A_protocol_version_mismatch_is_rejected_at_hello()
    {
        Assert.Equal(RecoveryCodes.HaasProtocolError, await CodeOf(() => Start(new FakeHaasWorker { ProtocolVersionOverride = 2 })));
    }

    [Fact]
    public async Task Abort_with_nothing_in_flight_keeps_the_worker_for_reuse()
    {
        var fake = new FakeHaasWorker();
        await using var client = await Start(fake);
        Assert.True(await client.AbortAsync(TimeSpan.FromSeconds(2), default));
        var r = await client.DecodeAsync(2, 1, new float[100], TimeSpan.FromSeconds(5), default);
        Assert.Equal("s1", r.Text);
        Assert.Contains("Abort", fake.Seen);
    }

    [Fact]
    public async Task Abort_waits_for_an_in_flight_decode_within_the_grace_period()
    {
        var fake = new FakeHaasWorker { DecodeDelayMs = 200 };
        await using var client = await Start(fake);
        var decode = client.DecodeAsync(1, 1, new float[100], TimeSpan.FromSeconds(5), default);
        await Wait.UntilAsync(() => fake.Seen.Contains("Decode"), "decode started");
        Assert.True(await client.AbortAsync(TimeSpan.FromSeconds(2), default));
        await decode;
        Assert.False(fake.Process!.Killed);
    }

    [Fact]
    public async Task Abort_kills_the_child_when_a_decode_does_not_finish_in_the_grace_period()
    {
        var fake = new FakeHaasWorker { HangOnDecode = true };
        await using var client = await Start(fake);
        var decode = client.DecodeAsync(1, 1, new float[100], TimeSpan.FromSeconds(30), default);
        await Wait.UntilAsync(() => fake.Seen.Contains("Decode"), "decode started");
        Assert.False(await client.AbortAsync(TimeSpan.FromMilliseconds(150), default));
        Assert.True(fake.Process!.Killed);
        await Assert.ThrowsAsync<HaasWorkerException>(() => decode);
    }

    [Fact]
    public async Task Dispose_closes_stdin_so_the_worker_exits_on_eof()
    {
        var fake = new FakeHaasWorker();
        var client = await Start(fake);
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); // EOF で読み取りが終わり、待たずに回収される
        Assert.True(fake.Process!.HasExited);
    }
}
