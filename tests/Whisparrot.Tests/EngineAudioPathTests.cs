using System.Globalization;
using System.Text;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Audio;

namespace Whisparrot.Tests;

/// <summary>
/// エンジンモード固有の取り込み経路（StreamingResampler → FrameBuffer → SegmentSplitter）が音声を壊さないことの確認と、
/// 実音声での切り分けハーネス。ハーネスは環境変数 <c>WHISPARROT_HARNESS_WAV</c>（16 kHz mono の WAV）を指定したときだけ動き、
/// <c>WHISPARROT_HARNESS_OUT</c> のディレクトリへ各段の出力 WAV と測定表を書く。
/// </summary>
public sealed class EngineAudioPathTests
{
    private const int Rate = PcmAudio.SampleRate;

    public readonly record struct Level(double Rms, double Peak, double ZeroFraction)
    {
        public static Level Of(ReadOnlySpan<float> s)
        {
            if (s.IsEmpty) return new Level(0, 0, 1);
            double acc = 0, peak = 0;
            var zeros = 0;
            foreach (var v in s)
            {
                acc += (double)v * v;
                peak = Math.Max(peak, Math.Abs(v));
                if (v == 0) zeros++;
            }
            return new Level(Math.Sqrt(acc / s.Length), peak, (double)zeros / s.Length);
        }
    }

    /// <summary>デバイスのレートでの連続入力を、WASAPI の通知のように小さな塊で経路へ流し、区間まで取り出す。</summary>
    internal static (float[] Resampled, List<AudioSegment> Segments, long Dropped) RunPath(float[] source, int sourceRate, int chunk, int segmentSeconds)
    {
        var resampler = new StreamingResampler(sourceRate);
        var frames = new FrameBuffer(2 * Rate);
        var splitter = SegmentSplitter.ForSeconds(segmentSeconds);
        var resampled = new List<float>();
        var segments = new List<AudioSegment>();
        var reader = frames.Reader;
        void Drain()
        {
            while (reader.TryRead(out var f))
            {
                resampled.AddRange(f.Samples);
                segments.AddRange(splitter.Push(f.StartSample, f.Samples));
            }
        }
        for (var pos = 0; pos < source.Length; pos += chunk)
        {
            var n = Math.Min(chunk, source.Length - pos);
            frames.Offer(resampler.Process(source.AsSpan(pos, n)));
            Drain(); // 実運用では読み手が別スレッドで常に追いつく
        }
        frames.Complete();
        Drain();
        if (splitter.Flush() is { } tail) segments.Add(tail);
        return (resampled.ToArray(), segments, frames.Dropped);
    }

    private static float[] Upsample(float[] mono16k, int rate)
    {
        var provider = new WdlResamplingSampleProvider(new Samples(mono16k, Rate), rate);
        var all = new List<float>();
        var buf = new float[8192];
        int n;
        while ((n = provider.Read(buf, 0, buf.Length)) > 0) all.AddRange(buf.AsSpan(0, n).ToArray());
        return all.ToArray();
    }

    private sealed class Samples(float[] data, int rate) : ISampleProvider
    {
        private int _pos;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _pos);
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
    }

    private static float[] Tone(int rate, double seconds, double amplitude, double hz = 220)
    {
        var s = new float[(int)(rate * seconds)];
        for (var i = 0; i < s.Length; i++) s[i] = (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / rate));
        return s;
    }

    [Theory]
    [InlineData(16000, 160)]
    [InlineData(44100, 441)]
    [InlineData(48000, 480)]
    [InlineData(48000, 1000)]
    public void Path_keeps_level_length_and_continuity(int rate, int chunk)
    {
        var src = Tone(rate, 30, 0.2);
        var (resampled, segments, dropped) = RunPath(src, rate, chunk, 12);

        Assert.Equal(0, dropped);
        var expected = 30 * Rate;
        Assert.InRange(resampled.Length, expected - 600, expected + 600); // 末尾は変換器の遅れ（フィルター長）の分だけ短くなる
        var src0 = Level.Of(src);
        var out0 = Level.Of(resampled.AsSpan(Rate / 2)); // 立ち上がりの群遅延を除く
        Assert.InRange(out0.Rms / src0.Rms, 0.98, 1.02);
        Assert.InRange(out0.Peak / src0.Peak, 0.98, 1.03);
        Assert.True(out0.ZeroFraction < 0.01);

        Assert.Equal([12 * Rate, 12 * Rate], segments.Take(2).Select(s => s.Pcm.Samples.Length));
        Assert.Equal(resampled.Length, segments.Sum(s => s.Pcm.Samples.Length)); // 区間は入力をそのまま分けただけ
        Assert.Equal(resampled, segments.SelectMany(s => s.Pcm.Samples).ToArray());
        foreach (var seg in segments.Take(2))
        {
            var l = Level.Of(seg.Pcm.Samples);
            Assert.InRange(l.Rms / src0.Rms, 0.97, 1.03);
        }
    }

    [Fact]
    public void Streaming_conversion_matches_the_batch_conversion()
    {
        var src = Tone(48000, 10, 0.3, 440);
        var (resampled, _, _) = RunPath(src, 48000, 480, 12);
        var batch = AudioFileDecoder.Resample(src, 48000);

        var n = Math.Min(resampled.Length, batch.Length);
        Assert.InRange(Math.Abs(resampled.Length - batch.Length), 0, 64);
        double maxDiff = 0;
        for (var i = 0; i < n; i++) maxDiff = Math.Max(maxDiff, Math.Abs(resampled[i] - batch[i]));
        Assert.True(maxDiff < 0.01, $"max diff {maxDiff}");
    }

    // ── 実音声のハーネス（環境変数を指定したときだけ） ──

    private static float[] ReadWav16kMono(string path)
    {
        using var r = new WaveFileReader(path);
        Assert.Equal(Rate, r.WaveFormat.SampleRate);
        var p = r.ToSampleProvider();
        var all = new List<float>();
        var buf = new float[Rate];
        int n;
        while ((n = p.Read(buf, 0, buf.Length)) > 0) all.AddRange(buf.AsSpan(0, n).ToArray());
        return all.ToArray();
    }

    private static void WriteWav(string path, float[] s)
    {
        using var w = new WaveFileWriter(path, new WaveFormat(Rate, 16, 1));
        w.WriteSamples(s, 0, s.Length);
    }

    [Fact]
    public void Harness_real_audio_through_the_engine_path()
    {
        var wav = Environment.GetEnvironmentVariable("WHISPARROT_HARNESS_WAV");
        var outDir = Environment.GetEnvironmentVariable("WHISPARROT_HARNESS_OUT");
        if (string.IsNullOrEmpty(wav) || string.IsNullOrEmpty(outDir)) return; // 通常の実行では何もしない
        Directory.CreateDirectory(outDir);
        var input = ReadWav16kMono(wav);
        var table = new StringBuilder();
        string Row(string stage, ReadOnlySpan<float> s, string note = "")
        {
            var l = Level.Of(s);
            return string.Create(CultureInfo.InvariantCulture, $"| {stage} | {s.Length} | {s.Length / (double)Rate:0.00} | {l.Rms:0.00000} | {l.Peak:0.0000} | {l.ZeroFraction:0.0000} | {note} |\n");
        }
        table.Append("| 段 | サンプル数 | 秒(16k換算) | RMS | ピーク | ゼロ率 | 備考 |\n|---|---|---|---|---|---|---|\n");
        table.Append(Row("入力(16kHz wav)", input));
        WriteWav(Path.Combine(outDir, "input.wav"), input);

        foreach (var (rate, chunk) in new[] { (16000, 160), (44100, 441), (48000, 480) })
        {
            var device = rate == Rate ? input : Upsample(input, rate);
            if (rate != Rate) table.Append(Row($"デバイス入力 {rate}Hz", device, $"{device.Length / (double)rate:0.00} 秒"));
            var (resampled, segments, dropped) = RunPath(device, rate, chunk, 12);
            table.Append(Row($"StreamingResampler 出力 ({rate}Hz, 塊{chunk})", resampled, $"長さ差 {resampled.Length - input.Length}"));
            table.Append(Row($"FrameBuffer 通過後 ({rate}Hz)", resampled, $"欠落 {dropped}"));
            var joined = segments.SelectMany(s => s.Pcm.Samples).ToArray();
            table.Append(Row($"SegmentSplitter 連結 ({rate}Hz)", joined, $"区間数 {segments.Count}, 連結一致 {joined.AsSpan().SequenceEqual(resampled)}"));
            foreach (var seg in segments) table.Append(Row($"　区間{seg.Sequence} ({rate}Hz)", seg.Pcm.Samples, $"開始 {seg.StartSample}"));
            WriteWav(Path.Combine(outDir, $"path-{rate}.wav"), resampled);
            foreach (var seg in segments) WriteWav(Path.Combine(outDir, $"seg-{rate}-{seg.Sequence}.wav"), seg.Pcm.Samples);
        }

        // 100 ms 窓の RMS 分布（発話と無音のレベルの基準）
        var win = Rate / 10;
        var rms = new List<double>();
        for (var i = 0; i + win <= input.Length; i += win) rms.Add(Level.Of(input.AsSpan(i, win)).Rms);
        rms.Sort();
        double Pct(double p) => rms[(int)Math.Min(rms.Count - 1, p * rms.Count)];
        table.Append(string.Create(CultureInfo.InvariantCulture, $"\n100ms窓RMS: min {rms[0]:0.00000} p5 {Pct(.05):0.00000} p10 {Pct(.1):0.00000} p25 {Pct(.25):0.00000} p50 {Pct(.5):0.00000} p90 {Pct(.9):0.00000} max {rms[^1]:0.00000}\n"));
        File.WriteAllText(Path.Combine(outDir, "stages.md"), table.ToString());
    }
}
