using System.Diagnostics;
using System.Threading.Channels;
using Whisparrot.Core;

namespace Whisparrot.Infrastructure.Nemotron;

/// <summary>
/// 単体モードの Nemotron 連続認識（設計 §1「先行準備、過負荷、異常終了」・§3）。モデルを保持する ASR ワーカーをトレイの寿命まで 1 個だけ保ち、
/// トレイ起動・設定変更・モデル取得完了で先行準備する。録音側の起動要求（<see cref="EnsureReadyAsync"/>）は進行中の準備に合流する。
/// <para>
/// 準備中（検証・起動・ウォームアップ）と使用不能（モデルなし・破損・取得中・ワーカーなし・障害）は別に判定する。
/// 障害（準備の失敗・録音中の EOF・無応答）では、背景で一度だけ再起動し、続けて失敗したら <see cref="ContinuousState.Unusable"/> にして設定・診断へ案内する。
/// 使用不能の回は呼び出し側（<c>SettingsRecognizer</c>）がその回だけ Whisper へ切り替える。設定の書き換えもクラウドへの送信もしない。
/// </para>
/// </summary>
public sealed class NemotronEngine : IContinuousRecognizer, IDisposable
{
    /// <summary>連続失敗の許容。準備の失敗・録音中の障害を合わせて、2 回目で使用不能にする（再起動は一度だけ）。</summary>
    internal const int MaxConsecutiveFailures = 2;

    private readonly Func<string?> _workerPath;
    private readonly string _modelPath;
    private readonly INemotronLauncher _launcher;
    private readonly Func<bool> _modelDownloading;
    private readonly Func<string, CancellationToken, Task<NemotronModelStatus>> _verify;
    private readonly TimeSpan _startTimeout;
    private readonly long _modelSize;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly string _logId = Guid.NewGuid().ToString("N");
    private readonly long _startTs = Stopwatch.GetTimestamp();

    private Task? _prep;
    private NemotronWorkerClient? _client;
    private uint _generation;
    private int _failures;
    private string? _unusableReason;
    private (long Length, long MtimeTicks, NemotronModelStatus Status)? _verified;
    private Session? _current;
    private bool _disposed;
    private bool _releaseWhenIdle;

    internal NemotronEngine(Func<string?> workerPath, string modelPath, INemotronLauncher launcher, Func<bool>? modelDownloading = null,
        Func<string, CancellationToken, Task<NemotronModelStatus>>? verify = null, TimeSpan? startTimeout = null, long? modelSize = null)
    {
        _modelSize = modelSize ?? NemotronModel.Size;
        _workerPath = workerPath;
        _modelPath = modelPath;
        _launcher = launcher;
        _modelDownloading = modelDownloading ?? (() => false);
        _verify = verify ?? ((p, ct) => NemotronModel.VerifyAsync(p, ct));
        _startTimeout = startTimeout ?? TimeSpan.FromSeconds(30); // 設計 §1: 準備は起動から 30 秒
    }

    /// <summary>実プロセスで起動する。<paramref name="workerPath"/> は ASR ワーカーの絶対パス（見つからなければ null）。</summary>
    public static NemotronEngine Create(Func<string?> workerPath, string modelPath, Func<bool>? modelDownloading = null) =>
        new(workerPath, modelPath, new NemotronProcessLauncher(), modelDownloading);

    /// <summary>exe に同梱したワーカーの展開済みパスを返す関数（アプリ起動時に設定。同梱なし・展開失敗は null）。未設定なら同梱は無いものとして扱う。</summary>
    public static Func<string?>? BundledWorker { get; set; }

    /// <summary>
    /// 既定のワーカーの場所。優先順は、(1) 環境変数 <c>WHISPARROT_NEMO_WORKER</c>（絶対パス。開発用。指定したのに無効なら他へ落とさず null）、
    /// (2) exe の隣の <c>nemo-speech-worker\nemo-speech-worker.exe</c>（開発用）、(3) exe に同梱して展開したワーカー（設計 §4）。見つからなければ null。
    /// </summary>
    public static string? DefaultWorkerPath() =>
        ResolveWorkerPath(Environment.GetEnvironmentVariable("WHISPARROT_NEMO_WORKER"), AppPaths.AppDirectory, BundledWorker);

    internal static string? ResolveWorkerPath(string? envOverride, string appDirectory, Func<string?>? bundled)
    {
        if (!string.IsNullOrWhiteSpace(envOverride)) return Path.IsPathRooted(envOverride) && File.Exists(envOverride) ? envOverride : null;
        var adjacent = Path.Combine(appDirectory, "nemo-speech-worker", "nemo-speech-worker.exe");
        if (File.Exists(adjacent)) return adjacent;
        return bundled?.Invoke();
    }

    /// <summary>診断ログ（本文・パスを含まない固定コードだけ）。</summary>
    public IDiagnosticLog Diagnostics { get; set; } = NullDiagnosticLog.Instance;

    /// <summary>診断ログの <c>component</c>。常駐アプリは "standalone"、エンジンモード（Hane 連携）の子プロセスは "engine"。</summary>
    public string LogComponent { get; set; } = "standalone";

    /// <summary>実際に使っているワーカーの世代（テスト・診断用）。</summary>
    internal uint Generation { get { lock (_gate) return _generation; } }

    internal int Failures { get { lock (_gate) return _failures; } }

    /// <summary>モデルを読み込んだワーカーを保持している（取得による置換を避ける）。</summary>
    public bool IsLoaded { get { lock (_gate) return _client is not null; } }

    public ContinuousStatus Status
    {
        get
        {
            if (_disposed) return Unusable("認識を終了しました", RecoveryCodes.NemotronWorkerFailed);
            if (_modelDownloading()) return Unusable("Nemotron のモデルを取得中です", RecoveryCodes.NemotronModelDownloading);
            var model = CheckModelCheap();
            if (model is { } bad) return bad;
            if (_workerPath() is null) return Unusable("Nemotron の認識ワーカーが見つかりません", RecoveryCodes.NemotronWorkerMissing);
            lock (_gate)
            {
                if (_unusableReason is { } why) return Unusable(why, RecoveryCodes.NemotronWorkerFailed);
                return _client is { Fault: null } && _prep is { IsCompletedSuccessfully: true }
                    ? new ContinuousStatus(ContinuousState.Ready)
                    : new ContinuousStatus(ContinuousState.Preparing);
            }
        }
    }

    private static ContinuousStatus Unusable(string reason, string code) => new(ContinuousState.Unusable, reason, code);

    /// <summary>
    /// ファイルの有無・サイズと、検証済みの結果（サイズ・更新時刻が同じ間だけ有効）から、確実に使えないことが分かるときだけ返す。
    /// ハッシュ計算はしない（未検証なら準備中として扱い、背景の検証で確定する）。
    /// </summary>
    private ContinuousStatus? CheckModelCheap()
    {
        var info = new FileInfo(_modelPath);
        if (!info.Exists) return Unusable("Nemotron のモデルが未取得です。設定で取得してください", RecoveryCodes.NemotronModelMissing);
        if (info.Length != _modelSize) return Unusable("Nemotron のモデルが壊れています（サイズが違います）。設定で再取得してください", RecoveryCodes.NemotronModelInvalid);
        lock (_gate)
        {
            if (_verified is { } v && v.Length == info.Length && v.MtimeTicks == info.LastWriteTimeUtc.Ticks && v.Status != NemotronModelStatus.Ok)
                return Unusable("Nemotron のモデルが壊れています（SHA-256 が一致しません）。設定で再取得してください", RecoveryCodes.NemotronModelInvalid);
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
        }
        _ = StartPreparation();
    }

    /// <summary>
    /// Nemotron を使わない設定になった。録音中でなければワーカー（モデル）を回収し、録音中なら録音の回収後に回収する。
    /// 準備の進行中は完了を待たず、できあがったワーカーを破棄する。
    /// </summary>
    public void ReleaseWhenIdle()
    {
        NemotronWorkerClient? client = null;
        lock (_gate)
        {
            if (_disposed) return;
            if (_current is not null) { _releaseWhenIdle = true; return; }
            client = _client;
            _client = null;
            _prep = null;
            _failures = 0;
            _unusableReason = null;
        }
        if (client is not null) _ = Task.Run(async () => { try { await client.DisposeAsync().ConfigureAwait(false); } catch { } });
    }

    /// <summary>モデル・ワーカーの状態が変わった（取得完了・置換）。検証結果を捨てて準備し直す。実行中の録音があれば終わってから。</summary>
    public void Invalidate()
    {
        lock (_gate) _verified = null;
        PrepareInBackground();
    }

    public async Task EnsureReadyAsync(CancellationToken ct)
    {
        // 未着手なら起動し、進行中なら合流する。準備が失敗しても再起動の余地（連続失敗が上限未満）があれば作り直す。周回は失敗の上限で止まる。
        for (var attempt = 0; attempt <= MaxConsecutiveFailures; attempt++)
        {
            var status = Status;
            if (status.State == ContinuousState.Unusable) throw new RecognitionException(status.Reason ?? "Nemotron を使えません");
            if (status.State == ContinuousState.Ready) return;
            try
            {
                await StartPreparation().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) when (Status.State != ContinuousState.Unusable) { /* 失敗を数えた。再起動の余地があるので次の周回で合流する */ }
        }
        throw new RecognitionException(Status.Reason ?? "Nemotron の認識ワーカーを準備できませんでした");
    }

    private Task StartPreparation()
    {
        NemotronWorkerClient? dead = null;
        try
        {
            lock (_gate)
            {
                if (_disposed) return Task.FromException(new ObjectDisposedException(nameof(NemotronEngine)));
                if (_prep is { IsCompleted: false }) return _prep;
                if (_client is { Fault: not null } faulted)
                {
                    // 待機中にワーカーが落ちていた（外部からの終了など）。失敗として数え、上限未満なら作り直す。
                    dead = faulted;
                    _client = null;
                    _prep = null;
                    if (++_failures >= MaxConsecutiveFailures)
                    {
                        _unusableReason = "Nemotron の認識ワーカーが繰り返し停止しました。設定・診断を確認してください";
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

    private async Task PrepareCoreAsync()
    {
        var sw = Stopwatch.StartNew();
        Log("prepare_start");
        try
        {
            var worker = _workerPath() ?? throw new RecognitionException("Nemotron の認識ワーカーが見つかりません");

            // モデルの検証（742 MB のハッシュ）は録音開始の処理に載せない。サイズ・更新時刻が同じ間は結果を使い回す。
            var info = new FileInfo(_modelPath);
            if (!info.Exists) throw new RecognitionException("Nemotron のモデルが未取得です");
            NemotronModelStatus status;
            lock (_gate) status = _verified is { } v && v.Length == info.Length && v.MtimeTicks == info.LastWriteTimeUtc.Ticks ? v.Status : default;
            if (status != NemotronModelStatus.Ok)
            {
                var vs = Stopwatch.StartNew();
                status = await _verify(_modelPath, _cts.Token).ConfigureAwait(false);
                info.Refresh();
                lock (_gate) _verified = (info.Length, info.LastWriteTimeUtc.Ticks, status);
                Log("model_verified", status == NemotronModelStatus.Ok ? null : RecoveryCodes.NemotronModelInvalid, stageMs: vs.ElapsedMilliseconds);
            }
            if (status != NemotronModelStatus.Ok) throw new RecognitionException("Nemotron のモデルが壊れています");

            uint gen;
            lock (_gate) gen = ++_generation;
            var init = new NemotronInit(_modelPath, "ja-JP", 3, Endpointing: true, StopHistoryMs: 800, WarmupMs: 4000);
            var client = await NemotronWorkerClient.StartAsync(_launcher, worker, init, gen, _startTimeout, _cts.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed) { _ = client.DisposeAsync().AsTask(); return; }
                _client = client;
            }
            Log("prepared", stageMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_cts.IsCancellationRequested)
        {
            Log("prepare_failed", ex is RecognitionException ? null : RecoveryCodes.NemotronWorkerFailed, stageMs: sw.ElapsedMilliseconds);
            // モデル・ワーカーの欠落（RecognitionException）は再起動しても直らない。起動・応答の失敗は一度だけ作り直す。
            RecordFailure(ex is RecognitionException re ? re.Message : "Nemotron の認識ワーカーを準備できませんでした。設定・診断を確認してください", restart: ex is not RecognitionException);
            throw;
        }
    }

    /// <summary>失敗を数える。<paramref name="restart"/> で、上限未満なら背景で一度だけ作り直し、上限に達したら使用不能にして案内する。</summary>
    private void RecordFailure(string unusableReason, bool restart)
    {
        NemotronWorkerClient? dead = null;
        var again = false;
        lock (_gate)
        {
            if (_disposed) return;
            _failures++;
            dead = _client;
            _client = null;
            _prep = null;
            if (restart && _failures < MaxConsecutiveFailures) again = true;
            else _unusableReason = unusableReason;
        }
        if (dead is not null) _ = Task.Run(async () => { try { await dead.DisposeAsync().ConfigureAwait(false); } catch { } });
        if (again)
        {
            Log("restart");
            _ = StartPreparation().ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // 背景で一度だけ再起動
        }
        else Log("gave_up", RecoveryCodes.NemotronWorkerFailed);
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
                RecordFailure("Nemotron の認識ワーカーが前の録音を回収できませんでした", restart: true);
                await EnsureReadyAsync(ct).ConfigureAwait(false);
            }
        }

        NemotronWorkerClient client;
        lock (_gate) client = _client ?? throw new RecognitionException("Nemotron の認識ワーカーを使えません");
        try
        {
            var rec = await client.BeginAsync(new NemotronBegin(forceEndpointMs), TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            var session = new Session(this, client, rec);
            lock (_gate) _current = session;
            return session;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordFailure("Nemotron の認識ワーカーが録音を始められませんでした", restart: true);
            throw new RecognitionException("認識ワーカーが録音を始められませんでした", ex);
        }
    }

    private void OnSessionEnded(Session s, NemotronWorkerClient client, bool ok)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_current, s)) _current = null;
            if (ok && ReferenceEquals(_client, client)) _failures = 0; // 録音を最後まで回収できた。再起動の許容を戻す
        }
        bool release;
        lock (_gate) { release = _releaseWhenIdle && _current is null; if (release) _releaseWhenIdle = false; }
        if (!ok) RecordFailure("Nemotron の認識ワーカーが録音中に停止しました。設定・診断を確認してください", restart: !release);
        s.MarkDone();
        if (release) ReleaseWhenIdle();
    }

    private void Log(string outcome, string? reason = null, long? stageMs = null)
    {
        try
        {
            var ms = (long)((Stopwatch.GetTimestamp() - _startTs) * 1000.0 / Stopwatch.Frequency);
            Diagnostics.Write(new DiagnosticEntry(LogComponent, _logId, ms, "nemotron", outcome, reason, StageMs: stageMs));
        }
        catch { /* 診断の失敗で認識を止めない */ }
    }

    public void Dispose()
    {
        NemotronWorkerClient? client;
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

    /// <summary>1 回の録音。ワーカーのイベントを Core の型へ写し、障害は認識器へ報告して子の再起動を促す。</summary>
    private sealed class Session : IContinuousSession
    {
        private readonly NemotronEngine _engine;
        private readonly NemotronWorkerClient _client;
        private readonly NemotronRecording _rec;
        private readonly Channel<ContinuousEvent> _events = Channel.CreateUnbounded<ContinuousEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _ended;

        public Session(NemotronEngine engine, NemotronWorkerClient client, NemotronRecording rec)
        {
            _engine = engine;
            _client = client;
            _rec = rec;
            _ = Task.Run(MapEventsAsync);
        }

        public Task Done => _done.Task;
        public ChannelReader<ContinuousEvent> Events => _events.Reader;

        public void MarkDone() => _done.TrySetResult();

        private async Task MapEventsAsync()
        {
            try
            {
                await foreach (var e in _rec.Events.ReadAllAsync().ConfigureAwait(false))
                {
                    switch (e)
                    {
                        case NemotronPartialEvent p: _events.Writer.TryWrite(new ContinuousPartial(p.Value.Text)); break;
                        case NemotronFinalEvent f: _events.Writer.TryWrite(new ContinuousFinal(f.Value.Text, f.Value.Processed, f.Value.Forced)); break;
                        // 致命的でないワーカーのエラー。録音は続く（致命的なものはクライアントの障害になる）。
                    }
                }
                _events.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                _events.Writer.TryComplete(ex);
                End(ok: false);
            }
        }

        public async Task SendAsync(long startSample, ReadOnlyMemory<float> pcm, CancellationToken ct)
        {
            try
            {
                await _rec.SendAsync(startSample, pcm, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                End(ok: false);
                throw new RecognitionFaultException("認識ワーカーへ音声を送れません", ex);
            }
        }

        public async Task FinishAsync(TimeSpan timeout, CancellationToken ct)
        {
            try
            {
                await _rec.FinishAsync(timeout, ct).ConfigureAwait(false);
                End(ok: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                End(ok: false);
                throw new RecognitionFaultException("認識ワーカーが終端に応答しません", ex);
            }
        }

        public async Task AbortAsync(TimeSpan grace)
        {
            var reused = false;
            try { reused = await _rec.AbortAsync(grace, CancellationToken.None).ConfigureAwait(false); }
            catch { /* 回収できなければ子ごと作り直す */ }
            End(ok: reused);
        }

        private void End(bool ok)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0) return;
            _engine.OnSessionEnded(this, _client, ok);
        }
    }
}
