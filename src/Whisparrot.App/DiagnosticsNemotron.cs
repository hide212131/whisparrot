using System.IO;
using System.Globalization;
using System.Text.Json;
using Whisparrot.Infrastructure.Audio;
using Whisparrot.Infrastructure.Nemotron;

namespace Whisparrot.App;

/// <summary>
/// Nemotron ASR ワーカー（フェーズ 1 の診断入口）。録音済み WAV（16 kHz / mono / PCM16）を専用子へ 320 ms ずつ流し、計測と CER を出す。
/// 設定 <c>recognition.local_engine</c> は読まない（フェーズ 2）。
///   --nemotron-probe &lt;a.wav[=原稿.txt]&gt; [b.wav ...] [--worker &lt;nemo-speech-worker.exe&gt;]（省略時は既定の解決: 環境変数 → exe 隣 → 同梱） [--model &lt;gguf&gt;] [--skip-hash]
///        [--speed 0|1]（0 = 最速、1 = 実時間）[--runs N] [--endpointing] [--stop-ms 800] [--force-ms 6000]
///        [--right-context 3] [--warmup-ms 4000] [--abort-at-sec S]（本番の前に取消を 1 回挟み、モデルの再利用を確かめる） [--out &lt;dir&gt;]（本文 .txt と計測 .json）
/// 出力は計測値と CER のみ。本文は --out のファイルにだけ書く。
/// </summary>
internal static partial class Diagnostics
{
    /// <summary>--nemo-worker-info: 同梱ワーカーの有無と展開結果（展開先・所要時間・ライセンス文書の有無）を表示する。</summary>
    public static int NemoWorkerInfo(NemotronWorkerRuntime runtime)
    {
        Console.WriteLine($"embedded={runtime.IsEmbedded}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var path = runtime.Resolve();
        Console.WriteLine($"resolved={path ?? "(null)"} ms={sw.ElapsedMilliseconds} error={runtime.LastError ?? "-"}");
        if (path is null) return 1;
        var dir = Path.GetDirectoryName(path)!;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
            Console.WriteLine($"  {Path.GetRelativePath(dir, f)} {new FileInfo(f).Length}");
        Console.WriteLine($"default_worker_path={NemotronEngine.DefaultWorkerPath() ?? "(null)"}");
        return 0;
    }

    public static int NemotronProbe(string[] args)
    {
        try { return NemotronProbeAsync(args).GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"nemotron-probe failed: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> NemotronProbeAsync(string[] args)
    {
        string? Opt(string n) { var i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        int Int(string n, int d) => Opt(n) is { } v ? int.Parse(v, CultureInfo.InvariantCulture) : d;
        var inputs = new List<(string Wav, string? Reference)>();
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i].StartsWith("--")) { if (args[i] is not ("--endpointing" or "--skip-hash")) i++; continue; }
            var parts = args[i].Split('=', 2);
            inputs.Add((parts[0], parts.Length > 1 ? parts[1] : null));
        }
        if (inputs.Count == 0) throw new ArgumentException("WAV が必要です");
        var worker = Opt("--worker") ?? NemotronEngine.DefaultWorkerPath() ?? throw new ArgumentException("ワーカーが見つかりません（--worker で指定、または同梱ワーカーが必要）");
        var model = Opt("--model") ?? NemotronModel.DefaultPath;
        var outDir = Opt("--out");
        if (outDir is not null) Directory.CreateDirectory(outDir);

        if (!args.Contains("--skip-hash"))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var status = await NemotronModel.VerifyAsync(model);
            Console.WriteLine($"model: {status} ({sw.ElapsedMilliseconds} ms)");
            if (status != NemotronModelStatus.Ok) return 2;
        }

        var endpointing = args.Contains("--endpointing");
        var init = new NemotronInit(model, "ja-JP", Int("--right-context", 3), endpointing, Int("--stop-ms", 800), Int("--warmup-ms", 4000));
        var options = new NemotronBenchOptions(Int("--runs", 1), double.Parse(Opt("--speed") ?? "0", CultureInfo.InvariantCulture), Int("--force-ms", 0));
        Console.WriteLine($"config: endpointing={endpointing} stop-ms={init.StopHistoryMs} force-ms={options.ForceEndpointMs} right-context={init.RightContext} speed={options.Speed} runs={options.Runs}");

        var t = System.Diagnostics.Stopwatch.StartNew();
        await using var client = await NemotronWorkerClient.StartAsync(new NemotronProcessLauncher(), Path.GetFullPath(worker), init, 1, TimeSpan.FromSeconds(120), CancellationToken.None);
        Console.WriteLine($"ready after {t.ElapsedMilliseconds} ms: load={client.Ready.LoadMs} ms warmup={client.Ready.WarmupMs} ms (first warmup step {client.Ready.WarmupFirstStepMs} ms) nemo={client.Ready.Nemo}");

        foreach (var (wav, refPath) in inputs)
        {
            var name = Path.GetFileNameWithoutExtension(wav);
            var pcm = WavFileRecorder.ReadPcm(wav).Samples;
            if (Opt("--abort-at-sec") is { } abortAt)
            {
                var (reused, abortMs) = await NemotronBench.AbortAfterAsync(client, pcm, double.Parse(abortAt, CultureInfo.InvariantCulture), CancellationToken.None);
                Console.WriteLine($"[{name}] abort at {abortAt}s: model reused={reused}, abort->ended {abortMs:0.0} ms");
            }
            var runs = new List<NemotronRunMetrics>();
            for (var r = 0; r < options.Runs; r++) runs.Add(await NemotronBench.RunOnceAsync(client, pcm, options, CancellationToken.None));
            var reference = refPath is null ? null : await File.ReadAllTextAsync(refPath);
            Console.Write(NemotronBench.FormatSummary(name, runs, reference));
            if (outDir is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(outDir, name + ".txt"), runs[0].Text);
                await File.WriteAllTextAsync(Path.Combine(outDir, name + ".json"),
                    JsonSerializer.Serialize(runs.Select(m => m with { Text = "" }), new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        return 0;
    }
}
