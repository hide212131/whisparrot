using System.Collections.Concurrent;
using System.IO.Pipes;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Tests;

/// <summary>
/// エンジンのローカル区間認識（<see cref="LocalSegmentOptions"/>）の親側。同じプロトコルを話す in-process の偽の子で、
/// 準備・要求の監視期限、EOF・部分フレーム・プロトコル不整合・復元不能エラーの回収、要求と応答の対応、子の再利用を確かめる。
/// </summary>
public sealed class WhisperRecognizerSegmentTests : IDisposable
{
    private readonly string _model = Path.Combine(Path.GetTempPath(), "whisparrot-model-" + Guid.NewGuid().ToString("N") + ".bin");

    public WhisperRecognizerSegmentTests() => File.WriteAllBytes(_model, new byte[16]);
    public void Dispose() { try { File.Delete(_model); } catch { } }

    private sealed class FakeProcess(CancellationTokenSource killed, Task body) : IWorkerProcess
    {
        public bool Killed { get; private set; }
        public bool HasExited => body.IsCompleted || Killed;
        public int? ExitCode => HasExited ? (Killed ? -1 : 0) : null;
        public void Kill() { Killed = true; killed.Cancel(); }
        public async Task WaitForExitAsync(CancellationToken ct) => await body.WaitAsync(ct).ConfigureAwait(false);
        public void Dispose() { }
    }

    private sealed class FakeLauncher(Func<WorkerStartInfo, CancellationToken, Task> behavior) : IWorkerLauncher
    {
        public ConcurrentQueue<WorkerStartInfo> Infos { get; } = new();
        public List<FakeProcess> Processes { get; } = [];
        public List<string> Launched => Infos.Select(i => i.Backend).ToList();

        public IWorkerProcess Launch(WorkerStartInfo info)
        {
            Infos.Enqueue(info);
            var cts = new CancellationTokenSource();
            var body = Task.Run(async () =>
            {
                try { await behavior(info, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            });
            var p = new FakeProcess(cts, body);
            lock (Processes) Processes.Add(p);
            return p;
        }
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(WorkerStartInfo info)
    {
        var pipe = new NamedPipeClientStream(".", info.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        await WorkerProtocol.WriteAsync(pipe, FrameType.Hello, Convert.FromHexString(info.Nonce), default);
        return pipe;
    }

    /// <summary>準備済みの区間専用の子: Hello → Ready（準備の内訳つき）→ 要求ごとに <paramref name="onRequest"/>（既定は要求番号を返す応答）。</summary>
    private static Func<WorkerStartInfo, CancellationToken, Task> Worker(
        Func<NamedPipeClientStream, RequestHeader, CancellationToken, Task>? onRequest = null, Action<RequestHeader>? seen = null)
    {
        return async (info, kill) =>
        {
            await using var pipe = await ConnectAsync(info);
            await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Ready,
                new ReadyInfo(info.Backend, info.Backend, "", new() { ["state_init_ms"] = 12, ["factory_ms"] = 34 }), default);
            while (!kill.IsCancellationRequested)
            {
                var (type, body) = await WorkerProtocol.ReadAsync(pipe, kill);
                if (type == FrameType.Shutdown) return;
                var (header, _) = WorkerProtocol.ParseRequest(body);
                seen?.Invoke(header);
                if (onRequest is not null) await onRequest(pipe, header, kill);
                else await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Result, new ResultInfo($"認識{header.RequestId}", info.Backend, header.RequestId), default);
            }
        };
    }

    private WhisperRecognizer Make(FakeLauncher launcher, string[] available, double prepare = 5, double request = 5, string[]? order = null) =>
        new(new WhisperRecognizerOptions(_model, order ?? ["vulkan", "cpu"], new HashSet<string>(available),
            Segment: new LocalSegmentOptions(() => "ja", 2, TimeSpan.FromSeconds(prepare), TimeSpan.FromSeconds(request))), launcher);

    private static RecognitionRequest Req(int samples = 16000) => new(new PcmAudio(new float[samples]));

    // ── 子・状態の再利用と要求の対応 ──

    [Fact]
    public async Task One_child_is_started_with_the_fixed_configuration_and_serves_every_request_with_matching_ids()
    {
        var seen = new ConcurrentQueue<RequestHeader>();
        var ready = new ConcurrentQueue<PerfEvent>();
        var l = new FakeLauncher(Worker(seen: seen.Enqueue));
        var previous = PerfTrace.Sink;
        PerfTrace.Sink = e => { previous?.Invoke(e); if (e.Name == "worker.ready") ready.Enqueue(e); };
        try
        {
            using var r = Make(l, ["cpu"]);
            await r.WarmUpAsync(default);
            var a = await r.RecognizeAsync(Req(), default);
            var b = await r.RecognizeAsync(Req(), default);
            var c = await r.RecognizeAsync(Req(), default);
            Assert.Equal(["認識1", "認識2", "認識3"], [a.Text, b.Text, c.Text]);
            Assert.Equal(["cpu"], l.Launched); // 子の起動（モデル・状態の準備）は一度
            Assert.Equal(new SegmentWorkerConfig("ja", 2), l.Infos.Single().Segment);
            Assert.Equal([1, 2, 3], seen.Select(h => h.RequestId).ToArray());
            Assert.All(seen, h => Assert.Equal(("ja", 2), (h.Language, h.Threads)));
            Assert.Contains(ready, e => e.Fields.TryGetValue("c_state_init_ms", out var v) && v == 12); // 子の準備の内訳が親の記録に載る
        }
        finally { PerfTrace.Sink = previous; }
    }

    [Fact]
    public async Task Recognizing_before_the_child_is_prepared_is_a_fault_and_does_not_start_one()
    {
        var l = new FakeLauncher(Worker());
        using var r = Make(l, ["cpu"]);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(), default));
        Assert.Empty(l.Infos);
    }

    [Fact]
    public async Task A_request_with_a_different_language_is_refused_without_sending_it()
    {
        var seen = new ConcurrentQueue<RequestHeader>();
        var l = new FakeLauncher(Worker(seen: seen.Enqueue));
        using var r = Make(l, ["cpu"]);
        await r.WarmUpAsync(default);
        await Assert.ThrowsAsync<RecognitionException>(() => r.RecognizeAsync(new RecognitionRequest(new PcmAudio(new float[16000]), "en"), default));
        Assert.Empty(seen);
        Assert.Equal("認識1", (await r.RecognizeAsync(Req(), default)).Text); // 子は健在
    }

    // ── 準備（状態の初期化に成功してから Ready）と監視期限 ──

    [Fact]
    public async Task Preparation_fails_when_the_child_cannot_initialize_its_state_and_never_reports_ready()
    {
        var l = new FakeLauncher(async (info, k) =>
        {
            await using var pipe = await ConnectAsync(info);
            await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Error, new ErrorInfo("推論状態を初期化できません", Fatal: true), default);
        });
        using var r = Make(l, ["cpu"]);
        await Assert.ThrowsAsync<RecognitionException>(() => r.WarmUpAsync(default));
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(), default)); // 準備できていない
    }

    [Fact]
    public async Task Preparation_is_bounded_by_the_prepare_limit_and_the_hung_child_is_reclaimed()
    {
        var l = new FakeLauncher(async (info, k) =>
        {
            await using var pipe = await ConnectAsync(info);
            await Task.Delay(Timeout.Infinite, k); // Ready を返さないハング
        });
        using var r = Make(l, ["cpu"], prepare: 0.4);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<RecognitionException>(() => r.WarmUpAsync(default));
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.3, 4);
        Assert.True(l.Processes.Single().Killed);
    }

    [Fact]
    public async Task Gpu_failure_during_preparation_switches_to_cpu_within_the_same_prepare_limit()
    {
        var l = new FakeLauncher(async (info, k) =>
        {
            if (info.Backend == "vulkan")
            {
                await using var pipe = await ConnectAsync(info);
                await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Error, new ErrorInfo("GPU で状態を作れません", Fatal: true), default);
                return;
            }
            await Worker()(info, k);
        });
        using var r = Make(l, ["cpu", "vulkan"], prepare: 5);
        await r.WarmUpAsync(default);
        Assert.Equal(["vulkan", "cpu"], l.Launched);
        Assert.Equal("認識1", (await r.RecognizeAsync(Req(), default)).Text);
        Assert.Equal("cpu", r.LastBackend);
        await r.WarmUpAsync(default); // 以後 GPU は再試行しない
        Assert.Equal(["vulkan", "cpu"], l.Launched);
    }

    [Fact]
    public async Task A_gpu_attempt_that_hangs_uses_up_the_prepare_limit_and_no_cpu_attempt_follows()
    {
        var l = new FakeLauncher(async (info, k) =>
        {
            await using var pipe = await ConnectAsync(info);
            await Task.Delay(Timeout.Infinite, k);
        });
        using var r = Make(l, ["cpu", "vulkan"], prepare: 0.4);
        await Assert.ThrowsAsync<RecognitionException>(() => r.WarmUpAsync(default));
        Assert.Equal(["vulkan"], l.Launched); // 30 秒（ここでは 0.4 秒）は GPU → CPU の切替を含む一つの枠
    }

    [Fact]
    public async Task Cancelling_the_preparation_reclaims_the_child_and_surfaces_cancellation()
    {
        var l = new FakeLauncher(async (info, k) =>
        {
            await using var pipe = await ConnectAsync(info);
            await Task.Delay(Timeout.Infinite, k);
        });
        using var r = Make(l, ["cpu"]);
        using var cts = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.WarmUpAsync(cts.Token));
        Assert.True(l.Processes.Single().Killed);
    }

    // ── 要求の監視期限と回収（子が実際に消える）──

    [Fact]
    public async Task A_hung_request_is_a_fault_after_the_request_limit_and_only_that_child_is_reclaimed()
    {
        var hang = true;
        var l = new FakeLauncher(Worker(async (pipe, h, k) =>
        {
            if (hang) await Task.Delay(Timeout.Infinite, k);
            await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Result, new ResultInfo("復旧", "cpu", h.RequestId), default);
        }));
        using var r = Make(l, ["cpu"], request: 0.4);
        await r.WarmUpAsync(default);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(), default));
        Assert.True(l.Processes[0].Killed);
        hang = false;
        await r.WarmUpAsync(default); // 再準備: 新しい子
        Assert.Equal(["cpu", "cpu"], l.Launched);
        Assert.False(l.Processes[1].Killed);
        Assert.Equal("復旧", (await r.RecognizeAsync(Req(), default)).Text);
    }

    [Fact]
    public async Task The_request_limit_starts_after_the_exclusive_slot_is_acquired_not_while_waiting_for_it()
    {
        var l = new FakeLauncher(Worker(async (pipe, h, k) =>
        {
            await Task.Delay(400, k);
            await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Result, new ResultInfo($"結果{h.RequestId}", "cpu", h.RequestId), default);
        }));
        using var r = Make(l, ["cpu"], request: 0.6); // 各要求は 0.4 秒、二件目は枠待ち 0.4 + 処理 0.4 = 0.8 > 0.6
        await r.WarmUpAsync(default);
        var first = r.RecognizeAsync(Req(), default);
        var second = r.RecognizeAsync(Req(), default);
        Assert.Equal("結果1", (await first).Text);
        Assert.Equal("結果2", (await second).Text);
        Assert.Single(l.Infos);
    }

    [Fact]
    public async Task EndOfStream_during_a_request_is_a_fault()
    {
        var l = new FakeLauncher(Worker(async (pipe, h, k) => { await pipe.DisposeAsync(); }));
        using var r = Make(l, ["cpu"]);
        await r.WarmUpAsync(default);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(), default));
        Assert.True(l.Processes[0].Killed);
    }

    [Fact]
    public async Task A_partial_frame_that_never_completes_is_a_fault_at_the_request_limit()
    {
        var l = new FakeLauncher(Worker(async (pipe, h, k) =>
        {
            await pipe.WriteAsync(new byte[] { 9, 0, 0 }, k); // ヘッダーの途中で止まる
            await Task.Delay(Timeout.Infinite, k);
        }));
        using var r = Make(l, ["cpu"], request: 0.4);
        await r.WarmUpAsync(default);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(), default));
        Assert.True(l.Processes[0].Killed);
    }

    [Fact]
    public async Task A_response_that_does_not_match_the_request_is_a_protocol_fault()
    {
        var l = new FakeLauncher(Worker(async (pipe, h, k) =>
            await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Result, new ResultInfo("別の要求の結果", "cpu", h.RequestId + 100), default)));
        using var r = Make(l, ["cpu"]);
        await r.WarmUpAsync(default);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(), default));
        Assert.True(l.Processes[0].Killed);
    }

    [Fact]
    public async Task An_unexpected_frame_type_is_a_protocol_fault()
    {
        var l = new FakeLauncher(Worker(async (pipe, h, k) => await WorkerProtocol.WriteAsync(pipe, FrameType.Hello, new byte[16], k)));
        using var r = Make(l, ["cpu"]);
        await r.WarmUpAsync(default);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(), default));
        Assert.True(l.Processes[0].Killed);
    }

    [Fact]
    public async Task A_fatal_error_reclaims_the_child_but_a_recoverable_error_keeps_it()
    {
        var n = 0;
        var l = new FakeLauncher(Worker(async (pipe, h, k) =>
        {
            n++;
            if (n == 1) await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Error, new ErrorInfo("認識に失敗しました", RequestId: h.RequestId), default);
            else if (n == 2) await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Result, new ResultInfo("続き", "cpu", h.RequestId), default);
            else await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Error, new ErrorInfo("状態を復元できません", Fatal: true, RequestId: h.RequestId), default);
        }));
        using var r = Make(l, ["cpu"]);
        await r.WarmUpAsync(default);
        var ex = await Assert.ThrowsAsync<RecognitionException>(() => r.RecognizeAsync(Req(), default));
        Assert.IsNotType<RecognitionFaultException>(ex);
        Assert.False(l.Processes[0].Killed);                                  // 復元済みなので子は続く
        Assert.Equal("続き", (await r.RecognizeAsync(Req(), default)).Text);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(), default));
        Assert.True(l.Processes[0].Killed);                                   // 復元不能: 回収
        Assert.Single(l.Infos);                                                // 認識側は勝手に作り直さない
    }

    [Fact]
    public async Task Cancelling_a_request_kills_the_child_and_is_not_a_fault()
    {
        var l = new FakeLauncher(Worker(async (pipe, h, k) => await Task.Delay(Timeout.Infinite, k)));
        using var r = Make(l, ["cpu"]);
        await r.WarmUpAsync(default);
        using var cts = new CancellationTokenSource(200);
        var ex = await Record.ExceptionAsync(() => r.RecognizeAsync(Req(), cts.Token));
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.True(l.Processes[0].Killed);
    }

    [Fact]
    public async Task Releasing_the_worker_kills_the_child_and_recognizing_afterwards_needs_a_new_preparation()
    {
        var l = new FakeLauncher(Worker());
        using var r = Make(l, ["cpu"]);
        await r.WarmUpAsync(default);
        await r.ReleaseWorkerAsync(TimeSpan.FromSeconds(1));
        Assert.True(l.Processes[0].Killed);
        await Assert.ThrowsAsync<RecognitionFaultException>(() => r.RecognizeAsync(Req(), default));
    }
}
