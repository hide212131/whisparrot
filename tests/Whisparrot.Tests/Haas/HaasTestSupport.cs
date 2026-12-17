using System.IO.Pipelines;
using Whisparrot.Infrastructure.Haas;
using Whisparrot.Infrastructure.Nemotron;
using Whisparrot.Tests.Nemotron;

namespace Whisparrot.Tests.Haas;

/// <summary>テスト用の信号。発話は 440 Hz の正弦波（30 ms フレームの標準偏差が閾値 0.012 を大きく超える）、無音は 0。</summary>
internal static class Signal
{
    public const int Rate = 16_000;

    public static float[] Tone(double seconds, double amp = 0.2, int startSample = 0)
    {
        var n = (int)Math.Round(seconds * Rate);
        var d = new float[n];
        for (var i = 0; i < n; i++) d[i] = (float)(amp * Math.Sin(2 * Math.PI * 440 * (i + startSample) / Rate));
        return d;
    }

    public static float[] Silence(double seconds) => new float[(int)Math.Round(seconds * Rate)];

    public static float[] Noise(double seconds, double amp, int seed = 1)
    {
        var rng = new Random(seed);
        var d = new float[(int)Math.Round(seconds * Rate)];
        for (var i = 0; i < d.Length; i++) d[i] = (float)((rng.NextDouble() * 2 - 1) * amp);
        return d;
    }

    public static float[] Concat(params float[][] parts) => parts.SelectMany(p => p).ToArray();
}

/// <summary>
/// haas_worker.py の代役。フェーズ 0 のワーカーと同じフレームを in-memory のパイプで話す。
/// 受け取った区間の音声を <see cref="Decoded"/> に残し、結果の本文は <see cref="TextFor"/>（既定 <c>s&lt;区間番号&gt;</c>）で決める。
/// </summary>
internal sealed class FakeHaasWorker : IHaasLauncher
{
    public sealed record DecodedSegment(ushort Segment, ulong Recording, uint Generation, float[] Samples, int AudioFrames, int MaxFrameBytes);

    public Func<ushort, float[], string> TextFor = (seg, _) => $"s{seg}";
    public int DecodeDelayMs;
    public bool NeverReady;               // init に ready を返さない（30 秒期限の試験）
    public bool ExitOnHello;              // 起動直後に終了
    public string? InitErrorCode;         // init に致命的エラーを返す
    public bool HangOnDecode;             // decode に応答しない
    public bool ExitOnDecode;             // decode で EOF
    public string? DecodeErrorCode;       // decode に非致命的エラー
    public bool FatalOnDecode;
    public uint GenerationOverride;       // 結果の世代を差し替える
    public int SamplesDelta;              // 結果のサンプル数を狂わせる
    public bool SendStaleResultFirst;     // 本物の結果の前に別の録音への結果を 1 つ送る
    public bool OversizedFrame;           // 結果の代わりに不正な長さのヘッダを送る
    public int ProtocolVersionOverride;   // hello の版を差し替える（0 = そのまま）
    public int LaunchCount;
    public HaasInit? LastInit;
    public readonly List<string> Seen = [];
    public readonly List<DecodedSegment> Decoded = [];
    public Exception? LaunchError;

    public FakeNemotronWorker.FakeProcess? Process { get; private set; }

    public INemotronProcess Launch(HaasRuntimeInfo runtime)
    {
        Interlocked.Increment(ref LaunchCount);
        if (LaunchError is not null) throw LaunchError;
        var toWorker = new Pipe();
        var fromWorker = new Pipe();
        var p = new FakeNemotronWorker.FakeProcess(toWorker.Writer.AsStream(), fromWorker.Reader.AsStream(), toWorker, fromWorker);
        Process = p;
        _ = Task.Run(() => RunAsync(toWorker.Reader.AsStream(), fromWorker.Writer.AsStream(), p));
        return p;
    }

    private async Task RunAsync(Stream input, Stream output, FakeNemotronWorker.FakeProcess p)
    {
        uint gen = 0;
        int declared = 0, got = 0, frames = 0, maxFrame = 0;
        var chunks = new List<float>();
        try
        {
            if (ExitOnHello) { p.Kill(); return; }
            while (!p.HasExited)
            {
                var f = await HaasProtocol.ReadAsync(input, default);
                lock (Seen) Seen.Add(f.Type.ToString());
                switch (f.Type)
                {
                    case HaasFrameType.Hello:
                        gen = f.Generation;
                        await HaasProtocol.WriteJsonAsync(output, HaasFrameType.Hello, 0, gen, 0, new HaasHello(ProtocolVersionOverride != 0 ? ProtocolVersionOverride : 1, "fake"), default);
                        break;
                    case HaasFrameType.Init:
                        LastInit = HaasProtocol.ParseJson<HaasInit>(f.Payload);
                        if (InitErrorCode is not null) { await HaasProtocol.WriteJsonAsync(output, HaasFrameType.Error, 0, 0, 0, new HaasWorkerError(InitErrorCode, true), default); break; }
                        if (NeverReady) break;
                        await HaasProtocol.WriteJsonAsync(output, HaasFrameType.Ready, 0, gen, 0, new HaasReady(100, 200, 300, 700, 1_000_000, 2_000_000, LastInit.Threads, "float32"), default);
                        break;
                    case HaasFrameType.Begin:
                        declared = HaasProtocol.ParseJson<HaasBegin>(f.Payload).Samples;
                        got = 0; frames = 0; maxFrame = 0; chunks.Clear();
                        break;
                    case HaasFrameType.Audio:
                    {
                        var start = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(f.Payload);
                        if (start != got) { await HaasProtocol.WriteJsonAsync(output, HaasFrameType.Error, 0, 0, 0, new HaasWorkerError("bad_audio", true), default); break; }
                        var n = (f.Payload.Length - 8) / 4;
                        var arr = new float[n];
                        Buffer.BlockCopy(f.Payload, 8, arr, 0, n * 4);
                        chunks.AddRange(arr);
                        got += n; frames++; maxFrame = Math.Max(maxFrame, f.Payload.Length);
                        break;
                    }
                    case HaasFrameType.Decode:
                    {
                        if (got != declared) { await HaasProtocol.WriteJsonAsync(output, HaasFrameType.Error, 0, 0, 0, new HaasWorkerError("bad_audio", true), default); break; }
                        var samples = chunks.ToArray();
                        lock (Decoded) Decoded.Add(new DecodedSegment(f.Segment, f.RecordingId, f.Generation, samples, frames, maxFrame));
                        if (ExitOnDecode) { p.Kill(); return; }
                        if (HangOnDecode) break;
                        if (DecodeDelayMs > 0) await Task.Delay(DecodeDelayMs);
                        if (FatalOnDecode) { await HaasProtocol.WriteJsonAsync(output, HaasFrameType.Error, 0, 0, 0, new HaasWorkerError("internal", true), default); break; }
                        if (DecodeErrorCode is not null) { await HaasProtocol.WriteJsonAsync(output, HaasFrameType.Error, f.Segment, gen, f.RecordingId, new HaasWorkerError(DecodeErrorCode, false), default); break; }
                        if (OversizedFrame)
                        {
                            await output.WriteAsync(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 7, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
                            await output.FlushAsync();
                            break;
                        }
                        if (SendStaleResultFirst)
                            await HaasProtocol.WriteJsonAsync(output, HaasFrameType.Result, f.Segment, gen, f.RecordingId + 1, new HaasResult("stale", 1, samples.Length), default);
                        var g = GenerationOverride != 0 ? GenerationOverride : gen;
                        await HaasProtocol.WriteJsonAsync(output, HaasFrameType.Result, f.Segment, g, f.RecordingId, new HaasResult(TextFor(f.Segment, samples), 12_345, samples.Length + SamplesDelta, 3_000_000, 4_000_000), default);
                        break;
                    }
                    case HaasFrameType.Abort:
                        got = 0; declared = 0; chunks.Clear();
                        break;
                }
            }
        }
        catch (Exception)
        {
            // 親が閉じた / 強制終了
        }
        finally
        {
            await output.DisposeAsync();
        }
    }
}

internal sealed class FakeHaasRuntime : IHaasRuntime
{
    public bool Available = true;
    public string? FailCode;
    public int EnsureCount;
    public bool Reused = true;
    public bool IsAvailable => Available;

    public Task<HaasRuntimeInfo> EnsureAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref EnsureCount);
        if (FailCode is not null) throw new HaasRuntimeException(FailCode);
        return Task.FromResult(new HaasRuntimeInfo(@"C:\fake\haas", "0123456789abcdef", Reused, 1, 2, 3));
    }
}
