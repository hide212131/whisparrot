using System.Globalization;
using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Tests.Recognition;

/// <summary>
/// 実モデル・実ネイティブでの推論状態の再利用の検証と固定費の計測。環境変数が揃ったときだけ動く（通常の回帰では何もせず成功する。動かしたことはレポートに記録する）。
///   WHISPARROT_TEST_MODEL   ggml モデル（small）のパス
///   WHISPARROT_TEST_AUDIO   16 kHz mono 16-bit の WAV（日本語の音声。区間 A・B・C を切り出す）
///   WHISPARROT_TEST_RUNTIME 「runtimes/&lt;platform&gt;-&lt;arch&gt;/」を含むディレクトリ（Whisper.net.Runtime の native を並べたもの）
///   WHISPARROT_TEST_REPORT  計測結果（数値のみ。本文は含めない）を追記するファイル（任意）
/// </summary>
public sealed class RealModelReuseTests
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    private static bool Configured(out string model, out string audio, out string runtime)
    {
        model = Env("WHISPARROT_TEST_MODEL") ?? "";
        audio = Env("WHISPARROT_TEST_AUDIO") ?? "";
        runtime = Env("WHISPARROT_TEST_RUNTIME") ?? "";
        return model.Length > 0 && audio.Length > 0 && runtime.Length > 0 && File.Exists(model) && File.Exists(audio) && Directory.Exists(runtime);
    }

    private static readonly object NativeLock = new();
    private static bool _nativeReady;

    private static void SetupNative(string runtime)
    {
        lock (NativeLock)
        {
            if (_nativeReady) return;
            RuntimeOptions.LibraryPath = Path.Combine(runtime, "whisper.dll");
            RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu];
            _nativeReady = true;
        }
    }

    /// <summary>16 kHz mono 16-bit PCM の WAV を float へ。ヘッダーの検証だけして、data チャンクを読む。</summary>
    private static float[] ReadWav(string path)
    {
        var b = File.ReadAllBytes(path);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(b, 0, 4));
        var pos = 12;
        int channels = 0, rate = 0, bits = 0;
        while (pos + 8 <= b.Length)
        {
            var id = Encoding.ASCII.GetString(b, pos, 4);
            var len = BitConverter.ToInt32(b, pos + 4);
            if (id == "fmt ")
            {
                channels = BitConverter.ToInt16(b, pos + 10);
                rate = BitConverter.ToInt32(b, pos + 12);
                bits = BitConverter.ToInt16(b, pos + 22);
            }
            else if (id == "data")
            {
                Assert.Equal((1, 16000, 16), (channels, rate, bits));
                var n = Math.Min(len, b.Length - pos - 8) / 2;
                var f = new float[n];
                for (var i = 0; i < n; i++) f[i] = BitConverter.ToInt16(b, pos + 8 + i * 2) / 32768f;
                return f;
            }
            pos += 8 + len + (len & 1);
        }
        throw new InvalidDataException("data チャンクがありません");
    }

    private static float[] Slice(float[] all, int startSec, int seconds) => all[(startSec * 16000)..((startSec + seconds) * 16000)];

    private static float[] Noise(int seconds, int seed, float amp)
    {
        var rnd = new Random(seed);
        var f = new float[seconds * 16000];
        for (var i = 0; i < f.Length; i++) f[i] = (float)(rnd.NextDouble() * 2 - 1) * amp;
        return f;
    }

    private static int Threads => Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1));

    private static (SegmentEngine Engine, WhisperFactory Factory) NewEngine(string model, out TimeSpan factoryTime, out TimeSpan stateInit)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var factory = WhisperFactory.FromPath(model);
        factoryTime = sw.Elapsed;
        var engine = new SegmentEngine(new WhisperSegmentProcessor(factory, "ja", Threads));
        stateInit = engine.Prepare();
        return (engine, factory);
    }

    /// <summary>新規の状態で一件だけ認識した結果（比較の基準）。</summary>
    private static async Task<string> FreshAsync(string model, float[] pcm)
    {
        var (engine, factory) = NewEngine(model, out _, out _);
        using (factory)
        using (engine) return (await engine.RecognizeAsync(pcm)).Text;
    }

    [Fact]
    public async Task Reused_state_gives_the_same_text_as_a_fresh_state_for_A_B_A_and_around_noise()
    {
        if (!Configured(out var model, out var audio, out var runtime)) return;
        SetupNative(runtime);
        var wav = ReadWav(audio);
        var a = Slice(wav, 0, 12);
        var b = Slice(wav, 12, 12);
        var noise = Noise(12, 7, 0.02f);

        var freshA = await FreshAsync(model, a);
        var freshB = await FreshAsync(model, b);
        var freshNoise = await FreshAsync(model, noise);
        Assert.Equal(freshA, await FreshAsync(model, a)); // 新規状態どうしは再現する（比較の前提）

        var (engine, factory) = NewEngine(model, out _, out _);
        using (factory)
        using (engine)
        {
            Assert.Equal(freshA, (await engine.RecognizeAsync(a)).Text);
            await engine.SettleAsync();
            Assert.Equal(freshB, (await engine.RecognizeAsync(b)).Text);
            await engine.SettleAsync();
            Assert.Equal(freshA, (await engine.RecognizeAsync(a)).Text); // A → B → A
            await engine.SettleAsync();
            Assert.Equal(freshNoise, (await engine.RecognizeAsync(noise)).Text);
            await engine.SettleAsync();
            Assert.Equal(freshA, (await engine.RecognizeAsync(a)).Text); // 雑音の後でも A は変わらない
            await engine.SettleAsync();
            Assert.Equal(1, engine.StateInits);
            Report($"reuse_semantics state_inits={engine.StateInits} state_resets={engine.StateResets}");
        }
    }

    [Fact]
    public async Task Measure_state_init_versus_inference_for_new_and_reused_state()
    {
        if (!Configured(out var model, out var audio, out var runtime)) return;
        SetupNative(runtime);
        var wav = ReadWav(audio);
        foreach (var seconds in new[] { 4, 12 })
        {
            var chunks = Enumerable.Range(0, 5).Select(i => Slice(wav, i * seconds, seconds)).ToArray();
            var (engine, factory) = NewEngine(model, out var factoryTime, out var firstInit);
            using (factory)
            using (engine)
            {
                Report($"seconds={seconds} factory_ms={factoryTime.TotalMilliseconds:0} first_state_init_ms={firstInit.TotalMilliseconds:0}");
                // 同一子・状態再利用: 初回（暖機前）と反復。
                for (var i = 0; i < chunks.Length; i++)
                {
                    var r = await engine.RecognizeAsync(chunks[i]);
                    Report($"seconds={seconds} mode=reused run={i} state_init_ms={r.StateInit.TotalMilliseconds:0} pre_encode_ms={r.PreEncode.TotalMilliseconds:0} full_ms={r.Full.TotalMilliseconds:0} resets={engine.StateResets} decode_steps={r.DecodeSteps} sampled={(r.RandomSamplingPossible ? 1 : 0)}");
                    await engine.SettleAsync();
                }
            }
            // 従来相当: 要求ごとに状態を作って捨てる（同じ Factory・同じ PCM）。
            using var f2 = WhisperFactory.FromPath(model);
            using var p = f2.CreateBuilder().WithLanguage("ja").WithThreads(Threads).WithNoContext().Build();
            for (var i = 0; i < chunks.Length; i++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await foreach (var _ in p.ProcessAsync(chunks[i])) { }
                var total = sw.Elapsed;
                var t = p.LastTimings;
                Report($"seconds={seconds} mode=per_request_state run={i} total_ms={total.TotalMilliseconds:0} state_init_ms={t.StateInit.TotalMilliseconds:0} pre_encode_ms={t.PreEncode.TotalMilliseconds:0} full_ms={t.Full.TotalMilliseconds:0}");
            }
        }
    }

    private static void Report(string line)
    {
        if (Env("WHISPARROT_TEST_REPORT") is { } path) File.AppendAllText(path, line + Environment.NewLine);
    }
}
