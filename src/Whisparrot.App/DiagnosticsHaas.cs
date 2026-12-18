using System.IO;
using System.Globalization;
using System.Text.Json;
using Whisparrot.Core;
using Whisparrot.Infrastructure;
using Whisparrot.Infrastructure.Audio;
using Whisparrot.Infrastructure.Haas;
using Whisparrot.Infrastructure.Nemotron;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.App;

/// <summary>
/// Haas の診断入口（フェーズ 1）。録音済み WAV（16 kHz / mono / PCM16）を製品コード（資産の検証・展開 → ワーカーのホスト → 親側の区間分割 → 確定結果）へ流し、計測と CER を出す。
/// 設定 <c>recognition.local_engine</c> は読まない。
///   --haas-probe &lt;a.wav[=原稿.txt]&gt; [b.wav ...] [--assets &lt;dir&gt;]（haas-runtime-&lt;rid&gt;.zip と .manifest.json の場所。省略時は 環境変数 WHISPARROT_HAAS_ASSETS → exe の隣 → exe 同梱リソースの順）
///        [--cache &lt;dir&gt;]（ランタイムの展開先。省略時は既定）[--model &lt;safetensors&gt;] [--skip-hash] [--threads N]
///        [--mode product|rtf]（product = 製品の区間分割と連続認識の経路、rtf = フェーズ 0 と同条件の直接デコード）
///        [--runs N] [--speed 0|1]（0 = 最速、1 = 実時間で送る）[--clip a-b]（秒）[--tail-silence S]（末尾に足す無音）[--speech-end S]（発話終端の位置。省略時は clip の終端）
///        [--silence-test S]（無音・低雑音 S 秒を流し、確定区間が出ないことを確認）[--out &lt;dir&gt;]（本文 .txt と計測 .json）
/// 出力は計測値と CER のみ。本文は --out のファイルにだけ書く。
/// </summary>
internal static partial class Diagnostics
{
    /// <summary>--haas-notices-info: 第三者通知（資産の licenses/）の供給元・件数・ArmPL EULA の有無を、全文書を検証して読み出した結果とともに出す。本文は出さない。</summary>
    public static int HaasNoticesInfo()
    {
        try
        {
            var n = BundledHaas.Notices();
            Console.WriteLine($"notices: available={n.Available}");
            if (!n.Available) return 2;
            var docs = n.List();
            long bytes = 0;
            foreach (var d in docs) bytes += n.Read(d.Path).Length;
            Console.WriteLine($"notices: documents={docs.Count} verifiedBytes={bytes} components={docs.Select(d => d.Component).Distinct().Count()} armpl={n.IncludesArmPerformanceLibraries()}");
            foreach (var d in docs.Where(d => d.Component.StartsWith("armpl-") || !d.IsText)) Console.WriteLine($"notices: {(d.IsText ? "text" : "external")} {d.Display} ({d.Size} bytes)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"haas-notices-info failed: {ex.GetType().Name}: {(ex is HaasRuntimeException hr ? hr.Code : ex.Message)}");
            return 1;
        }
    }

    public static int HaasProbe(string[] args)
    {
        try { return HaasProbeAsync(args).GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"haas-probe failed: {ex.GetType().Name}: {(ex is HaasRuntimeException hr ? hr.Code : ex is HaasWorkerException hw ? hw.Code : ex.Message)}");
            return 1;
        }
    }

    private sealed class ProbeLog : IDiagnosticLog
    {
        public List<DiagnosticEntry> Entries { get; } = [];
        public void Write(DiagnosticEntry entry) { lock (Entries) Entries.Add(entry); }
        public List<DiagnosticEntry> Snapshot() { lock (Entries) return [.. Entries]; }
    }

    private static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return double.NaN;
        var s = values.OrderBy(x => x).ToArray();
        var k = (s.Length - 1) * p;
        var lo = (int)Math.Floor(k);
        var hi = (int)Math.Ceiling(k);
        return s[lo] + (s[hi] - s[lo]) * (k - lo);
    }

    private static async Task<int> HaasProbeAsync(string[] args)
    {
        string? Opt(string n) { var i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        int Int(string n, int d) => Opt(n) is { } v ? int.Parse(v, CultureInfo.InvariantCulture) : d;
        double Dbl(string n, double d) => Opt(n) is { } v ? double.Parse(v, CultureInfo.InvariantCulture) : d;
        var inputs = new List<(string Wav, string? Reference)>();
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i].StartsWith("--")) { if (args[i] is not "--skip-hash") i++; continue; }
            var parts = args[i].Split('=', 2);
            inputs.Add((parts[0], parts.Length > 1 ? parts[1] : null));
        }
        var silenceTest = Opt("--silence-test");
        if (inputs.Count == 0 && silenceTest is null) throw new ArgumentException("WAV または --silence-test が必要です");

        var rid = NativeRuntime.CurrentRid();
        var cache = Opt("--cache") ?? AppPaths.RuntimeCacheRoot;
        var model = Opt("--model") ?? HaasModel.DefaultPath;
        var threads = Int("--threads", HaasEngine.ResolveThreads(Environment.ProcessorCount, null));
        var mode = Opt("--mode") ?? "product";
        var runsN = Int("--runs", mode == "rtf" ? 6 : 1);
        var speed = Dbl("--speed", 0);
        var outDir = Opt("--out");
        if (outDir is not null) Directory.CreateDirectory(outDir);
        var assetsOpt = Opt("--assets");
        // --assets 指定時はそのフォルダの資産だけを使う。未指定は製品と同じ既定の解決（環境変数 → exe 隣 → 同梱リソース）。
        IHaasAssetSource assetSource = assetsOpt is not null
            ? new FileHaasAssetSource(assetsOpt, rid)
            : HaasAssets.CreateDefaultSource(rid, BundledHaas.Resources, Environment.GetEnvironmentVariable(HaasAssets.OverrideEnvironmentVariable), AppPaths.AppDirectory);
        var runtime = new HaasRuntime(assetSource, cache, AppInfo.Version, rid);
        Console.WriteLine($"assets: origin={(assetSource is LayeredHaasAssetSource l ? l.Origin ?? "none" : "assets-option")}");
        Console.WriteLine($"config: rid={rid} mode={mode} threads={threads} runs={runsN} speed={speed} logicalCpus={Environment.ProcessorCount}");

        // ランタイム: 初回（展開または検証）と、続けて全ファイル照合（キャッシュ検証時間）
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var info = await runtime.EnsureAsync(CancellationToken.None);
        Console.WriteLine($"runtime: reused={info.Reused} total={sw.ElapsedMilliseconds} ms archiveHash={info.ArchiveHashMs} ms extract={info.ExtractMs} ms verify={info.VerifyMs} ms digest={info.Digest[..16]}");
        sw.Restart();
        var again = await runtime.EnsureAsync(CancellationToken.None);
        Console.WriteLine($"runtime_cache_verify: reused={again.Reused} {sw.ElapsedMilliseconds} ms");

        if (!args.Contains("--skip-hash"))
        {
            sw.Restart();
            var status = await HaasModel.VerifyAsync(model);
            Console.WriteLine($"model: {status} ({sw.ElapsedMilliseconds} ms)");
            if (status != HaasModelStatus.Ok) return 2;
        }

        var report = new Dictionary<string, object?>();
        if (mode == "rtf") await HaasRtfAsync(info, model, threads, inputs, runsN, outDir, Opt("--clip"), report);
        else await HaasProductAsync(runtime, model, threads, inputs, runsN, speed, outDir, Opt("--clip"), Dbl("--tail-silence", 0), Opt("--speech-end"), silenceTest, report);
        return 0;
    }

    private static float[] ReadClip(string wav, string? clip)
    {
        var pcm = WavFileRecorder.ReadPcm(wav).Samples;
        if (clip is null) return pcm;
        var p = clip.Split('-');
        var a = (int)(double.Parse(p[0], CultureInfo.InvariantCulture) * 16000);
        var b = Math.Min(pcm.Length, (int)(double.Parse(p[1], CultureInfo.InvariantCulture) * 16000));
        return pcm[a..b];
    }

    /// <summary>フェーズ 0 と同じ条件の直接デコード（上流 segments() 相当の区間分け、暖機後 p50）。製品のワーカーホスト（HaasWorkerClient）経由。</summary>
    private static async Task HaasRtfAsync(HaasRuntimeInfo info, string model, int threads, List<(string Wav, string? Reference)> inputs, int runs, string? outDir, string? clip, Dictionary<string, object?> report)
    {
        var t = System.Diagnostics.Stopwatch.StartNew();
        await using var client = await HaasWorkerClient.StartAsync(new HaasProcessLauncher(), info, new HaasInit(model, "fp32", threads), 1, TimeSpan.FromSeconds(120), CancellationToken.None);
        Console.WriteLine($"ready after {t.ElapsedMilliseconds} ms: import={client.Ready.ImportMs} ms load={client.Ready.LoadMs} ms warmup={client.Ready.WarmupMs} ms threads={client.Ready.Threads} dtype={client.Ready.Dtype} peakWs={client.Ready.PeakWs / 1048576} MiB peakCommit={client.Ready.PeakCommit / 1048576} MiB");
        ulong rec = 0;
        foreach (var (wav, refPath) in inputs)
        {
            var name = Path.GetFileNameWithoutExtension(wav);
            var pcm = ReadClip(wav, clip);
            var segs = UpstreamSegments(pcm);
            var dur = pcm.Length / 16000.0;
            var rtfs = new List<double>();
            var rtfsRound = new List<double>();
            string text = "";
            for (var r = 0; r < runs; r++)
            {
                rec++;
                double dec = 0;
                var wall = System.Diagnostics.Stopwatch.StartNew();
                var sb = new System.Text.StringBuilder();
                ushort si = 0;
                foreach (var seg in segs)
                {
                    var res = await client.DecodeAsync(rec, ++si, seg, TimeSpan.FromSeconds(120), CancellationToken.None);
                    dec += res.DecodeUs / 1e6;
                    sb.Append(res.Text);
                }
                rtfs.Add(dec / dur);
                rtfsRound.Add(wall.Elapsed.TotalSeconds / dur);
                text = sb.ToString();
            }
            var warm = rtfs.Skip(1).ToList();
            Console.WriteLine($"[{name}] audio={dur:0.0}s segments={segs.Count} ({string.Join("/", segs.Select(s => s.Length))}) rtf first={rtfs[0]:0.000} p50warm={(warm.Count > 0 ? Percentile(warm, 0.5) : double.NaN):0.000} range=[{(warm.Count > 0 ? warm.Min() : double.NaN):0.000}-{(warm.Count > 0 ? warm.Max() : double.NaN):0.000}] p50roundtrip={Percentile(rtfsRound.Skip(1).ToList(), 0.5):0.000}");
            if (refPath is not null)
            {
                var reference = await File.ReadAllTextAsync(refPath);
                Console.WriteLine($"[{name}] cer_strip_punct={Cer.Compute(reference, text, true) * 100:0.0000}% cer_space_only={Cer.Compute(reference, text, false) * 100:0.0000}%");
            }
            if (outDir is not null) await File.WriteAllTextAsync(Path.Combine(outDir, name + ".rtf.txt"), text);
        }
        Console.WriteLine($"worker_stale_dropped={client.StaleDropped}");
    }

    /// <summary>上流 haas.py segments() 相当（30 秒超だけ、22〜29 秒の 40 ms 窓で平均二乗エネルギー最小の中心で切る）。フェーズ 0 のドライバーと同じ。</summary>
    private static List<float[]> UpstreamSegments(float[] wave)
    {
        var output = new List<float[]>();
        var w = wave;
        while (w.Length > 30 * 16000)
        {
            var stop = Math.Min(30 * 16000, w.Length - 16000);
            var end = stop - stop % 640;
            double best = double.MaxValue;
            var bestI = 0;
            var i = 0;
            for (var s = 22 * 16000; s < end; s += 640, i++)
            {
                if (s + 640 > w.Length) break;
                double e = 0;
                for (var k = 0; k < 640; k++) e += (double)w[s + k] * w[s + k];
                e /= 640;
                if (e < best) { best = e; bestI = i; }
            }
            var cut = 22 * 16000 + bestI * 640 + 320;
            output.Add(w[..cut]);
            w = w[cut..];
        }
        output.Add(w);
        return output;
    }

    /// <summary>製品の経路: HaasEngine（資産の検証済みランタイム・ワーカーのホスト）へ 320 ms ずつ送り、親側の区間分割で閉じた区間の確定結果を受ける。</summary>
    private static async Task HaasProductAsync(HaasRuntime runtime, string model, int threads, List<(string Wav, string? Reference)> inputs, int runs, double speed,
        string? outDir, string? clip, double tailSilence, string? speechEndOpt, string? silenceTest, Dictionary<string, object?> report)
    {
        var log = new ProbeLog();
        using var engine = new HaasEngine(runtime, model, new HaasProcessLauncher(), verify: (_, _) => Task.FromResult(HaasModelStatus.Ok), threads: threads) { Diagnostics = log };
        var t = System.Diagnostics.Stopwatch.StartNew();
        engine.PrepareInBackground();
        await engine.EnsureReadyAsync(CancellationToken.None);
        Console.WriteLine($"engine_ready after {t.ElapsedMilliseconds} ms (ランタイムの全ファイル照合＋起動＋モデルロード＋ウォームアップ)");
        foreach (var e in log.Snapshot().Where(x => x.Outcome is "runtime_verified" or "runtime_extracted" or "prepared"))
            Console.WriteLine($"  prepare_stage {e.Outcome} {e.StageMs} ms");

        async Task<(List<(double TMs, string Text, long End, bool Forced)> Finals, double StopMs, double FinishMs, double SpeechEndSentMs, double SendDoneMs)> RunOnce(float[] pcm, long speechEnd)
        {
            var session = await engine.BeginAsync(0, CancellationToken.None);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var finals = new List<(double, string, long, bool)>();
            var reader = Task.Run(async () =>
            {
                await foreach (var ev in session.Events.ReadAllAsync())
                    if (ev is ContinuousFinal f) lock (finals) finals.Add((clock.Elapsed.TotalMilliseconds, f.Text, f.DecodedSample, f.Forced));
            });
            const int chunk = 5120; // 連続認識の送信単位（320 ms）と同じ
            double speechSent = 0;
            for (long pos = 0; pos < pcm.Length; pos += chunk)
            {
                var n = (int)Math.Min(chunk, pcm.Length - pos);
                if (speed > 0)
                {
                    // 録音側は、そのチャンクの音声が全部そろった時点で渡す
                    var due = (pos + n) / 16000.0 / speed * 1000;
                    var wait = due - clock.Elapsed.TotalMilliseconds;
                    if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait));
                }
                await session.SendAsync(pos, pcm.AsMemory((int)pos, n), CancellationToken.None);
                if (speechSent == 0 && pos + n >= speechEnd) speechSent = clock.Elapsed.TotalMilliseconds;
            }
            var sendDone = clock.Elapsed.TotalMilliseconds;
            await session.FinishAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
            var finish = clock.Elapsed.TotalMilliseconds;
            await reader;
            lock (finals) return ([.. finals], sendDone, finish - sendDone, speechSent, sendDone);
        }

        foreach (var (wav, refPath) in inputs)
        {
            var name = Path.GetFileNameWithoutExtension(wav);
            var clipped = ReadClip(wav, clip);
            var speechEnd = speechEndOpt is not null ? (long)(double.Parse(speechEndOpt, CultureInfo.InvariantCulture) * 16000) : clipped.Length;
            var pcm = tailSilence > 0 ? [.. clipped, .. new float[(int)(tailSilence * 16000)]] : clipped;
            var fromSpeechEnd = new List<double>();
            var stopToLast = new List<double>();
            var finishMs = new List<double>();
            string text = "";
            List<(double, string, long, bool)>? lastFinals = null;
            var texts = new HashSet<string>();
            for (var r = 0; r < runs; r++)
            {
                var res = await RunOnce(pcm, speechEnd);
                var last = res.Finals.Count > 0 ? res.Finals[^1] : default;
                if (res.Finals.Count > 0)
                {
                    // 発話終端の音声を含む最後の確定区間について、終端のチャンクを渡してから確定するまで
                    fromSpeechEnd.Add(last.TMs - res.SpeechEndSentMs);
                    stopToLast.Add(Math.Max(0, last.TMs - res.StopMs));
                }
                finishMs.Add(res.FinishMs);
                text = string.Concat(res.Finals.Select(f => f.Text));
                texts.Add(text);
                lastFinals = [.. res.Finals.Select(f => (f.TMs, f.Text, f.End, f.Forced))];
            }
            var ends = lastFinals!.Select(f => f.Item3).ToList();
            var monotonic = ends.Zip(ends.Skip(1), (a, b) => b > a).All(x => x);
            Console.WriteLine($"[{name}] audio={pcm.Length / 16000.0:0.0}s segments={lastFinals!.Count} ends=[{string.Join(",", ends)}] forced=[{string.Join(",", lastFinals!.Select(f => f.Item4 ? 1 : 0))}] monotonic_ends={monotonic} texts_identical={texts.Count == 1}");
            Console.WriteLine($"[{name}] speech_end->final ms: n={fromSpeechEnd.Count} p50={Percentile(fromSpeechEnd, 0.5):0} p95={Percentile(fromSpeechEnd, 0.95):0} max={(fromSpeechEnd.Count > 0 ? fromSpeechEnd.Max() : double.NaN):0} | stop->last_final ms p50={Percentile(stopToLast, 0.5):0} p95={Percentile(stopToLast, 0.95):0} | finish ms p50={Percentile(finishMs, 0.5):0} p95={Percentile(finishMs, 0.95):0}");
            if (refPath is not null)
            {
                var reference = await File.ReadAllTextAsync(refPath);
                Console.WriteLine($"[{name}] cer_strip_punct={Cer.Compute(reference, text, true) * 100:0.0000}% cer_space_only={Cer.Compute(reference, text, false) * 100:0.0000}%");
            }
            if (outDir is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(outDir, name + ".txt"), text);
                await File.WriteAllTextAsync(Path.Combine(outDir, name + ".json"), JsonSerializer.Serialize(new { fromSpeechEnd, stopToLast, finishMs, segmentEnds = ends }, new JsonSerializerOptions { WriteIndented = true }));
            }
        }

        if (silenceTest is not null)
        {
            var seconds = double.Parse(silenceTest, CultureInfo.InvariantCulture);
            var rng = new Random(1234);
            foreach (var (label, amp) in new[] { ("zeros", 0.0), ("noise_-50dBFS", 0.003), ("noise_-45dBFS", 0.0056) })
            {
                var pcm = new float[(int)(seconds * 16000)];
                if (amp > 0) for (var i = 0; i < pcm.Length; i++) pcm[i] = (float)((rng.NextDouble() * 2 - 1) * amp);
                var res = await RunOnce(pcm, pcm.Length);
                Console.WriteLine($"silence[{label}] {seconds:0}s: finals={res.Finals.Count} (期待 0) finish={res.FinishMs:0} ms");
            }
        }

        var entries = log.Snapshot();
        var decodes = entries.Where(e => e.Outcome == "segment_decoded" && e.StageMs is not null).Select(e => (double)e.StageMs!.Value).ToList();
        Console.WriteLine($"diag: segment_queued={entries.Count(e => e.Outcome == "segment_queued")} segment_decoded={decodes.Count} segment_failed={entries.Count(e => e.Outcome == "segment_failed")} decode_ms p50={Percentile(decodes, 0.5):0} p95={Percentile(decodes, 0.95):0} max={(decodes.Count > 0 ? decodes.Max() : double.NaN):0}");
        Console.WriteLine($"diag_reasons: {string.Join(",", entries.Where(e => e.Reason is not null).Select(e => e.Reason).Distinct())}");
    }
}
