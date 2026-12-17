using Whisparrot.Infrastructure.Haas;

namespace Whisparrot.Tests.Haas;

/// <summary>設計 §4 の親側の区間分割（30 ms フレームの標準偏差 0.012・累計 120 ms・開始前 210 ms・600 ms 無音で閉じる・30 秒上限の分割）。</summary>
public sealed class HaasSegmenterTests
{
    private const int Frame = HaasSegmenter.FrameSamples; // 480

    private static List<HaasSegment> Run(float[] pcm, int chunk = 5120, bool finish = true)
    {
        var s = new HaasSegmenter();
        var all = new List<HaasSegment>();
        for (var i = 0; i < pcm.Length; i += chunk) all.AddRange(s.Push(pcm.AsSpan(i, Math.Min(chunk, pcm.Length - i))));
        if (finish) all.AddRange(s.Finish());
        return all;
    }

    [Fact]
    public void Silence_only_yields_no_segments_and_retains_little()
    {
        var s = new HaasSegmenter();
        var silence = Signal.Silence(120);
        var got = new List<HaasSegment>();
        for (var i = 0; i < silence.Length; i += 5120) got.AddRange(s.Push(silence.AsSpan(i, Math.Min(5120, silence.Length - i))));
        got.AddRange(s.Finish());
        Assert.Empty(got);
        Assert.True(s.RetainedSamples < 3 * HaasSegmenter.SampleRate); // 冒頭・区間間の無音は溜めない
    }

    [Fact]
    public void Low_noise_below_the_threshold_is_silence()
    {
        // 振幅 0.003 の一様雑音は標準偏差 約 0.0017（閾値 0.012 の 1/7）。
        Assert.Empty(Run(Signal.Noise(30, 0.003)));
        // 振幅 0.0056（約 -45 dBFS）でも標準偏差は 約 0.0032。
        Assert.Empty(Run(Signal.Noise(30, 0.0056)));
    }

    [Fact]
    public void An_utterance_gets_a_210_ms_lead_and_closes_after_600_ms_of_silence()
    {
        // 無音 16 フレーム（7,680）→ 発話 48 フレーム（23,040）→ 無音。
        var pcm = Signal.Concat(new float[16 * Frame], Signal.Tone(23_040.0 / 16_000), Signal.Silence(2));
        var segs = Run(pcm);
        var seg = Assert.Single(segs);
        Assert.Equal(7_680 - 3_360, seg.StartSample);                     // 先頭の音声フレームの 210 ms 前
        Assert.Equal(7_680 + 23_040 + 20 * Frame, seg.EndSample);         // 600 ms 無音（20 フレーム）の終わり
        Assert.False(seg.Forced);
        Assert.Equal(seg.EndSample - seg.StartSample, seg.Samples.Length);
    }

    [Fact]
    public void The_lead_is_clamped_at_the_start_of_the_recording()
    {
        var segs = Run(Signal.Concat(Signal.Tone(1.44), Signal.Silence(2)));
        Assert.Equal(0, Assert.Single(segs).StartSample);
    }

    [Fact]
    public void A_gap_shorter_than_600_ms_does_not_split_but_a_longer_one_does()
    {
        var shortGap = Signal.Concat(Signal.Tone(1), Signal.Silence(0.5), Signal.Tone(1), Signal.Silence(2));
        Assert.Single(Run(shortGap));
        var longGap = Signal.Concat(Signal.Tone(1), Signal.Silence(1.0), Signal.Tone(1), Signal.Silence(2));
        var segs = Run(longGap);
        Assert.Equal(2, segs.Count);
        Assert.True(segs[1].StartSample >= segs[0].EndSample, "区間は重ならない（同じサンプルを二重に出さない）");
    }

    [Fact]
    public void The_next_utterance_lead_never_reaches_back_into_the_previous_segment()
    {
        // 前の区間が閉じた直後に次の発話が始まる。開始前 210 ms は前の区間の終端までに制限される。
        var pcm = Signal.Concat(Signal.Tone(1.44), new float[20 * Frame], Signal.Tone(1.44), Signal.Silence(2));
        var segs = Run(pcm);
        Assert.Equal(2, segs.Count);
        Assert.Equal(segs[0].EndSample, segs[1].StartSample);
    }

    [Theory]
    [InlineData(3, false)]  // 90 ms: 120 ms に満たない
    [InlineData(4, true)]   // ちょうど 120 ms
    public void An_utterance_needs_120_ms_of_voiced_frames(int voicedFrames, bool adopted)
    {
        var burst = Signal.Tone(voicedFrames * Frame / 16_000.0);
        var segs = Run(Signal.Concat(new float[10 * Frame], burst, Signal.Silence(2)));
        Assert.Equal(adopted ? 1 : 0, segs.Count);
    }

    [Fact]
    public void Voiced_time_accumulates_across_short_pauses()
    {
        // 2 フレーム + 300 ms の無音 + 2 フレーム = 累計 4 フレーム（120 ms）で採用。
        var pcm = Signal.Concat(new float[10 * Frame], Signal.Tone(2 * Frame / 16_000.0), Signal.Silence(0.3), Signal.Tone(2 * Frame / 16_000.0), Signal.Silence(2));
        Assert.Single(Run(pcm));
    }

    [Fact]
    public void A_pause_of_600_ms_resets_an_unadopted_candidate()
    {
        var pcm = Signal.Concat(Signal.Tone(2 * Frame / 16_000.0), Signal.Silence(0.7), Signal.Tone(2 * Frame / 16_000.0), Signal.Silence(2));
        Assert.Empty(Run(pcm));
    }

    [Fact]
    public void Finish_closes_the_open_segment_once_including_the_partial_frame()
    {
        var s = new HaasSegmenter();
        var pcm = Signal.Tone(1.0); // 16,000 サンプル = 33.3 フレーム。無音で閉じる前に停止する。
        Assert.Empty(s.Push(pcm));
        var tail = s.Finish();
        var seg = Assert.Single(tail);
        Assert.Equal(0, seg.StartSample);
        Assert.Equal(16_000, seg.EndSample); // 端数のサンプルまで含む
        Assert.Empty(s.Finish());            // 二度閉じない
        Assert.Throws<InvalidOperationException>(() => s.Push(new float[10]));
    }

    [Fact]
    public void Finish_without_an_adopted_utterance_yields_nothing()
    {
        var s = new HaasSegmenter();
        s.Push(Signal.Concat(new float[5 * Frame], Signal.Tone(2 * Frame / 16_000.0)));
        Assert.Empty(s.Finish());
    }

    [Fact]
    public void The_result_does_not_depend_on_how_the_audio_is_chunked()
    {
        var pcm = Signal.Concat(Signal.Silence(0.7), Signal.Tone(2.1), Signal.Silence(1.1), Signal.Tone(0.9), Signal.Noise(1.0, 0.003), Signal.Tone(1.3), Signal.Silence(0.3));
        var whole = Run(pcm, chunk: pcm.Length);
        foreach (var chunk in new[] { 5120, 777, 480, 1, 33_333 })
        {
            var other = Run(pcm, chunk);
            Assert.Equal(whole.Count, other.Count);
            for (var i = 0; i < whole.Count; i++)
            {
                Assert.Equal(whole[i].StartSample, other[i].StartSample);
                Assert.Equal(whole[i].EndSample, other[i].EndSample);
                Assert.True(whole[i].Samples.AsSpan().SequenceEqual(other[i].Samples));
            }
        }
    }

    [Fact]
    public void Segments_carry_exactly_the_input_samples_without_overlap()
    {
        var pcm = Signal.Concat(Signal.Silence(0.5), Signal.Tone(1.5), Signal.Silence(1), Signal.Tone(2.5, 0.1), Signal.Silence(0.8), Signal.Tone(0.7, 0.3), Signal.Silence(1));
        var segs = Run(pcm);
        Assert.Equal(3, segs.Count);
        long prevEnd = 0;
        foreach (var s in segs)
        {
            Assert.True(s.StartSample >= prevEnd);
            Assert.True(s.Samples.AsSpan().SequenceEqual(pcm.AsSpan((int)s.StartSample, s.Samples.Length)));
            prevEnd = s.EndSample;
        }
    }

    [Fact]
    public void A_30_second_run_is_cut_at_the_quietest_window_between_22_and_29_seconds_and_carries_over()
    {
        // 40 秒の連続発話。25.0 秒に 40 ms（640 サンプル）だけの無音の谷を作る。谷を含むどのフレームも一部に発話が残るので無音扱いにならない。
        var pcm = Signal.Tone(40);
        Array.Clear(pcm, 400_000, 640);
        var segs = Run(pcm);
        Assert.True(segs.Count >= 2);
        var first = segs[0];
        Assert.True(first.Forced);
        Assert.Equal(0, first.StartSample);
        Assert.Equal(400_000 + 320, first.EndSample);                     // 谷（40 ms 窓）の中心
        Assert.All(segs, s => Assert.True(s.Samples.Length <= HaasSegmenter.MaxSegmentSamples));
        Assert.Equal(first.EndSample, segs[1].StartSample);               // 繰り越し。重複も欠落もない
        Assert.Equal(pcm.Length, segs[^1].EndSample);                     // 末尾まで
        for (var i = 1; i < segs.Count; i++) Assert.Equal(segs[i - 1].EndSample, segs[i].StartSample);
    }

    [Fact]
    public void A_continuous_utterance_is_never_longer_than_30_seconds_even_without_a_quiet_window()
    {
        var segs = Run(Signal.Tone(95));
        Assert.All(segs.Take(segs.Count - 1), s => Assert.True(s.Forced));
        Assert.All(segs, s => Assert.InRange(s.Samples.Length, 1, HaasSegmenter.MaxSegmentSamples));
        for (var i = 1; i < segs.Count; i++) Assert.Equal(segs[i - 1].EndSample, segs[i].StartSample);
        Assert.Equal(95 * 16_000, segs[^1].EndSample);
    }

    [Fact]
    public void Non_finite_samples_are_replaced_so_the_worker_never_sees_them()
    {
        var pcm = Signal.Tone(1.0);
        pcm[100] = float.NaN; pcm[200] = float.PositiveInfinity;
        var segs = Run(Signal.Concat(pcm, Signal.Silence(1)));
        var seg = Assert.Single(segs);
        Assert.All(seg.Samples, v => Assert.True(float.IsFinite(v)));
        Assert.Equal(0f, seg.Samples[100]);
    }

    [Fact]
    public void Memory_stays_bounded_over_a_long_mixed_recording()
    {
        var s = new HaasSegmenter();
        var max = 0;
        for (var round = 0; round < 20; round++)
        {
            foreach (var part in new[] { Signal.Tone(2.0), Signal.Silence(3.0), Signal.Noise(2.0, 0.003) })
            {
                for (var i = 0; i < part.Length; i += 5120) { s.Push(part.AsSpan(i, Math.Min(5120, part.Length - i))); max = Math.Max(max, s.RetainedSamples); }
            }
        }
        Assert.True(max < 5 * HaasSegmenter.SampleRate, $"保持が増えています: {max}");
    }

    [Fact]
    public void Position_counts_every_sample_received()
    {
        var s = new HaasSegmenter();
        s.Push(new float[1234]);
        s.Push(new float[4321]);
        Assert.Equal(5555, s.Position);
    }
}
