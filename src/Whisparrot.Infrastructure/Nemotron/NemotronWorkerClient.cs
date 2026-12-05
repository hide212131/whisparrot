using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace Whisparrot.Infrastructure.Nemotron;

internal abstract record NemotronEvent(long Ticks);
internal sealed record NemotronPartialEvent(long Ticks, NemotronPartial Value) : NemotronEvent(Ticks);
internal sealed record NemotronFinalEvent(long Ticks, NemotronFinal Value) : NemotronEvent(Ticks);
/// <summary>致命的でないワーカーのエラー（致命的なものはクライアント全体の障害になる）。</summary>
internal sealed record NemotronErrorEvent(long Ticks, NemotronWorkerError Value) : NemotronEvent(Ticks);

/// <summary>1 step（320 ms 分の PCM 1 フレーム）の計測。</summary>
internal readonly record struct NemotronStep(long SentTicks, long AckTicks, int Samples, long StepUs);

internal sealed class NemotronProtocolException(string message) : Exception(message);

/// <summary>
/// ASR ワーカー（nemo-speech-worker）のホスト。起動 → hello → init → ready、録音ごとに begin → begun、
/// 320 ms の PCM を 1 フレームずつ送って ack・partial・final を受け取る。子 1 個につきモデル 1 個、同時録音 1 件。
/// 世代（子の寿命）と録音 ID で照合し、既に終端した録音の遅延結果は捨てる。
/// 長さ・型・ID・順序・サンプル範囲が不正、または応答がなければ子を回収して以後を障害にする。
/// </summary>
internal sealed class NemotronWorkerClient : IAsyncDisposable
{
    private readonly INemotronProcess _proc;
    private readonly uint _generation;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task _reader = Task.CompletedTask;
    private TaskCompletionSource<NemotronBegun>? _begun;
    private NemotronRecording? _active;
    private ulong _nextRecordingId = 1;
    private Exception? _fault;
    private long _staleDropped;

    private NemotronWorkerClient(INemotronProcess proc, uint generation, NemotronReady ready)
    {
        _proc = proc;
        _generation = generation;
        Ready = ready;
    }

    public NemotronReady Ready { get; }
    public uint Generation => _generation;
    public Exception? Fault => _fault;
    /// <summary>終端済み録音などへの遅延結果として捨てたフレーム数。</summary>
    public long StaleDropped => Interlocked.Read(ref _staleDropped);
    public IReadOnlyList<string> StderrTail => _proc.StderrTail;

    public static async Task<NemotronWorkerClient> StartAsync(INemotronLauncher launcher, string exePath, NemotronInit init, uint generation, TimeSpan timeout, CancellationToken ct)
    {
        var proc = launcher.Launch(exePath);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            // ネイティブ読み取りはキャンセルできないので、期限が来たら子を落として読み取りを解く。
            await using var reg = cts.Token.Register(proc.Kill);

            await NemotronProtocol.WriteJsonAsync(proc.Stdin, NemotronFrameType.Hello, generation, 0, new NemotronHello(NemotronProtocol.Version), cts.Token).ConfigureAwait(false);
            var hello = await ReadHandshakeAsync(proc, generation, NemotronFrameType.Hello, cts.Token).ConfigureAwait(false);
            if (NemotronProtocol.ParseJson<NemotronHello>(hello.Payload).Protocol != NemotronProtocol.Version) throw new NemotronProtocolException("プロトコル版が一致しません");

            await NemotronProtocol.WriteJsonAsync(proc.Stdin, NemotronFrameType.Init, generation, 0, init, cts.Token).ConfigureAwait(false);
            var ready = await ReadHandshakeAsync(proc, generation, NemotronFrameType.Ready, cts.Token).ConfigureAwait(false);
            var client = new NemotronWorkerClient(proc, generation, NemotronProtocol.ParseJson<NemotronReady>(ready.Payload));
            client._reader = Task.Run(client.ReadLoopAsync);
            return client;
        }
        catch (Exception ex)
        {
            proc.Kill();
            var tail = proc.StderrTail;
            proc.Dispose();
            if (ex is OperationCanceledException && !ct.IsCancellationRequested) throw new TimeoutException("ASR ワーカーの準備が間に合いませんでした", ex);
            if (ex is EndOfStreamException) throw new NemotronProtocolException("ASR ワーカーが準備中に終了しました" + (tail.Count > 0 ? ": " + tail[^1] : ""));
            throw;
        }
    }

    private static async Task<NemotronFrame> ReadHandshakeAsync(INemotronProcess proc, uint generation, NemotronFrameType expected, CancellationToken ct)
    {
        var f = await NemotronProtocol.ReadAsync(proc.Stdout, ct).ConfigureAwait(false);
        if (f.Type == NemotronFrameType.Error)
        {
            var e = NemotronProtocol.ParseJson<NemotronWorkerError>(f.Payload);
            throw new NemotronProtocolException($"ASR ワーカーのエラー ({e.Code}): {e.Message}");
        }
        if (f.Type != expected || f.Generation != generation) throw new NemotronProtocolException($"想定外のフレーム: {f.Type} gen={f.Generation}");
        return f;
    }

    /// <summary>新しいネイティブストリームを作る。前の録音が回収済み（ended 受信済み）であること。</summary>
    public async Task<NemotronRecording> BeginAsync(NemotronBegin options, TimeSpan timeout, CancellationToken ct)
    {
        ThrowIfFaulted();
        if (_active is { IsEnded: false }) throw new InvalidOperationException("前の録音が回収されていません");
        var id = _nextRecordingId++;
        var rec = new NemotronRecording(this, id);
        var begun = new TaskCompletionSource<NemotronBegun>(TaskCreationOptions.RunContinuationsAsynchronously);
        _begun = begun;
        _active = rec;
        await WriteJsonAsync(NemotronFrameType.Begin, id, options, ct).ConfigureAwait(false);
        var info = await WaitOrFaultAsync(begun.Task, timeout, "begin", ct).ConfigureAwait(false);
        rec.Begun = info;
        return rec;
    }

    internal Task WriteJsonAsync<T>(NemotronFrameType type, ulong rec, T value, CancellationToken ct) =>
        WriteAsync(s => NemotronProtocol.WriteJsonAsync(s, type, _generation, rec, value, ct), ct);

    internal Task WriteBytesAsync(NemotronFrameType type, ulong rec, byte[] payload, CancellationToken ct) =>
        WriteAsync(s => NemotronProtocol.WriteAsync(s, type, _generation, rec, payload, ct), ct);

    private async Task WriteAsync(Func<Stream, Task> write, CancellationToken ct)
    {
        ThrowIfFaulted();
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await write(_proc.Stdin).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            FaultCore(new NemotronProtocolException("ASR ワーカーへ書き込めません（終了した可能性）"));
            throw _fault!;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    internal async Task<T> WaitOrFaultAsync<T>(Task<T> task, TimeSpan timeout, string what, CancellationToken ct)
    {
        var done = await Task.WhenAny(task, Task.Delay(timeout, ct)).ConfigureAwait(false);
        if (done == task) return await task.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // 応答しない推論は子ごと回収する。
        FaultCore(new TimeoutException($"ASR ワーカーが {what} に {timeout.TotalSeconds:0.#} 秒以内に応答しません"));
        throw _fault!;
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var f = await NemotronProtocol.ReadAsync(_proc.Stdout, _cts.Token).ConfigureAwait(false);
                var ticks = Stopwatch.GetTimestamp();
                Dispatch(f, ticks);
            }
        }
        catch (EndOfStreamException)
        {
            FaultCore(new NemotronProtocolException("ASR ワーカーが終了しました" + (_proc.StderrTail.Count > 0 ? ": " + _proc.StderrTail[^1] : "")));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            FaultCore(ex);
        }
    }

    private void Dispatch(NemotronFrame f, long ticks)
    {
        if (f.Generation != _generation) throw new NemotronProtocolException($"世代が一致しません ({f.Generation})");
        if (f.Type == NemotronFrameType.Error)
        {
            var e = NemotronProtocol.ParseJson<NemotronWorkerError>(f.Payload);
            if (e.Fatal) throw new NemotronProtocolException($"ASR ワーカーのエラー ({e.Code}): {e.Message}");
            if (_active is { } cur && cur.Id == f.RecordingId && !cur.IsEnded) cur.OnError(ticks, e);
            else Interlocked.Increment(ref _staleDropped);
            return;
        }
        if (f.Type is not (NemotronFrameType.Begun or NemotronFrameType.Ack or NemotronFrameType.Partial or NemotronFrameType.Final or NemotronFrameType.Ended))
            throw new NemotronProtocolException($"想定外のフレーム: {f.Type}");

        var rec = _active;
        if (rec is null || rec.Id != f.RecordingId || (rec.IsEnded && f.Type != NemotronFrameType.Begun))
        {
            Interlocked.Increment(ref _staleDropped); // 終端済み・別の録音の遅延結果
            return;
        }
        if (f.Type == NemotronFrameType.Begun)
        {
            var b = _begun ?? throw new NemotronProtocolException("begun が想定外です");
            _begun = null;
            b.TrySetResult(NemotronProtocol.ParseJson<NemotronBegun>(f.Payload));
            return;
        }
        if (rec.Cancelled)
        {
            // 取消後は ended だけを受ける。残りは捨てる。
            if (f.Type == NemotronFrameType.Ended) rec.OnEnded(NemotronProtocol.ParseJson<NemotronEnded>(f.Payload));
            else Interlocked.Increment(ref _staleDropped);
            return;
        }
        switch (f.Type)
        {
            case NemotronFrameType.Ack: rec.OnAck(ticks, NemotronProtocol.ParseJson<NemotronAck>(f.Payload)); break;
            case NemotronFrameType.Partial: rec.OnPartial(ticks, NemotronProtocol.ParseJson<NemotronPartial>(f.Payload)); break;
            case NemotronFrameType.Final: rec.OnFinal(ticks, NemotronProtocol.ParseJson<NemotronFinal>(f.Payload)); break;
            case NemotronFrameType.Ended: rec.OnEnded(NemotronProtocol.ParseJson<NemotronEnded>(f.Payload)); break;
        }
    }

    /// <summary>子を回収し、以後の操作と未完了の待ちを失敗させる。</summary>
    internal void FaultCore(Exception ex)
    {
        if (Interlocked.CompareExchange(ref _fault, ex, null) is not null) return;
        _proc.Kill();
        _begun?.TrySetException(ex);
        _active?.Fail(ex);
    }

    private void ThrowIfFaulted()
    {
        if (_fault is { } f) throw new NemotronProtocolException("ASR ワーカーは使用できません: " + f.Message);
    }

    /// <summary>モデルを持つ子を回収する（stdin を閉じて EOF で終了させ、待たなければ強制終了）。</summary>
    public async ValueTask DisposeAsync()
    {
        try { _proc.Stdin.Close(); } catch { }
        var exited = await Task.WhenAny(_reader, Task.Delay(2000)).ConfigureAwait(false) == _reader;
        if (!exited) _proc.Kill();
        _cts.Cancel();
        try { await _reader.ConfigureAwait(false); } catch { }
        _proc.Dispose();
        _writeLock.Dispose();
    }
}

/// <summary>1 件の録音（1 つのネイティブストリーム）。音声は連続・1 フレームずつ（前のフレームの ack を待ってから次を送る）。</summary>
internal sealed class NemotronRecording
{
    private readonly NemotronWorkerClient _client;
    private readonly Channel<NemotronEvent> _events = Channel.CreateUnbounded<NemotronEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly List<NemotronStep> _steps = [];
    private readonly TaskCompletionSource<NemotronEnded> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile TaskCompletionSource<bool>? _inFlight;
    private long _inFlightEnd;
    private long _inFlightSentTicks;
    private int _inFlightSamples;
    private long _sent;
    private long _acked;
    private long _finals;
    private long _processed;
    private bool _finishSent;
    private volatile bool _cancelled;

    internal NemotronRecording(NemotronWorkerClient client, ulong id)
    {
        _client = client;
        Id = id;
    }

    public ulong Id { get; }
    public NemotronBegun? Begun { get; internal set; }
    public ChannelReader<NemotronEvent> Events => _events.Reader;
    public long SentSamples => Interlocked.Read(ref _sent);
    public long AckedSamples => Interlocked.Read(ref _acked);
    public bool IsEnded => _ended.Task.IsCompleted;
    internal bool Cancelled => _cancelled;

    public IReadOnlyList<NemotronStep> Steps
    {
        get { lock (_steps) return _steps.ToArray(); }
    }

    /// <summary>次の PCM（1〜5,120 サンプル）。<paramref name="startSample"/> は直前の続きでなければならない。</summary>
    public async Task SendAsync(long startSample, ReadOnlyMemory<float> pcm, CancellationToken ct)
    {
        if (_finishSent || _cancelled) throw new InvalidOperationException("録音は終端済みです");
        if (startSample != _sent) throw new InvalidOperationException($"PCM が連続していません (期待 {_sent}, 実際 {startSample})");
        var payload = NemotronProtocol.BuildAudio(startSample, pcm.Span);
        // 送信済み・未応答の PCM は 1 フレーム: 前の ack が来るまで待つ。
        if (_inFlight is { } prev) await _client.WaitOrFaultAsync(prev.Task, AckTimeout, "ack", ct).ConfigureAwait(false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inFlightEnd = startSample + pcm.Length;
        _inFlightSamples = pcm.Length;
        _inFlightSentTicks = Stopwatch.GetTimestamp();
        _inFlight = tcs;
        Interlocked.Exchange(ref _sent, _inFlightEnd);
        await _client.WriteBytesAsync(NemotronFrameType.Audio, Id, payload, ct).ConfigureAwait(false);
    }

    /// <summary>未応答 PCM の監視値（設計の初期値 3 秒）。</summary>
    public TimeSpan AckTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>末尾まで送り終え、flush と最終結果の回収・ストリーム解放（ended）までを待つ。</summary>
    public async Task<NemotronEnded> FinishAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (_inFlight is { } prev) await _client.WaitOrFaultAsync(prev.Task, AckTimeout, "ack", ct).ConfigureAwait(false);
        _finishSent = true;
        FinishSentTicks = Stopwatch.GetTimestamp();
        await _client.WriteBytesAsync(NemotronFrameType.Finish, Id, [], ct).ConfigureAwait(false);
        return await _client.WaitOrFaultAsync(_ended.Task, timeout, "finish", ct).ConfigureAwait(false);
    }

    public long FinishSentTicks { get; private set; }
    public long EndedTicks { get; private set; }

    /// <summary>
    /// 取消。先に録音 ID を無効化し（以後の結果は捨てる）、短時間で ended が返ればモデルを再利用できる。
    /// 返らなければ子ごと回収して false（クライアントは障害になる）。
    /// </summary>
    public async Task<bool> AbortAsync(TimeSpan grace, CancellationToken ct)
    {
        _cancelled = true;
        if (_ended.Task.IsCompleted) return true;
        try
        {
            await _client.WriteBytesAsync(NemotronFrameType.Abort, Id, [], ct).ConfigureAwait(false);
            await _client.WaitOrFaultAsync(_ended.Task, grace, "abort", ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or NemotronProtocolException)
        {
            return false;
        }
    }

    internal void OnAck(long ticks, NemotronAck ack)
    {
        if (_inFlight is not { } tcs || ack.EndSample != _inFlightEnd) throw new NemotronProtocolException($"ack の位置が不正です ({ack.EndSample})");
        _acked = ack.EndSample;
        lock (_steps) _steps.Add(new NemotronStep(_inFlightSentTicks, ticks, _inFlightSamples, ack.StepUs));
        _inFlight = null;
        tcs.TrySetResult(true);
    }

    internal void OnPartial(long ticks, NemotronPartial p)
    {
        CheckResult(p.Utterance, p.Processed, p.Text, expectedUtterance: _finals + 1);
        _events.Writer.TryWrite(new NemotronPartialEvent(ticks, p));
    }

    internal void OnFinal(long ticks, NemotronFinal f)
    {
        CheckResult(f.Utterance, f.Processed, f.Text, expectedUtterance: _finals + 1);
        _finals++;
        _events.Writer.TryWrite(new NemotronFinalEvent(ticks, f));
    }

    private void CheckResult(long utterance, long processed, string text, long expectedUtterance)
    {
        if (utterance != expectedUtterance) throw new NemotronProtocolException($"発話番号が不正です ({utterance})");
        if (processed < _processed || processed > Interlocked.Read(ref _sent)) throw new NemotronProtocolException($"デコード済み位置が不正です ({processed})");
        if (Encoding.UTF8.GetByteCount(text) > NemotronProtocol.MaxTextBytes) throw new NemotronProtocolException("テキストが大きすぎます");
        _processed = processed;
    }

    internal void OnError(long ticks, NemotronWorkerError e) => _events.Writer.TryWrite(new NemotronErrorEvent(ticks, e));

    internal void OnEnded(NemotronEnded e)
    {
        EndedTicks = Stopwatch.GetTimestamp();
        if (!e.Aborted && !_cancelled && e.Samples != Interlocked.Read(ref _sent)) throw new NemotronProtocolException($"ended のサンプル数が不正です ({e.Samples})");
        _events.Writer.TryComplete();
        _ended.TrySetResult(e);
    }

    internal void Fail(Exception ex)
    {
        _events.Writer.TryComplete(ex);
        _inFlight?.TrySetException(ex);
        _ended.TrySetException(ex);
    }
}
