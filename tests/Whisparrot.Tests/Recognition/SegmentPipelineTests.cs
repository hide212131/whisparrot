using System.Collections.Concurrent;
using System.IO.Pipes;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Tests.Recognition;

/// <summary>
/// 親（<see cref="WhisperRecognizer"/> の区間専用の動作）と子の本体（<see cref="SegmentWorkerLoop"/>）を実パイプでつなぐ。ネイティブだけを偽の認識器にして、
/// 「Ready は状態の初期化に成功してから」「子・モデル・状態は一セッションで一度」「要求と応答の対応」「復元不能は回収」を、プロトコルの両端で確かめる。
/// </summary>
public sealed class SegmentPipelineTests : IDisposable
{
    private readonly string _model = Path.Combine(Path.GetTempPath(), "whisparrot-model-" + Guid.NewGuid().ToString("N") + ".bin");

    public SegmentPipelineTests() => File.WriteAllBytes(_model, new byte[16]);
    public void Dispose() { try { File.Delete(_model); } catch { } }

    private sealed class Proc(CancellationTokenSource killed, Task body) : IWorkerProcess
    {
        public bool Killed { get; private set; }
        public bool HasExited => body.IsCompleted || Killed;
        public int? ExitCode => HasExited ? 0 : null;
        public void Kill() { Killed = true; killed.Cancel(); }
        public async Task WaitForExitAsync(CancellationToken ct) => await body.WaitAsync(ct).ConfigureAwait(false);
        public void Dispose() { }
    }

    private sealed class FakeProcessor : ISegmentProcessor
    {
        public int Inits, Resets, Runs;
        public Func<int, float[], SegmentRun>? OnRun { get; init; }
        public Exception? InitError { get; init; }
        public Exception? ResetError { get; init; }
        public TimeSpan InitState() { if (InitError is not null) throw InitError; Inits++; return TimeSpan.FromMilliseconds(15); }
        public TimeSpan ResetState() { Resets++; if (ResetError is not null) throw ResetError; return TimeSpan.FromMilliseconds(15); }
        public Task<SegmentRun> RunAsync(float[] samples)
        {
            Runs++;
            try { return Task.FromResult(OnRun?.Invoke(Runs, samples) ?? new SegmentRun($"文{(int)samples[0]}", TimeSpan.Zero, TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(100), 40)); }
            catch (Exception ex) { return Task.FromException<SegmentRun>(ex); }
        }
        public void Dispose() { }
    }

    private sealed class Launcher(FakeProcessor processor, int threads = 2) : IWorkerLauncher
    {
        public int Launches;
        public List<Proc> Procs { get; } = [];
        public ConcurrentQueue<int> ExitCodes { get; } = new();

        public IWorkerProcess Launch(WorkerStartInfo info)
        {
            Interlocked.Increment(ref Launches);
            var cts = new CancellationTokenSource();
            var body = Task.Run(async () =>
            {
                try
                {
                    var pipe = new NamedPipeClientStream(".", info.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                    await using (pipe)
                    {
                        await pipe.ConnectAsync(5000, cts.Token);
                        await WorkerProtocol.WriteAsync(pipe, FrameType.Hello, Convert.FromHexString(info.Nonce), default);
                        using var engine = new SegmentEngine(processor);
                        ExitCodes.Enqueue(await SegmentWorkerLoop.RunAsync(pipe, engine, info.Segment!, st => new ReadyInfo(info.Backend, info.Backend, "", new() { ["state_init_ms"] = (long)st.TotalMilliseconds })).WaitAsync(cts.Token));
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            });
            var p = new Proc(cts, body);
            lock (Procs) Procs.Add(p);
            return p;
        }
    }

    private WhisperRecognizer Make(Launcher l) =>
        new(new WhisperRecognizerOptions(_model, ["cpu"], new HashSet<string> { "cpu" },
            Segment: new LocalSegmentOptions(() => "ja", 2, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5))), l);

    private static RecognitionRequest Req(float v, string lang = "ja") { var a = new float[16000]; Array.Fill(a, v); return new(new PcmAudio(a), lang); }

    [Fact]
    public async Task One_child_and_one_state_serve_the_whole_session_in_order_A_B_A()
    {
        var p = new FakeProcessor();
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        Assert.Equal(1, p.Inits); // Ready の前に状態の初期化が済んでいる
        Assert.Equal("文1", (await r.RecognizeAsync(Req(1), default)).Text);
        Assert.Equal("文2", (await r.RecognizeAsync(Req(2), default)).Text);
        Assert.Equal("文1", (await r.RecognizeAsync(Req(1), default)).Text);
        Assert.Equal((1, 1, 0, 3), (l.Launches, p.Inits, p.Resets, p.Runs)); // 子・状態の作成は一度、要求ごとの作り直しなし
    }

    [Fact]
    public async Task Ready_is_never_sent_when_the_state_cannot_be_initialized()
    {
        var p = new FakeProcessor { InitError = new InvalidOperationException("whisper_init_state failed") };
        var l = new Launcher(p);
        using var r = Make(l);
        await Assert.ThrowsAsync<RecognitionException>(() => r.WarmUpAsync(default));
        Assert.Equal(0, p.Runs);
        await Wait.UntilAsync(() => l.ExitCodes.Contains(3), "child exits with the state-init failure code");
    }

    [Fact]
    public async Task A_temperature_fallback_request_is_followed_by_one_reset_and_the_next_result_is_unaffected()
    {
        var p = new FakeProcessor { OnRun = (n, s) => new SegmentRun($"文{(int)s[0]}", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 900, RandomSamplingPossible: n == 2) };
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        await r.RecognizeAsync(Req(1), default);
        await r.RecognizeAsync(Req(2), default);
        await r.RecognizeAsync(Req(1), default);
        Assert.Equal((1, 1, 1), (l.Launches, p.Inits, p.Resets));
    }

    [Fact]
    public async Task A_request_with_a_different_configuration_is_refused_and_the_child_keeps_running()
    {
        var p = new FakeProcessor();
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        await Assert.ThrowsAsync<RecognitionException>(() => r.RecognizeAsync(Req(1, "en"), default)); // 親で止まる
        Assert.Equal(0, p.Runs);
        Assert.Equal("文3", (await r.RecognizeAsync(Req(3), default)).Text);
    }

    [Fact]
    public async Task A_native_error_that_can_be_recovered_fails_that_segment_only()
    {
        var p = new FakeProcessor { OnRun = (n, s) => n == 1 ? throw new InvalidOperationException("native -6") : new SegmentRun("続き", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 10) };
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        var ex = await Assert.ThrowsAsync<RecognitionException>(() => r.RecognizeAsync(Req(1), default));
        Assert.IsNotType<RecognitionFaultException>(ex);
        Assert.Equal(1, p.Resets); // 壊れた状態は再利用しない
        Assert.Equal("続き", (await r.RecognizeAsync(Req(2), default)).Text);
        Assert.Equal(1, l.Launches);
    }

    [Fact]
    public async Task An_unrecoverable_native_error_reclaims_the_child_through_the_fault_path()
    {
        var p = new FakeProcessor { OnRun = (_, _) => throw new InvalidOperationException("native"), ResetError = new InvalidOperationException("reset failed") };
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(1), default));
        Assert.True(l.Procs[0].Killed);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(1), default)); // 準備し直すまで受けない
        Assert.Equal(1, l.Launches);
    }

    [Fact]
    public async Task Reprepare_after_a_fault_starts_a_new_child_with_a_new_state()
    {
        var p = new FakeProcessor { OnRun = (_, _) => new SegmentRun("復旧", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 10) };
        var l = new Launcher(p);
        using var r = Make(l);
        await r.WarmUpAsync(default);
        await r.ReleaseWorkerAsync(TimeSpan.FromSeconds(1));
        Assert.True(l.Procs[0].Killed);
        await r.WarmUpAsync(default);
        Assert.Equal((2, 2), (l.Launches, p.Inits));
        Assert.Equal("復旧", (await r.RecognizeAsync(Req(1), default)).Text);
    }
}
