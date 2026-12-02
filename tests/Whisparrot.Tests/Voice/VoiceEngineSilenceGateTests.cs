using System.Collections.Concurrent;
using Whisparrot.Core;
using Whisparrot.Core.Settings;

namespace Whisparrot.Tests.Voice;

/// <summary>
/// エンジンモードの区間入口の音量判定。RMS とピークがともに閾値未満の区間は Whisper（認識子）を呼ばず、segment.raw を silent で返す。
/// どちらかが閾値以上なら認識する。計測の記録には区間ごとの RMS とピークだけが載り、本文は載らない。
/// </summary>
[Collection("PerfTrace")] // PerfTrace.Sink は静的なので、差し替えるテスト同士は直列にする
public sealed class VoiceEngineSilenceGateTests
{
    private static StreamingLimits Fast() => new() { Tick = TimeSpan.FromMilliseconds(10) };

    private static (EngineRig Rig, ConcurrentQueue<string> Calls) Rig()
    {
        var calls = new ConcurrentQueue<string>();
        var rig = new EngineRig(recognize: (r, _) =>
        {
            calls.Enqueue("call");
            return Task.FromResult(new RecognitionResult($"文{(int)r.Pcm.Samples.Max()}", "cloud"));
        }, limits: Fast());
        return (rig, calls);
    }

    private static Task UntilRaw(VoiceTestHost h, string id, int seq, string status) =>
        h.UntilAsync(ev => ev.Any(e => (string?)e["sessionId"] == id && (string?)e["type"] == "segment.raw" && (int)e["seq"]! == seq && (string)e["status"]! == status), $"raw {seq} {status}");

    [Theory]
    [InlineData(0f)]
    [InlineData(0.0002f)]
    [InlineData(-0.0004f)]
    public async Task A_segment_below_both_thresholds_is_silent_and_never_reaches_the_recognizer(float level)
    {
        var (rig, calls) = Rig();
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(level);
        await UntilRaw(h, id, 1, "silent");
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Empty(calls);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
        Assert.Equal("completed", (string?)h.ForSession(id)[^1]["status"]);
    }

    [Fact]
    public async Task Order_is_kept_when_a_silent_segment_sits_between_audible_ones()
    {
        var (rig, calls) = Rig();
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        rig.Segment(0);
        rig.Segment(3);
        await UntilRaw(h, id, 3, "ok");
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        var raws = h.ForSession(id).Where(e => (string)e["type"]! == "segment.raw").Select(e => ((int)e["seq"]!, (string)e["status"]!)).ToArray();
        Assert.Equal([(1, "ok"), (2, "silent"), (3, "ok")], raws);
        Assert.Equal(2, calls.Count);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
    }

    [Fact]
    public async Task A_segment_with_a_loud_transient_is_recognized_even_when_its_rms_is_tiny()
    {
        var (rig, calls) = Rig();
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Recorder.Push(0.0001f, 4 * PcmAudio.SampleRate - 1);
        rig.Recorder.Push(0.02f, 1); // RMS は閾値未満だがピークは閾値以上
        await UntilRaw(h, id, 1, "ok");
        Assert.Single(calls);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
    }

    [Fact]
    public async Task A_steady_quiet_segment_above_the_rms_threshold_is_recognized()
    {
        var (rig, calls) = Rig();
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(0.0008f); // RMS は閾値以上、ピークは未満
        await UntilRaw(h, id, 1, "ok");
        Assert.Single(calls);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
    }

    [Fact]
    public async Task Perf_trace_carries_the_level_of_each_segment_and_no_text()
    {
        var events = new ConcurrentQueue<PerfEvent>();
        var (rig, _) = Rig();
        var previous = PerfTrace.Sink;
        PerfTrace.Sink = e => { previous?.Invoke(e); events.Enqueue(e); };
        try
        {
            await using var h = await VoiceTestHost.StartAsync(rig);
            var id = await h.BeginAsync();
            rig.Segment(0.0003f);
            rig.Segment(0.375f);
            await UntilRaw(h, id, 2, "ok");
            await h.StopAsync(id);
            await h.UntilEndAsync(id);
        }
        finally { PerfTrace.Sink = previous; }
        // PerfTrace.Sink は静的で、並行する他のテストの記録も混ざる。このテストだけの値（300 ppm と 375000 ppm）で探す。
        var cuts = events.Where(e => e.Name == "segment.cut").ToArray();
        Assert.Contains(cuts, e => e.Fields["rms_ppm"] == 300 && e.Fields["peak_ppm"] == 300 && e.Fields["silent"] == 1);
        var loud = Assert.Single(cuts, e => e.Fields["rms_ppm"] == 375000);
        Assert.Equal((375000L, 0L), (loud.Fields["peak_ppm"], loud.Fields["silent"]));
    }

    [Fact]
    public void Level_measures_rms_and_peak_and_applies_both_thresholds()
    {
        var level = SegmentLevel.Measure([0.5f, -0.5f, 0.5f, -0.5f]);
        Assert.Equal(0.5, level.Rms, 6);
        Assert.Equal(0.5, level.Peak, 6);
        Assert.Equal(default, SegmentLevel.Measure([]));
        Assert.True(SegmentLevel.Measure([0f, 0f]).IsSilent(0.0005, 0.005));
        Assert.True(new SegmentLevel(0.0004, 0.004).IsSilent(0.0005, 0.005));
        Assert.False(new SegmentLevel(0.0006, 0.004).IsSilent(0.0005, 0.005)); // RMS だけ超えても認識する
        Assert.False(new SegmentLevel(0.0004, 0.006).IsSilent(0.0005, 0.005)); // ピークだけ超えても認識する
        Assert.False(new SegmentLevel(0.0005, 0.005).IsSilent(0.0005, 0.005)); // 閾値ちょうどは認識する
    }
}
