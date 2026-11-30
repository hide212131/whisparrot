using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Whisparrot.Core;

namespace Whisparrot.Infrastructure.Recognition;

public sealed record WhisperRecognizerOptions(
    string ModelPath,
    /// <summary>試行順。実際に使えるのは native が埋め込まれているものだけ。最後は常に cpu。</summary>
    IReadOnlyList<string> BackendOrder,
    IReadOnlySet<string> AvailableBackends,
    /// <summary>モデルの想定サイズ。T09 までは存在とサイズの確認だけ（ハッシュ照合は T09）。0 なら確認しない。</summary>
    long ExpectedModelBytes = 0,
    TimeSpan? StartupTimeout = null,
    TimeSpan? RecognizeTimeout = null,
    /// <summary>設定のモデル選択に追従する解決口（T09）。指定時は <see cref="ModelPath"/> / <see cref="ExpectedModelBytes"/> より優先。</summary>
    Func<ModelTarget>? ModelResolver = null,
    /// <summary>指定するとエンジンのローカル区間認識専用の動作になる（<see cref="LocalSegmentOptions"/>）。常駐の一括認識・ファイル入力は指定しない。</summary>
    LocalSegmentOptions? Segment = null);

/// <summary>
/// エンジンのローカル区間認識（設計: 実時間性能）。子は言語・スレッド数を固定してモデル・推論状態を準備し、準備済み構成に一致する要求だけを受ける。
/// 認識は準備（<see cref="WhisperRecognizer.WarmUpAsync"/>）の後にだけ受け付け、子の再起動と GPU→CPU の切り替えは呼び出し側（セッション）が準備し直して行う。
/// 監視期限はハング検出のための回収基準であり、区間の結果期限（区間確定から 24 秒）とは別。
/// </summary>
/// <param name="Language">認識言語。録音開始時（準備の時点）に取得して固定する。</param>
/// <param name="Threads">0 なら論理コア数から決める（一括認識と同じ式）。</param>
/// <param name="PrepareLimit">準備（最初の起動着手から Ready まで。GPU→CPU の切替を含む）。既定 30 秒。</param>
/// <param name="RequestLimit">要求（排他枠取得と Ready の後、送信開始から応答検証完了まで）。既定 30 秒。</param>
/// <param name="IntervalSeconds">区間長（秒）。指定すると、子の音声コンテキストを区間の実長に合わせて短縮する（<see cref="SegmentAudioContext"/>）。録音開始時（準備の時点）に取得して固定する。null なら短縮しない。</param>
public sealed record LocalSegmentOptions(Func<string> Language, int Threads = 0, TimeSpan? PrepareLimit = null, TimeSpan? RequestLimit = null, Func<int>? IntervalSeconds = null)
{
    public static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(30);
}

/// <summary>認識に使うモデル。<paramref name="NotReadyReason"/> が null でなければ録音を始めない（検証済みのファイルだけが認識に渡る）。</summary>
public sealed record ModelTarget(string Path, string? NotReadyReason);

/// <summary>
/// 親側の認識。認識は必ず子プロセス（同じ exe の worker）で行い、PCM は親が保持する。
/// GPU 子の初期化失敗・異常終了・プロトコル不正は、子を変えて CPU で一度だけ再試行する。
/// 取消（<see cref="CancellationToken"/>）は子の終了で実現し、孤児を残さない。
/// </summary>
public sealed class WhisperRecognizer : IWarmableRecognizer
{
    /// <summary>ggml-small.bin（Hugging Face ggerganov/whisper.cpp）のバイト数。</summary>
    public const long SmallModelBytes = 487_601_967;

    private readonly WhisperRecognizerOptions _options;
    private readonly IWorkerLauncher _launcher;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _disabledBackends = [];
    private Worker? _worker;
    private bool _disposed;
    private int _workerSeq;
    private int _requestSeq;

    public WhisperRecognizer(WhisperRecognizerOptions options) : this(options, new ProcessWorkerLauncher()) { }

    internal WhisperRecognizer(WhisperRecognizerOptions options, IWorkerLauncher launcher)
    {
        _options = options;
        _launcher = launcher;
    }

    /// <summary>直近の認識子が報告した実行方式（未実行なら null）。</summary>
    public string? LastBackend { get; private set; }

    /// <summary>直近の認識子が報告した診断（ロードしたライブラリ名と whisper.cpp ログの末尾）。</summary>
    public string? LastWorkerDetail { get; private set; }

    /// <summary>子が読み込んでいるモデルのパス（なければ null）。取得の置き換え可否の判定に使う。</summary>
    public string? LoadedModelPath => _worker?.ModelPath;

    /// <summary>
    /// 待機中の子を終了する（モデル切替時にメモリを解放する）。認識中なら何もしない
    /// （次の認識で、モデルが変わっていれば子を作り直す）。
    /// </summary>
    public void ReleaseIdleWorker()
    {
        if (!_gate.Wait(0)) return;
        try { KillWorker(); } finally { _gate.Release(); }
    }

    /// <summary>
    /// 待機中でも使用中でも子を回収する（セッション終了・取消・切断・終了用）。使用中の認識は取消で子ごと終わるはずなので、
    /// <paramref name="wait"/> の間だけゲートを待ち、それでも解放されなければ待たずに子を終了する（その認識は失敗として返る）。
    /// </summary>
    public async Task ReleaseWorkerAsync(TimeSpan wait)
    {
        if (await _gate.WaitAsync(wait).ConfigureAwait(false))
        {
            try { KillWorker(); } finally { _gate.Release(); }
        }
        else KillWorker();
    }

    /// <summary>
    /// 子の起動とモデルの読み込みを先に済ませる。起動・読み込みの失敗は <see cref="RecognitionException"/>。
    /// GPU の失敗は認識と同じく CPU へ切り替え、最後の方式でも起動できなかったときだけ失敗にする。
    /// </summary>
    public async Task WarmUpAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var modelPath = ResolveModelPath();
            var plan = BuildPlan();
            var segment = ResolveSegmentConfig();
            // 区間専用の準備は、最初の起動着手から Ready まで（GPU→CPU の切り替えを含む）を一つの監視期限で見る。
            using var limit = _options.Segment is { } so ? new CancellationTokenSource(so.PrepareLimit ?? LocalSegmentOptions.DefaultLimit) : null;
            using var linked = limit is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            var token = linked?.Token ?? ct;
            for (var i = 0; i < plan.Count; i++)
            {
                try
                {
                    await EnsureWorkerAsync(plan[i], modelPath, segment, token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    KillWorker();
                    throw;
                }
                catch (Exception ex)
                {
                    KillWorker();
                    var timedOut = limit?.IsCancellationRequested == true;
                    if (plan[i] != "cpu") _disabledBackends.Add(plan[i]);
                    if (timedOut) PerfTrace.Emit("worker.prepare_timeout");
                    if (i == plan.Count - 1 || timedOut)
                        throw timedOut ? new RecognitionException("認識子の準備が監視期限を超えました", ex)
                            : ex as RecognitionException ?? new RecognitionException($"認識子を準備できませんでした（{plan[i]}）: {ex.Message}", ex);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private SegmentWorkerConfig? ResolveSegmentConfig() =>
        _options.Segment is { } so
            ? new SegmentWorkerConfig(so.Language(), so.Threads > 0 ? so.Threads : Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1)),
                so.IntervalSeconds is { } interval ? SegmentAudioContext.ForInterval(interval()) : 0)
            : null;

    private string ResolveModelPath() =>
        _options.ModelResolver?.Invoke() is { } target
            ? (target.NotReadyReason is null ? target.Path : throw new RecognitionException(target.NotReadyReason))
            : _options.ModelPath;

    public string? CheckReady()
    {
        if (_options.ModelResolver is { } resolve) return resolve().NotReadyReason;
        var path = _options.ModelPath;
        if (!File.Exists(path)) return $"モデルがありません: {path}";
        var len = new FileInfo(path).Length;
        if (_options.ExpectedModelBytes > 0 && len != _options.ExpectedModelBytes)
            return $"モデルのサイズが想定と違います（{len} bytes）";
        return null;
    }

    public Task<RecognitionResult> RecognizeAsync(RecognitionRequest request, CancellationToken ct) =>
        _options.Segment is null ? RecognizeBatchAsync(request, ct) : RecognizeSegmentAsync(request, ct);

    private async Task<RecognitionResult> RecognizeBatchAsync(RecognitionRequest request, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var modelPath = ResolveModelPath();
            var plan = BuildPlan();
            for (var i = 0; i < plan.Count; i++)
            {
                var backend = plan[i];
                try
                {
                    var result = await RunOnceAsync(backend, modelPath, request, ct).ConfigureAwait(false);
                    LastBackend = result.Backend;
                    LastWorkerDetail = _worker is { } w ? $"library={w.Ready.Library} log={w.Ready.Detail}" : null;
                    return result;
                }
                catch (OperationCanceledException)
                {
                    KillWorker(); // 取消: ネイティブ処理は中断できないので子ごと終了する
                    throw;
                }
                catch (Exception ex)
                {
                    KillWorker();
                    var isLast = i == plan.Count - 1;
                    if (backend != "cpu") _disabledBackends.Add(backend); // このプロセスの間は GPU を再試行しない
                    if (isLast) throw ex as RecognitionException ?? new RecognitionException($"認識に失敗しました（{backend}）: {ex.Message}", ex);
                    // 親が持つ同じ PCM を、子を変えて CPU で一度だけ再試行する。
                }
            }
            throw new RecognitionException("認識方式がありません");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 区間専用の要求。準備済みの子へ一要求一応答で送り、再起動や CPU 再試行はしない（呼び出し側が準備し直す）。
    /// 監視期限・EOF・プロトコル不整合・復元不能なエラーは子を回収して <see cref="RecognitionFaultException"/>。呼び出しの取消は子を終了して取消例外。
    /// 結果期限（区間確定から）は呼び出し側の論理終端であり、ここには渡らない。
    /// </summary>
    private async Task<RecognitionResult> RecognizeSegmentAsync(RecognitionRequest request, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var worker = _worker;
            if (worker?.Segment is not { } config || worker.Process.HasExited)
            {
                KillWorker(worker);
                throw new RecognitionFaultException("認識子が準備されていません");
            }
            if (request.Language != config.Language) throw new RecognitionException("準備済みの言語と一致しない要求です");

            var requestId = Interlocked.Increment(ref _requestSeq);
            // 要求の監視期限: 排他枠の取得と Ready の後、要求の組み立て・送信を始める時点から、応答の読み取りと検証の完了まで。
            using var monitor = new CancellationTokenSource(_options.Segment!.RequestLimit ?? LocalSegmentOptions.DefaultLimit);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, monitor.Token);
            using var reg = linked.Token.Register(worker.Process.Kill); // 取消・監視期限はこの子だけを終了する
            var started = Stopwatch.GetTimestamp();
            try
            {
                var payload = WorkerProtocol.BuildRequest(new RequestHeader(config.Language, config.Threads, request.Pcm.Samples.Length, requestId), request.Pcm.Samples);
                PerfTrace.Emit("request.send", worker.Id, new() { ["request"] = requestId, ["samples"] = request.Pcm.Samples.Length, ["bytes"] = payload.Length, ["audio_ctx"] = config.AudioContext });
                await WorkerProtocol.WriteAsync(worker.Pipe, FrameType.Request, payload, linked.Token).ConfigureAwait(false);
                var (type, body) = await WorkerProtocol.ReadAsync(worker.Pipe, linked.Token).ConfigureAwait(false);
                switch (type)
                {
                    case FrameType.Result:
                    {
                        var info = WorkerProtocol.ParseJson<ResultInfo>(body);
                        if (info.RequestId != requestId) throw new InvalidDataException("応答が要求と対応しません");
                        var fields = new Dictionary<string, long> { ["request"] = requestId, ["rtt_ms"] = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, ["chars"] = info.Text.Length };
                        foreach (var (k, v) in info.Timings ?? []) fields["c_" + k] = v;
                        PerfTrace.Emit("response.recv", worker.Id, fields);
                        LastBackend = info.Backend;
                        LastWorkerDetail = $"library={worker.Ready.Library} log={worker.Ready.Detail}";
                        return ToResult(info);
                    }
                    case FrameType.Error:
                    {
                        var info = WorkerProtocol.ParseJson<ErrorInfo>(body);
                        if (info.RequestId != requestId) throw new InvalidDataException("応答が要求と対応しません");
                        PerfTrace.Emit("response.error", worker.Id, new() { ["request"] = requestId, ["fatal"] = info.Fatal ? 1 : 0 });
                        if (info.Fatal) throw new RecognitionFaultException(info.Message);
                        throw new RecognitionException(info.Message); // 子の状態は復元済み。次の要求を受けられる
                    }
                    default:
                        throw new InvalidDataException($"想定外のフレーム: {type}");
                }
            }
            catch (RecognitionFaultException)
            {
                KillWorker(worker);
                throw;
            }
            catch (RecognitionException)
            {
                throw;
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                KillWorker(worker);
                throw new OperationCanceledException(ct);
            }
            catch (Exception ex)
            {
                KillWorker(worker);
                var timedOut = monitor.IsCancellationRequested;
                PerfTrace.Emit(timedOut ? "worker.fault.request_timeout" : "worker.fault.io", worker.Id);
                throw new RecognitionFaultException(timedOut ? "認識子の応答が監視期限を超えました" : $"認識子との通信に失敗しました: {ex.GetType().Name}", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<string> BuildPlan()
    {
        var plan = new List<string>();
        foreach (var b in _options.BackendOrder)
        {
            if (b == "cpu") continue;
            if (_options.AvailableBackends.Contains(b) && !_disabledBackends.Contains(b) && !plan.Contains(b)) plan.Add(b);
        }
        // GPU は最初の一つだけ試し、その後に CPU（再試行は一度だけ）。
        if (plan.Count > 1) plan.RemoveRange(1, plan.Count - 1);
        plan.Add("cpu");
        return plan;
    }

    private async Task<RecognitionResult> RunOnceAsync(string backend, string modelPath, RecognitionRequest request, CancellationToken ct)
    {
        var worker = await EnsureWorkerAsync(backend, modelPath, null, ct).ConfigureAwait(false);

        var threads = Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1));
        var payload = WorkerProtocol.BuildRequest(new RequestHeader(request.Language, threads, request.Pcm.Samples.Length), request.Pcm.Samples);
        using var timeout = new CancellationTokenSource(_options.RecognizeTimeout ?? TimeSpan.FromMinutes(5));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        // 取消されたら子を終了する。ReadAsync が EOF/例外で抜ける前に OperationCanceledException に揃える。
        using var reg = linked.Token.Register(worker.Process.Kill);
        try
        {
            await WorkerProtocol.WriteAsync(worker.Pipe, FrameType.Request, payload, linked.Token).ConfigureAwait(false);
            var (type, body) = await WorkerProtocol.ReadAsync(worker.Pipe, linked.Token).ConfigureAwait(false);
            return type switch
            {
                FrameType.Result => ToResult(WorkerProtocol.ParseJson<ResultInfo>(body)),
                FrameType.Error => throw new RecognitionException(WorkerProtocol.ParseJson<ErrorInfo>(body).Message),
                _ => throw new InvalidDataException($"想定外のフレーム: {type}"),
            };
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception) when (timeout.IsCancellationRequested)
        {
            throw new RecognitionException("認識がタイムアウトしました");
        }
    }

    /// <summary>方式・モデルが同じ生きた子があれば再利用し、なければ作り直す（呼び出し側がゲートを持つ）。</summary>
    private async Task<Worker> EnsureWorkerAsync(string backend, string modelPath, SegmentWorkerConfig? segment, CancellationToken ct)
    {
        var worker = _worker;
        if (worker is null || worker.Backend != backend || worker.ModelPath != modelPath || worker.Segment != segment || worker.Process.HasExited)
        {
            KillWorker();
            worker = await StartWorkerAsync(backend, modelPath, segment, ct).ConfigureAwait(false);
            if (_disposed)
            {
                worker.Dispose(); // 起動の途中で破棄された: 取り残さない
                throw new ObjectDisposedException(nameof(WhisperRecognizer));
            }
            _worker = worker;
        }
        return worker;
    }

    private static RecognitionResult ToResult(ResultInfo r) => new(r.Text, r.Backend);

    private static NamedPipeServerStream CreatePipe(string pipeName)
    {
        if (!OperatingSystem.IsWindows())
            return new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous); // 開発・テスト用（Windows 以外は ACL なし）
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }

    private async Task<Worker> StartWorkerAsync(string backend, string modelPath, SegmentWorkerConfig? segment, CancellationToken ct)
    {
        // macOS の名前付きパイプは Unix ドメインソケット（パスが長いと作れない）なので、Windows 以外は短い名前にする。
        var pipeName = OperatingSystem.IsWindows() ? "whisparrot-" + Guid.NewGuid().ToString("N") : "wp" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        var nonceBytes = RandomNumberGenerator.GetBytes(16);
        var pipe = CreatePipe(pipeName);
        var workerId = Interlocked.Increment(ref _workerSeq);
        var launchStart = Stopwatch.GetTimestamp();
        IWorkerProcess? process = null;
        try
        {
            PerfTrace.Emit("worker.launch", workerId, new() { ["segment"] = segment is null ? 0 : 1 });
            process = _launcher.Launch(new WorkerStartInfo(backend, pipeName, Convert.ToHexString(nonceBytes), modelPath, segment));
            var startup = _options.StartupTimeout ?? TimeSpan.FromSeconds(120);
            using var timeout = new CancellationTokenSource(startup);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            // 子が接続前に死んだ場合に待ち続けない。
            using var exitWatch = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            var exited = process.WaitForExitAsync(exitWatch.Token).ContinueWith(_ => { if (!exitWatch.IsCancellationRequested) linked.Cancel(); }, TaskScheduler.Default);
            try
            {
                await pipe.WaitForConnectionAsync(linked.Token).ConfigureAwait(false);
                var (type, body) = await WorkerProtocol.ReadAsync(pipe, linked.Token).ConfigureAwait(false);
                if (type != FrameType.Hello || !CryptographicOperations.FixedTimeEquals(body, nonceBytes))
                    throw new InvalidDataException("認識子の nonce が一致しません");
                PerfTrace.Emit("worker.hello", workerId, new() { ["since_launch_ms"] = (long)Stopwatch.GetElapsedTime(launchStart).TotalMilliseconds });
                var (rtype, rbody) = await WorkerProtocol.ReadAsync(pipe, linked.Token).ConfigureAwait(false);
                if (rtype == FrameType.Error) throw new RecognitionException(WorkerProtocol.ParseJson<ErrorInfo>(rbody).Message);
                if (rtype != FrameType.Ready) throw new InvalidDataException($"想定外のフレーム: {rtype}");
                var ready = WorkerProtocol.ParseJson<ReadyInfo>(rbody);
                exitWatch.Cancel();
                var fields = new Dictionary<string, long> { ["since_launch_ms"] = (long)Stopwatch.GetElapsedTime(launchStart).TotalMilliseconds };
                foreach (var (k, v) in ready.Timings ?? []) fields["c_" + k] = v;
                PerfTrace.Emit("worker.ready", workerId, fields);
                return new Worker(workerId, backend, modelPath, segment, process, pipe, ready);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new RecognitionException(timeout.IsCancellationRequested ? "認識子の起動がタイムアウトしました" : $"認識子が起動できませんでした（終了コード {process.ExitCode}）");
            }
            catch (EndOfStreamException)
            {
                throw new RecognitionException($"認識子が異常終了しました（終了コード {process.ExitCode}）");
            }
            finally
            {
                exitWatch.Cancel();
                try { await exited.ConfigureAwait(false); } catch { }
            }
        }
        catch
        {
            try { process?.Kill(); } catch { }
            process?.Dispose();
            pipe.Dispose();
            throw;
        }
    }

    private void KillWorker()
    {
        Interlocked.Exchange(ref _worker, null)?.Dispose();
    }

    /// <summary>対象の子だけを回収する。現在の子がすでに別の子に替わっていても、その子を巻き込まない。</summary>
    private void KillWorker(Worker? target)
    {
        if (target is null) return;
        Interlocked.CompareExchange(ref _worker, null, target);
        target.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        KillWorker();
    }

    private sealed class Worker(int id, string backend, string modelPath, SegmentWorkerConfig? segment, IWorkerProcess process, NamedPipeServerStream pipe, ReadyInfo ready) : IDisposable
    {
        public int Id { get; } = id;
        public SegmentWorkerConfig? Segment { get; } = segment;
        public string Backend { get; } = backend;
        public string ModelPath { get; } = modelPath;
        public IWorkerProcess Process { get; } = process;
        public NamedPipeServerStream Pipe { get; } = pipe;
        public ReadyInfo Ready { get; } = ready;

        public void Dispose()
        {
            try { Process.Kill(); } catch { }
            Pipe.Dispose();
            Process.Dispose();
        }
    }
}
