using System.Diagnostics;
using System.Threading.Channels;
using Whisparrot.Core;

namespace Whisparrot.Infrastructure.Haas;

/// <summary>
/// 単体モードの Haas 連続認識（設計 §3・§4・§7）。モデルを保持するワーカーをトレイの寿命まで 1 個だけ保ち、トレイ起動・設定変更・モデル取得完了で
/// 先行準備する。録音側の起動要求（<see cref="EnsureReadyAsync"/>）は進行中の準備に合流する。
/// <para>
/// Haas は一括認識器: 録音の PCM を親で区間に分け（<see cref="HaasSegmenter"/>）、閉じた区間ごとに一度だけデコードして確定原文
/// （<see cref="ContinuousFinal"/>）を返す。暫定文は出さない。確定原文は既存の連続認識経路（整文 → 順序付き投入 → 回収台帳）へ流れる。
/// </para>
/// <para>
/// 準備中（ランタイムの検証・展開、モデルの検証、起動、ウォームアップ）と使用不能（ランタイム・モデルなし／破損、取得中、障害）は別に判定する。
/// 障害（準備の失敗・録音中の EOF・無応答）では、背景で一度だけ再起動し、続けて失敗したら <see cref="ContinuousState.Unusable"/> にして設定・診断へ案内する。
/// 使用不能の回は呼び出し側（<c>SettingsRecognizer</c>）がその回だけ Whisper へ切り替える。録音開始後は同一録音内で切り替えない。
/// 設定の書き換えもクラウドへの送信もしない。
/// </para>
/// </summary>
public sealed class HaasEngine : IContinuousRecognizer, IDisposable
{
    /// <summary>連続失敗の許容。準備の失敗・録音中の障害を合わせて、2 回目で使用不能にする（再起動は一度だけ）。</summary>
    internal const int MaxConsecutiveFailures = 2;

    /// <summary>親側が保持できる PCM の上限（設計 §4: 64 音声秒、float32 で 4,096,000 bytes）。</summary>
    internal const int MaxRetainedSamples = 64 * HaasSegmenter.SampleRate;

    /// <summary>区間が待ち行列に入ってから完了するまでの上限（設計 §3 の初期値 24 秒）。</summary>
    internal static readonly TimeSpan QueueToDoneLimit = TimeSpan.FromSeconds(24);

    private readonly IHaasRuntime _runtime;
    private readonly string _modelPath;
    private readonly IHaasLauncher _launcher;
    private readonly Func<bool> _modelDownloading;
    private readonly Func<string, CancellationToken, Task<HaasModelStatus>> _verify;
    private readonly TimeSpan _startTimeout;
    private readonly long _modelSize;
    private readonly int _threads;
    private readonly Func<double, TimeSpan> _decodeTimeout;
    private readonly TimeSpan _queueLimit;
    private readonly int _maxRetained;
    private readonly Func<HaasMemorySnapshot?> _memory;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly string _logId = Guid.NewGuid().ToString("N");
    private readonly long _startTs = Stopwatch.GetTimestamp();

    private Task? _prep;
    private HaasWorkerClient? _client;
    private uint _generation;
    private ulong _recordings;
    private int _failures;
    private string? _unusableReason;
    private string? _failureCode;
    private (long Length, long MtimeTicks, HaasModelStatus Status)? _verified;
    private Session? _current;
    private bool _disposed;
    private bool _releaseWhenIdle;

    internal HaasEngine(IHaasRuntime runtime, string modelPath, IHaasLauncher launcher, Func<bool>? modelDownloading = null,
        Func<string, CancellationToken, Task<HaasModelStatus>>? verify = null, TimeSpan? startTimeout = null, long? modelSize = null, int? threads = null,
        Func<double, TimeSpan>? decodeTimeout = null, TimeSpan? queueLimit = null, int? maxRetainedSamples = null, Func<HaasMemorySnapshot?>? memory = null)
    {
        _memory = memory ?? (() => null); // 試験の既定は確認なし。製品（Create）だけ実際の空きを見る
        _decodeTimeout = decodeTimeout ?? DefaultDecodeTimeout;
        _queueLimit = queueLimit ?? QueueToDoneLimit;
        _maxRetained = maxRetainedSamples ?? MaxRetainedSamples;
        _runtime = runtime;
        _modelPath = modelPath;
        _launcher = launcher;
        _modelDownloading = modelDownloading ?? (() => false);
        _verify = verify ?? ((p, ct) => HaasModel.VerifyAsync(p, ct));
        _startTimeout = startTimeout ?? TimeSpan.FromSeconds(30); // 設計 §3: 起動から ready まで 30 秒
        _modelSize = modelSize ?? HaasModel.Size;
        _threads = threads ?? ResolveThreads(Environment.ProcessorCount, Environment.GetEnvironmentVariable("WHISPARROT_HAAS_THREADS"));
    }

    /// <summary>実プロセスで起動する。</summary>
    public static HaasEngine Create(IHaasRuntime runtime, string modelPath, Func<bool>? modelDownloading = null) =>
        new(runtime, modelPath, new HaasProcessLauncher(), modelDownloading, memory: HaasMemory.Query);

    /// <summary>個別デコードの実行監視（設計 §3）: <c>max(3 秒, 音声秒数 × 0.5 + 2 秒)</c>。</summary>
    internal static TimeSpan DefaultDecodeTimeout(double audioSeconds) => TimeSpan.FromSeconds(Math.Max(3.0, audioSeconds * 0.5 + 2.0));

    /// <summary>設計 §8: intra-op は <c>min(8, max(1, 利用可能な論理 CPU 数 − 1))</c>。<paramref name="env"/>（正の整数）は診断・測定用の上書き。</summary>
    internal static int ResolveThreads(int logicalCpus, string? env)
    {
        if (int.TryParse(env, out var n) && n is >= 1 and <= 64) return n;
        return Math.Min(8, Math.Max(1, logicalCpus - 1));
    }

    public string EngineId => "haas";
    public string DisplayName => "Haas";
    public bool AnnouncesActive => true;
    public string HaneLinkedCode => RecoveryCodes.HaasHaneLinked;
    public string FailedCode => RecoveryCodes.HaasWorkerExit;
    public string? LastFailureCode { get { lock (_gate) return _failureCode; } }

    /// <summary>エンジンモードの録音の sessionId（voice/1）。録音開始前に設定され、その録音の診断（区間番号つき）をこの識別子で記録する。</summary>
    public string? SessionLogId { get; set; }

    /// <summary>診断ログ（本文・パスを含まない固定コードだけ）。</summary>
    public IDiagnosticLog Diagnostics { get; set; } = NullDiagnosticLog.Instance;

    /// <summary>診断ログの <c>component</c>。常駐アプリは "standalone"、エンジンモード（Hane 連携）の子プロセスは "engine"。</summary>
    public string LogComponent { get; set; } = "standalone";

    internal uint Generation { get { lock (_gate) return _generation; } }
    internal int Failures { get { lock (_gate) return _failures; } }
    internal int Threads => _threads;

    /// <summary>モデルを読み込んだワーカーを保持している（取得による置換を避ける）。</summary>
    public bool IsLoaded { get { lock (_gate) return _client is not null; } }

    public ContinuousStatus Status
    {
        get
        {
            if (_disposed) return Unusable("認識を終了しました", RecoveryCodes.HaasWorkerExit);
            if (_modelDownloading()) return Unusable("Haas のモデルを取得中です", RecoveryCodes.HaasModelDownloading);
            if (CheckModelCheap() is { } bad) return bad;
            if (!_runtime.IsAvailable) return Unusable("Haas のランタイムが見つかりません", RecoveryCodes.HaasRuntimeMissing);
            lock (_gate)
            {
                if (_unusableReason is { } why) return Unusable(why, _failureCode ?? RecoveryCodes.HaasWorkerExit);
                // 起動前の空きメモリ確認（設計 §8）。準備中・準備済みのワーカーがあれば確認済みとして見ない。
                if (_client is null && _prep is not { IsCompleted: false } && !HaasMemory.IsSufficient(_memory()))
                    return Unusable(MemoryText, RecoveryCodes.HaasMemoryInsufficient);
                return _client is { Fault: null } && _prep is { IsCompletedSuccessfully: true }
                    ? new ContinuousStatus(ContinuousState.Ready)
                    : new ContinuousStatus(ContinuousState.Preparing);
            }
        }
    }

    private static ContinuousStatus Unusable(string reason, string code) => new(ContinuousState.Unusable, reason, code);

    /// <summary>ファイルの有無・サイズと、検証済みの結果（サイズ・更新時刻が同じ間だけ有効）から、確実に使えないことが分かるときだけ返す。ハッシュ計算はしない。</summary>
    private ContinuousStatus? CheckModelCheap()
    {
        var info = new FileInfo(_modelPath);
        if (!info.Exists) return Unusable("Haas のモデルが未取得です。設定で取得してください", RecoveryCodes.HaasModelMissing);
        if (info.Length != _modelSize) return Unusable("Haas のモデルが壊れています（サイズが違います）。設定で再取得してください", RecoveryCodes.HaasModelInvalid);
        lock (_gate)
        {
            if (_verified is { } v && v.Length == info.Length && v.MtimeTicks == info.LastWriteTimeUtc.Ticks && v.Status != HaasModelStatus.Ok)
                return Unusable("Haas のモデルが壊れています（SHA-256 が一致しません）。設定で再取得してください", RecoveryCodes.HaasModelInvalid);
        }
        return null;
    }

    /// <summary>背景で準備を始める（トレイ起動・設定変更・モデル取得完了）。冪等で、待たない。連続失敗の記録は解除する（利用者の操作・再試行）。</summary>
    public void PrepareInBackground()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _failures = 0;
            _unusableReason = null;
            _failureCode = null;
        }
        _ = StartPreparation().ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>Haas を使わない設定になった。録音中でなければワーカー（モデル）を回収し、録音中なら録音の回収後に回収する。</summary>
    public void ReleaseWhenIdle()
    {
        HaasWorkerClient? client;
        lock (_gate)
        {
            if (_disposed) return;
            if (_current is not null) { _releaseWhenIdle = true; return; }
            client = _client;
            _client = null;
            _prep = null;
            _failures = 0;
            _unusableReason = null;
            _failureCode = null;
        }
        if (client is not null) _ = Task.Run(async () => { try { await client.DisposeAsync().ConfigureAwait(false); } catch { } });
    }

    /// <summary>モデル・ランタイムの状態が変わった（取得完了・置換）。検証結果を捨てて準備し直す。</summary>
    public void Invalidate()
    {
        lock (_gate) _verified = null;
        PrepareInBackground();
    }

    public async Task EnsureReadyAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt <= MaxConsecutiveFailures; attempt++)
        {
            var status = Status;
            if (status.State == ContinuousState.Unusable) throw new RecognitionException(status.Reason ?? "Haas を使えません");
            if (status.State == ContinuousState.Ready) return;
            try
            {
                await StartPreparation().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) when (Status.State != ContinuousState.Unusable) { /* 失敗を数えた。再起動の余地があるので次の周回で合流する */ }
        }
        throw new RecognitionException(Status.Reason ?? "Haas の認識ワーカーを準備できませんでした");
    }

    private Task StartPreparation()
    {
        HaasWorkerClient? dead = null;
        try
        {
            lock (_gate)
            {
                if (_disposed) return Task.FromException(new ObjectDisposedException(nameof(HaasEngine)));
                if (_prep is { IsCompleted: false }) return _prep;
                if (_client is { Fault: not null } faulted)
                {
                    // 待機中にワーカーが落ちていた（外部からの終了など）。失敗として数え、上限未満なら作り直す。
                    dead = faulted;
                    _failureCode = faulted.FaultCode ?? RecoveryCodes.HaasWorkerExit;
                    _client = null;
                    _prep = null;
                    LogExit(faulted);
                    if (++_failures >= MaxConsecutiveFailures)
                    {
                        _unusableReason = UnusableText(_failureCode);
                        return Task.FromException(new RecognitionException(_unusableReason));
                    }
                }
                if (_prep is { IsCompletedSuccessfully: true } && _client is not null) return _prep;
                return _prep = Task.Run(PrepareCoreAsync);
            }
        }
        finally
        {
            if (dead is not null) _ = Task.Run(async () => { try { await dead.DisposeAsync().ConfigureAwait(false); } catch { } });
        }
    }

    private const string MemoryText = "Haas を準備するための空きメモリが足りません。他のアプリを閉じてから、もう一度お試しください";

    private static string UnusableText(string code) => RecoveryCodes.Describe(code) + "。設定・診断を確認してください";

    private async Task PrepareCoreAsync()
    {
        var sw = Stopwatch.StartNew();
        Log("prepare_start");
        try
        {
            // 1. モデルの検証（174.6 MB のハッシュ）は録音開始の処理に載せない。サイズ・更新時刻が同じ間は結果を使い回す。
            var info = new FileInfo(_modelPath);
            if (!info.Exists) throw new HaasPrepareException(RecoveryCodes.HaasModelMissing, restart: false);
            HaasModelStatus? cached;
            lock (_gate) cached = _verified is { } v && v.Length == info.Length && v.MtimeTicks == info.LastWriteTimeUtc.Ticks ? v.Status : null;
            var status = cached ?? HaasModelStatus.Missing;
            if (cached != HaasModelStatus.Ok)
            {
                var vs = Stopwatch.StartNew();
                status = await _verify(_modelPath, _cts.Token).ConfigureAwait(false);
                info.Refresh();
                lock (_gate) _verified = (info.Length, info.LastWriteTimeUtc.Ticks, status);
                Log("model_verified", status == HaasModelStatus.Ok ? null : RecoveryCodes.HaasModelInvalid, stageMs: vs.ElapsedMilliseconds);
            }
            if (status != HaasModelStatus.Ok) throw new HaasPrepareException(RecoveryCodes.HaasModelInvalid, restart: false);

            // 2. ランタイム資産の検証・展開（初回）と、子の世代ごとの全ファイル照合
            HaasRuntimeInfo runtime;
            try
            {
                var rs = Stopwatch.StartNew();
                runtime = await _runtime.EnsureAsync(_cts.Token).ConfigureAwait(false);
                Log(runtime.Reused ? "runtime_verified" : "runtime_extracted", stageMs: rs.ElapsedMilliseconds);
            }
            catch (HaasRuntimeException ex)
            {
                throw new HaasPrepareException(ex.Code, restart: false);
            }

            // 3. 起動前に空きメモリを確認する（子のコミット上限は起動時の Job Object が担う）
            if (!HaasMemory.IsSufficient(_memory())) throw new HaasPrepareException(RecoveryCodes.HaasMemoryInsufficient, restart: false);

            // 4. 起動 → hello → init → ready（import・モデルロード・ウォームアップ）
            uint gen;
            lock (_gate) gen = ++_generation;
            var init = new HaasInit(_modelPath, "fp32", _threads);
            HaasWorkerClient client;
            try
            {
                client = await HaasWorkerClient.StartAsync(_launcher, runtime, init, gen, _startTimeout, _cts.Token).ConfigureAwait(false);
            }
            catch (HaasWorkerException ex)
            {
                // モデルの拒否は再起動しても直らない。起動・応答の失敗は一度だけ作り直す。
                throw new HaasPrepareException(ex.Code, restart: ex.Code != RecoveryCodes.HaasModelInvalid);
            }
            lock (_gate)
            {
                if (_disposed) { _ = client.DisposeAsync().AsTask(); return; }
                _client = client;
            }
            Log("prepared", stageMs: sw.ElapsedMilliseconds, attempt: (int)gen);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_cts.IsCancellationRequested)
        {
            var code = ex is HaasPrepareException pe ? pe.Code : RecoveryCodes.HaasWorkerStartFailed;
            Log("prepare_failed", code, stageMs: sw.ElapsedMilliseconds);
            RecordFailure(code, restart: ex is not HaasPrepareException { Restart: false });
            throw;
        }
    }

    private sealed class HaasPrepareException(string code, bool restart) : RecognitionException(RecoveryCodes.Describe(code))
    {
        public string Code { get; } = code;
        public bool Restart { get; } = restart;
    }

    /// <summary>失敗を数える。<paramref name="restart"/> で、上限未満なら背景で一度だけ作り直し、上限に達したら使用不能にして案内する。</summary>
    private void RecordFailure(string code, bool restart)
    {
        HaasWorkerClient? dead;
        var again = false;
        if (code == RecoveryCodes.HaasMemoryInsufficient)
        {
            // 空きメモリ不足は一時的。失敗として数えず使用不能も固定しない（録音開始の判断で空きを見直し、足りていれば次から準備できる）。
            lock (_gate)
            {
                if (_disposed) return;
                _failureCode = code;
                _prep = null;
            }
            Log("prepare_deferred", code);
            return;
        }
        lock (_gate)
        {
            if (_disposed) return;
            _failures++;
            _failureCode = code;
            dead = _client;
            _client = null;
            _prep = null;
            if (restart && _failures < MaxConsecutiveFailures) again = true;
            else _unusableReason = UnusableText(code);
        }
        if (dead is not null) { LogExit(dead); _ = Task.Run(async () => { try { await dead.DisposeAsync().ConfigureAwait(false); } catch { } }); }
        if (again)
        {
            Log("restart", code);
            _ = StartPreparation().ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // 背景で一度だけ再起動
        }
        else Log("gave_up", code);
    }

    private void LogExit(HaasWorkerClient c)
    {
        if (c.ExitCode is { } code) Log("worker_exit", c.FaultCode, attempt: (int)c.Generation, osError: code);
    }

    public async Task<IContinuousSession> BeginAsync(long forceEndpointMs, CancellationToken ct)
    {
        await EnsureReadyAsync(ct).ConfigureAwait(false);
        // 前の録音の回収（abort / finish）を待つ。応答しなければ子ごと回収して作り直す。
        Session? prev;
        lock (_gate) prev = _current;
        if (prev is not null)
        {
            var finished = await Task.WhenAny(prev.Done, Task.Delay(TimeSpan.FromSeconds(5), ct)).ConfigureAwait(false) == prev.Done;
            ct.ThrowIfCancellationRequested();
            if (!finished)
            {
                RecordFailure(RecoveryCodes.HaasWorkerExit, restart: true);
                await EnsureReadyAsync(ct).ConfigureAwait(false);
            }
        }
        HaasWorkerClient client;
        lock (_gate)
        {
            client = _client ?? throw new RecognitionException("Haas の認識ワーカーを使えません");
            var session = new Session(this, client, ++_recordings, SessionLogId);
            _current = session;
            return session;
        }
    }

    private void OnSessionEnded(Session s, HaasWorkerClient client, bool ok, string? code)
    {
        bool release;
        lock (_gate)
        {
            if (ReferenceEquals(_current, s)) _current = null;
            if (ok && ReferenceEquals(_client, client)) _failures = 0; // 録音を最後まで回収できた。再起動の許容を戻す
            release = _releaseWhenIdle && _current is null;
            if (release) _releaseWhenIdle = false;
        }
        if (!ok) RecordFailure(code ?? RecoveryCodes.HaasWorkerExit, restart: !release);
        s.MarkDone();
        if (release) ReleaseWhenIdle();
    }

    private void Log(string outcome, string? reason = null, long? stageMs = null, int? seq = null, int? attempt = null, int? queueDepth = null, int? osError = null, string? sessionId = null)
    {
        try
        {
            var ms = (long)((Stopwatch.GetTimestamp() - _startTs) * 1000.0 / Stopwatch.Frequency);
            Diagnostics.Write(new DiagnosticEntry(LogComponent, sessionId ?? _logId, ms, "haas", outcome, reason, seq, attempt, Route: "haas", StageMs: stageMs, QueueDepth: queueDepth, OsError: osError));
        }
        catch { /* 診断の失敗で認識を止めない */ }
    }

    public void Dispose()
    {
        HaasWorkerClient? client;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            client = _client;
            _client = null;
        }
        _cts.Cancel();
        if (client is not null)
        {
            try { client.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); } catch { }
        }
    }

    /// <summary>
    /// 1 回の録音。送られた PCM を親で区間に分け、閉じた区間を録音順に 1 つずつ一括デコードして確定結果を返す。
    /// 親側の保持は進行中・処理待ち・転送中を合わせて <see cref="MaxRetainedSamples"/>（64 音声秒）まで。
    /// </summary>
    private sealed class Session : IContinuousSession
    {
        private sealed record Job(ushort Segment, HaasSegment Data, long EnqueuedTs);

        private readonly HaasEngine _engine;
        private readonly HaasWorkerClient _client;
        private readonly ulong _recordingId;
        private readonly HaasSegmenter _segmenter = new();
        private readonly Channel<ContinuousEvent> _events = Channel.CreateUnbounded<ContinuousEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private readonly Channel<Job> _jobs = Channel.CreateUnbounded<Job>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = false }); // Count を使うため SingleReader にしない
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _loop;
        private readonly object _lock = new();
        private TaskCompletionSource _space = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _queuedSamples;      // 閉じて処理待ち・デコード中の区間
        private long _sent;
        private int _segmentCount;
        private Exception? _fault;
        private string? _faultCode;
        private bool _finishCalled;
        private volatile bool _cancelled;
        private int _ended;

        private readonly string? _logId;

        public Session(HaasEngine engine, HaasWorkerClient client, ulong recordingId, string? logId)
        {
            _engine = engine;
            _client = client;
            _recordingId = recordingId;
            _logId = logId;
            _loop = Task.Run(DecodeLoopAsync);
            // 録音中に子が（外部からの終了を含めて）落ちたら、次のデコードや送信を待たずに録音の障害にする。
            _ = _client.Faulted.ContinueWith(t =>
            {
                if (Volatile.Read(ref _ended) != 0 || _cancelled) return;
                var code = _client.FaultCode ?? RecoveryCodes.HaasWorkerExit;
                _engine.Log("worker_fault", code, osError: _client.ExitCode, sessionId: _logId);
                Fail(code, new RecognitionFaultException("Haas の認識ワーカーが終了しました", t.Result));
            }, TaskContinuationOptions.OnlyOnRanToCompletion);
        }

        public Task Done => _done.Task;
        public ChannelReader<ContinuousEvent> Events => _events.Reader;
        public void MarkDone() => _done.TrySetResult();

        /// <summary>録音中に保持している PCM（開いた区間・待ち行列・デコード中）のサンプル数。</summary>
        internal long Retained { get { lock (_lock) return _queuedSamples + _segmenter.RetainedSamples; } }

        public async Task SendAsync(long startSample, ReadOnlyMemory<float> pcm, CancellationToken ct)
        {
            ThrowIfFaulted();
            if (_finishCalled || _cancelled) throw new InvalidOperationException("録音は終端済みです");
            if (startSample != _sent) throw new InvalidOperationException($"PCM が連続していません (期待 {_sent}, 実際 {startSample})");
            await WaitForSpaceAsync(pcm.Length, ct).ConfigureAwait(false);
            ThrowIfFaulted();
            IReadOnlyList<HaasSegment> closed;
            lock (_lock)
            {
                _sent += pcm.Length;
                closed = _segmenter.Push(pcm.Span);
                foreach (var seg in closed) Enqueue(seg);
            }
        }

        /// <summary>保持の上限（64 音声秒）を超えない間だけ受け付ける。超える間はデコードの完了を待つ（受け入れが止まるので、呼び出し側が録音を止めて末尾を回収する）。</summary>
        private async Task WaitForSpaceAsync(int incoming, CancellationToken ct)
        {
            var waitStart = Stopwatch.GetTimestamp();
            while (true)
            {
                Task space;
                lock (_lock)
                {
                    if (_queuedSamples + _segmenter.RetainedSamples + incoming <= _engine._maxRetained) return;
                    if (_space.Task.IsCompleted) _space = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    space = _space.Task;
                }
                var remaining = _engine._queueLimit - Stopwatch.GetElapsedTime(waitStart);
                if (remaining <= TimeSpan.Zero || await Task.WhenAny(space, Task.Delay(remaining, ct)).ConfigureAwait(false) != space)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Stopwatch.GetElapsedTime(waitStart) >= _engine._queueLimit)
                    {
                        Fail(RecoveryCodes.HaasQueueFull, new RecognitionFaultException("Haas の認識待ちが上限に達しました"));
                        ThrowIfFaulted();
                    }
                }
                ThrowIfFaulted();
            }
        }

        private void Enqueue(HaasSegment seg)
        {
            // _lock を持って呼ぶ
            var no = (ushort)Math.Min(++_segmentCount, ushort.MaxValue);
            _queuedSamples += seg.Samples.Length;
            _jobs.Writer.TryWrite(new Job(no, seg, Stopwatch.GetTimestamp()));
            _engine.Log("segment_queued", seq: no, queueDepth: (int)Math.Min(int.MaxValue, _jobs.Reader.Count), sessionId: _logId);
        }

        private async Task DecodeLoopAsync()
        {
            try
            {
                await foreach (var job in _jobs.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    if (_cancelled || _fault is not null) { Release(job); continue; }
                    var seg = job.Data;
                    try
                    {
                        // 待ち行列に入ってから 24 秒を超えた区間は処理しない（滞留の打ち切り）。
                        if (Stopwatch.GetElapsedTime(job.EnqueuedTs) > _engine._queueLimit)
                            throw new HaasWorkerException(RecoveryCodes.HaasDecodeTimeout, "区間が待ち行列で期限を超えました");
                        var audioSec = seg.Samples.Length / (double)HaasSegmenter.SampleRate;
                        var timeout = _engine._decodeTimeout(audioSec);
                        var sw = Stopwatch.StartNew();
                        var r = await _client.DecodeAsync(_recordingId, job.Segment, seg.Samples, timeout, CancellationToken.None).ConfigureAwait(false);
                        var elapsed = sw.ElapsedMilliseconds;
                        Release(job);
                        if (_cancelled) continue; // 取消済み。結果は捨てる
                        _engine.Log("segment_decoded", seq: job.Segment, stageMs: elapsed, queueDepth: _jobs.Reader.Count, sessionId: _logId);
                        _events.Writer.TryWrite(new ContinuousFinal(r.Text, seg.EndSample, seg.Forced));
                    }
                    catch (HaasWorkerException ex)
                    {
                        Release(job);
                        if (_cancelled) continue;
                        _engine.Log("segment_failed", ex.Code, seq: job.Segment, osError: _client.ExitCode, sessionId: _logId);
                        Fail(ex.Code, new RecognitionFaultException("Haas の認識に失敗しました", ex));
                    }
                }
                if (_fault is null) _events.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                Fail(RecoveryCodes.HaasWorkerExit, new RecognitionFaultException("Haas の認識に失敗しました", ex));
            }
        }

        private void Release(Job job)
        {
            lock (_lock) _queuedSamples -= job.Data.Samples.Length;
            SignalSpace();
        }

        private void SignalSpace()
        {
            TaskCompletionSource tcs;
            lock (_lock) tcs = _space;
            tcs.TrySetResult();
        }

        /// <summary>録音の障害。以後の送信・回収は失敗し、結果の読み手は例外で完了する。ワーカーは認識器が回収・再準備する。</summary>
        private void Fail(string code, Exception ex)
        {
            lock (_lock)
            {
                if (_fault is not null) return;
                _fault = ex;
                _faultCode = code;
            }
            _jobs.Writer.TryComplete();
            _events.Writer.TryComplete(ex);
            SignalSpace();
            End(ok: false, code);
        }

        private void ThrowIfFaulted()
        {
            if (_fault is { } f) throw new RecognitionFaultException("Haas の認識を続けられません", f);
        }

        public async Task FinishAsync(TimeSpan timeout, CancellationToken ct)
        {
            ThrowIfFaulted();
            _finishCalled = true;
            lock (_lock)
            {
                foreach (var seg in _segmenter.Finish()) Enqueue(seg); // 有効な残区間を一度だけ閉じる
            }
            _jobs.Writer.TryComplete();
            try
            {
                await _loop.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Fail(RecoveryCodes.HaasDecodeTimeout, new RecognitionFaultException("Haas の認識が終端に間に合いません"));
            }
            ThrowIfFaulted();
            End(ok: true, null);
        }

        public async Task AbortAsync(TimeSpan grace)
        {
            _cancelled = true;
            _jobs.Writer.TryComplete();
            var reused = false;
            try { reused = await _client.AbortAsync(grace, CancellationToken.None).ConfigureAwait(false); }
            catch { /* 回収できなければ子ごと作り直す */ }
            _events.Writer.TryComplete();
            SignalSpace();
            End(ok: reused, reused ? null : RecoveryCodes.HaasDecodeTimeout);
        }

        private void End(bool ok, string? code)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0) return;
            _engine.OnSessionEnded(this, _client, ok, code);
        }
    }
}
