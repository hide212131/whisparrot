using System.Diagnostics;
using System.Text;

namespace Whisparrot.Infrastructure.Nemotron;

/// <param name="Speed">0 = 最速（前の ack の直後に次を送る）、1 = 実時間（320 ms 分が溜まった時刻に送る）。</param>
internal sealed record NemotronBenchOptions(
    int Runs = 1,
    double Speed = 0,
    int ForceEndpointMs = 0,
    int ChunkSamples = NemotronProtocol.MaxAudioSamples,
    int FinishTimeoutSeconds = 60);

/// <summary>1 回の流し込みの計測。本文は <see cref="Text"/> だけが持つ（診断ファイルにのみ書く）。</summary>
internal sealed record NemotronRunMetrics(
    double AudioSec,
    double WallMs,
    double StreamRtf,
    double ModelRtf,
    double BeginMs,
    double FirstStepMs,
    double SteadyStepMedianMs,
    double StepAvgMs,
    double StepP99Ms,
    double RoundTripP99Ms,
    int Steps,
    double FinishMs,
    int Partials,
    int Finals,
    int ForcedFinals,
    double? FirstPartialAtMs,
    double? FirstPartialLagMs,
    IReadOnlyList<double> FinalLagMs,
    long StaleDropped,
    string Text);

internal static class NemotronBench
{
    /// <summary>PCM を 1 録音として流し、計測を返す。</summary>
    public static async Task<NemotronRunMetrics> RunOnceAsync(NemotronWorkerClient client, float[] pcm, NemotronBenchOptions o, CancellationToken ct)
    {
        var beginStart = Stopwatch.GetTimestamp();
        var rec = await client.BeginAsync(new NemotronBegin(o.ForceEndpointMs), TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var beginMs = Ms(Stopwatch.GetTimestamp() - beginStart);

        var partials = new List<NemotronPartialEvent>();
        var finals = new List<NemotronFinalEvent>();
        var consumer = Task.Run(async () =>
        {
            await foreach (var e in rec.Events.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (e is NemotronPartialEvent p) partials.Add(p);
                else if (e is NemotronFinalEvent f) finals.Add(f);
            }
        }, ct);

        var t0 = Stopwatch.GetTimestamp();
        var chunk = Math.Clamp(o.ChunkSamples, 1, NemotronProtocol.MaxAudioSamples);
        for (var pos = 0; pos < pcm.Length; pos += chunk)
        {
            var n = Math.Min(chunk, pcm.Length - pos);
            if (o.Speed > 0)
            {
                // 実時間: このフレームの最後のサンプルが録れた時刻まで待つ。
                var due = t0 + (long)((pos + n) / (double)PcmRate / o.Speed * Stopwatch.Frequency);
                var wait = due - Stopwatch.GetTimestamp();
                if (wait > 0) await Task.Delay(TimeSpan.FromSeconds((double)wait / Stopwatch.Frequency), ct).ConfigureAwait(false);
            }
            await rec.SendAsync(pos, pcm.AsMemory(pos, n), ct).ConfigureAwait(false);
        }
        var finish = await rec.FinishAsync(TimeSpan.FromSeconds(o.FinishTimeoutSeconds), ct).ConfigureAwait(false);
        await consumer.ConfigureAwait(false);
        var endTicks = rec.EndedTicks;

        var steps = rec.Steps;
        var stepMs = steps.Select(s => s.StepUs / 1000.0).ToArray();
        var rtt = steps.Select(s => Ms(s.AckTicks - s.SentTicks)).ToArray();
        var audioSec = pcm.Length / (double)PcmRate;
        var wallMs = Ms(endTicks - t0);
        var firstPartial = partials.FirstOrDefault(p => p.Value.Text.Length > 0);
        var forced = finals.Count(f => f.Value.Forced);
        double Lag(NemotronEvent e, long processed) => Ms(e.Ticks - t0) - processed / (double)PcmRate * 1000 / (o.Speed > 0 ? o.Speed : 1);
        return new NemotronRunMetrics(
            audioSec, wallMs, wallMs / 1000 / audioSec, stepMs.Sum() / 1000 / audioSec,
            beginMs,
            stepMs.Length > 0 ? stepMs[0] : 0,
            stepMs.Length > 1 ? Percentile(stepMs.Skip(1).ToArray(), 0.5) : 0,
            stepMs.Length > 0 ? stepMs.Average() : 0,
            Percentile(stepMs, 0.99), Percentile(rtt, 0.99), steps.Count,
            Ms(endTicks - rec.FinishSentTicks),
            partials.Count, finals.Count, forced,
            firstPartial is null ? null : Ms(firstPartial.Ticks - t0),
            firstPartial is null || o.Speed <= 0 ? null : Lag(firstPartial, firstPartial.Value.Processed),
            o.Speed > 0 ? finals.Select(f => Lag(f, f.Value.Processed)).ToArray() : [],
            client.StaleDropped,
            string.Concat(finals.Select(f => f.Value.Text)));
    }

    /// <summary>先頭 <paramref name="seconds"/> 秒だけ流して取消し、abort から ended までの時間を返す（false = 応答せず子を回収した）。</summary>
    public static async Task<(bool Reused, double AbortMs)> AbortAfterAsync(NemotronWorkerClient client, float[] pcm, double seconds, CancellationToken ct)
    {
        var rec = await client.BeginAsync(new NemotronBegin(), TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var drain = Task.Run(async () => { await foreach (var _ in rec.Events.ReadAllAsync(ct).ConfigureAwait(false)) { } }, ct);
        var end = Math.Min(pcm.Length, (int)(seconds * PcmRate));
        for (var pos = 0; pos < end; pos += NemotronProtocol.MaxAudioSamples)
            await rec.SendAsync(pos, pcm.AsMemory(pos, Math.Min(NemotronProtocol.MaxAudioSamples, end - pos)), ct).ConfigureAwait(false);
        var t = Stopwatch.GetTimestamp();
        var ok = await rec.AbortAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        var ms = Ms(Stopwatch.GetTimestamp() - t);
        try { await drain.ConfigureAwait(false); } catch { }
        return (ok, ms);
    }

    private const int PcmRate = 16000;

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    public static double Percentile(double[] values, double p)
    {
        if (values.Length == 0) return 0;
        var s = values.OrderBy(v => v).ToArray();
        // 最近傍順位法（上流のチャンク p99 と同様に、上位の外れ値を丸めない）。
        var idx = (int)Math.Ceiling(p * s.Length) - 1;
        return s[Math.Clamp(idx, 0, s.Length - 1)];
    }

    public static string FormatSummary(string name, IReadOnlyList<NemotronRunMetrics> runs, string? reference)
    {
        var sb = new StringBuilder();
        double P50(Func<NemotronRunMetrics, double> f) => Percentile(runs.Select(f).ToArray(), 0.5);
        sb.AppendLine($"[{name}] runs={runs.Count} audio={runs[0].AudioSec:0.00}s");
        sb.AppendLine($"  stream RTF (wall/audio) p50={P50(r => r.StreamRtf):0.000}  model RTF (sum step/audio) p50={P50(r => r.ModelRtf):0.000}");
        sb.AppendLine($"  chunk step avg p50={P50(r => r.StepAvgMs):0.0} ms  p99 p50={P50(r => r.StepP99Ms):0.0} ms  round-trip p99 p50={P50(r => r.RoundTripP99Ms):0.0} ms  (steps={runs[0].Steps}, max 1 unacked PCM frame)");
        sb.AppendLine($"  begin p50={P50(r => r.BeginMs):0.0} ms  first step p50={P50(r => r.FirstStepMs):0.0} ms  steady step median p50={P50(r => r.SteadyStepMedianMs):0.0} ms  finish->ended p50={P50(r => r.FinishMs):0.0} ms");
        sb.AppendLine($"  partials={runs[0].Partials} finals={runs[0].Finals} forced={runs[0].ForcedFinals} stale-dropped={runs.Max(r => r.StaleDropped)}");
        if (runs[0].FirstPartialAtMs is { } at) sb.AppendLine($"  first non-empty partial at {at:0} ms from first send" + (runs[0].FirstPartialLagMs is { } lag ? $"; lag behind real time {lag:0} ms" : ""));
        if (runs[0].FinalLagMs.Count > 0)
            sb.AppendLine($"  final lag behind real time (per utterance, run 1): " + string.Join(", ", runs[0].FinalLagMs.Select(l => $"{l:0}")) + " ms");
        var same = runs.All(r => r.Text == runs[0].Text);
        sb.AppendLine($"  text identical across runs: {same}");
        if (reference is not null)
            sb.AppendLine($"  CER (whitespace stripped) {Cer.Compute(reference, runs[0].Text, false) * 100:0.0}%  CER (punctuation stripped) {Cer.Compute(reference, runs[0].Text, true) * 100:0.0}%");
        return sb.ToString();
    }
}
