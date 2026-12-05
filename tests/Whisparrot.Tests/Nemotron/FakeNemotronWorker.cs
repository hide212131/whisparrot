using System.IO.Pipelines;
using Whisparrot.Infrastructure.Nemotron;

namespace Whisparrot.Tests.Nemotron;

/// <summary>
/// nemo-speech-worker の代役。同じフレームプロトコルを in-memory のパイプで話し、
/// 音声 5,120 サンプルごとに partial、<see cref="FinalEveryFrames"/> フレームごとに final を返す。本文は録音ごとに変わる（混線の検出用）。
/// </summary>
internal sealed class FakeNemotronWorker : INemotronLauncher
{
    public int FinalEveryFrames = 3;
    public bool SkipAck;                    // ack を返さない（無応答）
    public long AckPositionOffset;          // 誤った ack 位置
    public uint GenerationOverride;         // 0 でなければ応答の世代を差し替える
    public bool SendStaleAfterEnded;        // ended の後に旧録音の partial を送る
    public bool IgnoreAbort;                // abort に応答しない
    public bool ExitOnFirstAudio;           // 最初の音声で EOF
    public bool FatalOnBegin;
    public bool OversizedFrame;             // 不正な長さのヘッダを送る
    public int PartialProcessedOffset;      // デコード済み位置を送信済みより先にする（不正）
    public readonly List<string> Seen = [];

    public FakeProcess? Process { get; private set; }

    public INemotronProcess Launch(string exePath)
    {
        var toWorker = new Pipe();
        var fromWorker = new Pipe();
        var p = new FakeProcess(toWorker.Writer.AsStream(), fromWorker.Reader.AsStream(), toWorker, fromWorker);
        Process = p;
        _ = Task.Run(() => RunAsync(toWorker.Reader.AsStream(), fromWorker.Writer.AsStream(), p));
        return p;
    }

    private async Task RunAsync(Stream input, Stream output, FakeProcess p)
    {
        uint gen = 0;
        ulong rec = 0;
        long pushed = 0, finals = 0, frames = 0, recordings = 0;
        var inStream = false;
        uint G() => GenerationOverride != 0 ? GenerationOverride : gen;
        Task Send<T>(NemotronFrameType t, ulong r, T v) => NemotronProtocol.WriteJsonAsync(output, t, G(), r, v, default);
        try
        {
            while (!p.HasExited)
            {
                var f = await NemotronProtocol.ReadAsync(input, default);
                lock (Seen) Seen.Add(f.Type.ToString());
                switch (f.Type)
                {
                    case NemotronFrameType.Hello:
                        gen = f.Generation;
                        await Send(NemotronFrameType.Hello, 0, new NemotronHello(1, "fake"));
                        break;
                    case NemotronFrameType.Init:
                        await Send(NemotronFrameType.Ready, 0, new NemotronReady(50, 1000, 900, 1100, "fake"));
                        break;
                    case NemotronFrameType.Begin:
                        if (FatalOnBegin) { await Send(NemotronFrameType.Error, f.RecordingId, new NemotronWorkerError("begin_failed", "boom", true)); break; }
                        rec = f.RecordingId; pushed = 0; finals = 0; frames = 0; recordings++; inStream = true;
                        await Send(NemotronFrameType.Begun, rec, new NemotronBegun(1234));
                        break;
                    case NemotronFrameType.Audio:
                    {
                        if (ExitOnFirstAudio) { p.Kill(); return; }
                        if (OversizedFrame)
                        {
                            await output.WriteAsync(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 6, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
                            await output.FlushAsync();
                            break;
                        }
                        var (start, samples) = NemotronProtocol.ParseAudio(f.Payload);
                        if (start != pushed) { await Send(NemotronFrameType.Error, rec, new NemotronWorkerError("bad_audio", "gap", true)); break; }
                        pushed += samples.Length;
                        frames++;
                        await Send(NemotronFrameType.Partial, rec, new NemotronPartial(finals + 1, pushed + PartialProcessedOffset, $"r{recordings}-u{finals + 1}-f{frames}"));
                        if (frames % FinalEveryFrames == 0)
                        {
                            await Send(NemotronFrameType.Final, rec, new NemotronFinal(finals + 1, pushed, false, $"r{recordings}-u{finals + 1}。"));
                            finals++;
                        }
                        if (!SkipAck) await Send(NemotronFrameType.Ack, rec, new NemotronAck(pushed + AckPositionOffset, 5000, 1));
                        break;
                    }
                    case NemotronFrameType.Finish:
                        if (frames % FinalEveryFrames != 0)
                        {
                            await Send(NemotronFrameType.Final, rec, new NemotronFinal(finals + 1, pushed, false, $"r{recordings}-u{finals + 1}。"));
                            finals++;
                        }
                        inStream = false;
                        await Send(NemotronFrameType.Ended, rec, new NemotronEnded(pushed, finals, false));
                        if (SendStaleAfterEnded) await Send(NemotronFrameType.Partial, rec, new NemotronPartial(1, pushed, "late"));
                        break;
                    case NemotronFrameType.Abort:
                        if (IgnoreAbort) break;
                        inStream = false;
                        await Send(NemotronFrameType.Ended, rec, new NemotronEnded(pushed, finals, true));
                        break;
                }
            }
            _ = inStream;
        }
        catch (Exception) when (p.HasExited || true)
        {
            // 親が閉じた / 強制終了
        }
        finally
        {
            await output.DisposeAsync();
        }
    }

    internal sealed class FakeProcess(Stream stdin, Stream stdout, Pipe a, Pipe b) : INemotronProcess
    {
        private volatile bool _exited;
        public Stream Stdin => stdin;
        public Stream Stdout => stdout;
        public bool HasExited => _exited;
        public int? ExitCode => _exited ? 0 : null;
        public IReadOnlyList<string> StderrTail => [];
        public bool Killed { get; private set; }

        public void Kill()
        {
            Killed = true;
            _exited = true;
            a.Reader.Complete();
            b.Writer.Complete();
        }

        public void Dispose() { }
    }
}
