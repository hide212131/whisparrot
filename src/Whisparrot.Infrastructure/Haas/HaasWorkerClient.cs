using System.Diagnostics;
using System.Text;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Nemotron;

namespace Whisparrot.Infrastructure.Haas;

/// <summary>ワーカーの起動・応答・終了の失敗。<see cref="Code"/> は <see cref="RecoveryCodes"/> の固定コード。メッセージに stderr・パス・音声・本文を含めない。</summary>
internal sealed class HaasWorkerException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}

/// <summary>
/// Haas ワーカー（組み込み CPython ＋ haas_worker.py）のホスト（設計 §3）。起動 → hello → init → ready、区間ごとに
/// begin → audio* → decode → result/error。子 1 個でモデル 1 個、推論は直列。世代（子の寿命）で照合し、
/// 長さ・型・世代・区間・録音 ID・サンプル数が不正、または応答がなければ子を回収して以後を障害にする。
/// </summary>
internal sealed class HaasWorkerClient : IAsyncDisposable
{
    private readonly INemotronProcess _proc;
    private readonly uint _generation;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _decodeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private Task _reader = Task.CompletedTask;
    private Pending? _pending;
    private TaskCompletionSource? _inFlight;
    private Exception? _fault;
    private long _staleDropped;
    private readonly TaskCompletionSource<Exception> _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Pending(ushort segment, ulong recording, int samples)
    {
        public ushort Segment { get; } = segment;
        public ulong Recording { get; } = recording;
        public int Samples { get; } = samples;
        public TaskCompletionSource<HaasResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private HaasWorkerClient(INemotronProcess proc, uint generation, HaasReady ready)
    {
        _proc = proc;
        _generation = generation;
        Ready = ready;
    }

    public HaasReady Ready { get; }
    public uint Generation => _generation;
    public Exception? Fault => _fault;

    /// <summary>障害（子の終了・不正応答・期限）になった時点で完了する。録音中に待機中の子が落ちたことを、次のデコードを待たずに知るために使う。</summary>
    public Task<Exception> Faulted => _faulted.Task;
    public long StaleDropped => Interlocked.Read(ref _staleDropped);

    /// <summary>障害の理由コード（障害でなければ null）。</summary>
    public string? FaultCode => (_fault as HaasWorkerException)?.Code;

    /// <summary>子の終了コード（終了していなければ null）。診断用。</summary>
    public int? ExitCode => _proc.ExitCode;

    /// <summary>起動して ready まで進める。<paramref name="timeout"/>（設計: 30 秒）を超えたら子を回収して <c>haas_not_ready</c>。</summary>
    public static async Task<HaasWorkerClient> StartAsync(IHaasLauncher launcher, HaasRuntimeInfo runtime, HaasInit init, uint generation, TimeSpan timeout, CancellationToken ct)
    {
        INemotronProcess proc;
        try { proc = launcher.Launch(runtime); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new HaasWorkerException(RecoveryCodes.HaasWorkerStartFailed, "Haas ワーカーを起動できませんでした", ex);
        }
        var helloSeen = false;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            cts.CancelAfter(timeout);
            // ネイティブ読み取りはキャンセルできないので、期限が来たら子を落として読み取りを解く。
            await using var reg = cts.Token.Register(proc.Kill);

            await HaasProtocol.WriteJsonAsync(proc.Stdin, HaasFrameType.Hello, 0, generation, 0, new HaasHello(HaasProtocol.Version), cts.Token).ConfigureAwait(false);
            var hello = await ReadHandshakeAsync(proc, generation, HaasFrameType.Hello, cts.Token).ConfigureAwait(false);
            if (HaasProtocol.ParseJson<HaasHello>(hello.Payload).Protocol != HaasProtocol.Version) throw new HaasWorkerException(RecoveryCodes.HaasProtocolError, "プロトコル版が一致しません");
            helloSeen = true;

            await HaasProtocol.WriteJsonAsync(proc.Stdin, HaasFrameType.Init, 0, generation, 0, init, cts.Token).ConfigureAwait(false);
            var ready = await ReadHandshakeAsync(proc, generation, HaasFrameType.Ready, cts.Token).ConfigureAwait(false);
            var client = new HaasWorkerClient(proc, generation, HaasProtocol.ParseJson<HaasReady>(ready.Payload));
            client._reader = Task.Run(client.ReadLoopAsync);
            return client;
        }
        catch (Exception ex)
        {
            proc.Kill();
            proc.Dispose();
            // 期限切れ（準備の期限で子を落とした結果、EOF が先に見えることもある）を最優先で判定する。
            if (cts.IsCancellationRequested && !ct.IsCancellationRequested) throw new HaasWorkerException(RecoveryCodes.HaasNotReady, "Haas ワーカーの準備が間に合いませんでした", ex);
            if (ex is HaasWorkerException) throw;
            if (ex is OperationCanceledException) throw;
            if (ex is EndOfStreamException || ex is IOException)
                throw new HaasWorkerException(helloSeen ? RecoveryCodes.HaasWorkerExit : RecoveryCodes.HaasWorkerStartFailed, "Haas ワーカーが準備中に終了しました", ex);
            if (ex is InvalidDataException) throw new HaasWorkerException(RecoveryCodes.HaasProtocolError, "Haas ワーカーが不正な応答を返しました", ex);
            throw;
        }
    }

    private static async Task<HaasFrame> ReadHandshakeAsync(INemotronProcess proc, uint generation, HaasFrameType expected, CancellationToken ct)
    {
        var f = await HaasProtocol.ReadAsync(proc.Stdout, ct).ConfigureAwait(false);
        if (f.Type == HaasFrameType.Error)
        {
            var e = HaasProtocol.ParseJson<HaasWorkerError>(f.Payload);
            throw new HaasWorkerException(MapWorkerCode(e.Code, init: true), "Haas ワーカーが準備中にエラーを返しました");
        }
        if (f.Type != expected || f.Generation != generation) throw new HaasWorkerException(RecoveryCodes.HaasProtocolError, "想定外のフレームです");
        return f;
    }

    /// <summary>ワーカーの固定エラーコードを診断の理由コードへ。</summary>
    internal static string MapWorkerCode(string? code, bool init) => code switch
    {
        "model_invalid" => RecoveryCodes.HaasModelInvalid,
        "decode_failed" => RecoveryCodes.HaasDecodeFailed,
        "init_failed" => RecoveryCodes.HaasWorkerStartFailed,
        "worker_out_of_memory" => RecoveryCodes.HaasMemoryInsufficient, // メモリ不足は一時的（失敗として数えない）。model_invalid（モデル破損）とは別
        "bad_param" when init => RecoveryCodes.HaasWorkerStartFailed,
        _ => RecoveryCodes.HaasProtocolError,
    };

    /// <summary>
    /// 1 区間を一括デコードする。<paramref name="timeout"/>（設計 §3: <c>max(3 秒, 音声秒数 × 0.5 + 2 秒)</c>）を超えたら子を回収して <c>haas_decode_timeout</c>。
    /// 呼び出しは直列（前の区間の結果を受けてから次を送る）。
    /// </summary>
    public async Task<HaasResult> DecodeAsync(ulong recordingId, ushort segment, ReadOnlyMemory<float> pcm, TimeSpan timeout, CancellationToken ct)
    {
        if (pcm.Length is 0 or > HaasProtocol.MaxSegmentSamples) throw new ArgumentOutOfRangeException(nameof(pcm), "1〜480,000 サンプルの区間のみ");
        ThrowIfFaulted();
        await _decodeLock.WaitAsync(ct).ConfigureAwait(false);
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new Pending(segment, recordingId, pcm.Length);
        try
        {
            ThrowIfFaulted();
            lock (_gate) { _pending = pending; _inFlight = inFlight; }
            await WriteJsonAsync(HaasFrameType.Begin, segment, recordingId, new HaasBegin(pcm.Length), ct).ConfigureAwait(false);
            long off = 0;
            while (off < pcm.Length)
            {
                var n = (int)Math.Min(HaasProtocol.AudioFrameSamples, pcm.Length - off);
                var payload = HaasProtocol.BuildAudio(off, pcm.Span.Slice((int)off, n));
                await WriteBytesAsync(HaasFrameType.Audio, segment, recordingId, payload, ct).ConfigureAwait(false);
                off += n;
            }
            await WriteBytesAsync(HaasFrameType.Decode, segment, recordingId, [], ct).ConfigureAwait(false);
            return await WaitOrFaultAsync(pending.Completion.Task, timeout, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) { if (ReferenceEquals(_pending, pending)) _pending = null; _inFlight = null; }
            inFlight.TrySetResult();
            _decodeLock.Release();
        }
    }

    /// <summary>
    /// 録音の取消。進行中のデコードがあれば最大 <paramref name="grace"/>（設計: 2 秒）だけ完了を待つ（結果は呼び出し側が捨てる）。
    /// 完了しなければ子を回収して false（クライアントは障害になる）。進行中のデコードがなければ宣言済みの区間を捨てさせて true。
    /// </summary>
    public async Task<bool> AbortAsync(TimeSpan grace, CancellationToken ct)
    {
        TaskCompletionSource? inFlight;
        lock (_gate) inFlight = _inFlight;
        if (_fault is not null) return false;
        if (inFlight is { Task.IsCompleted: false })
        {
            var done = await Task.WhenAny(inFlight.Task, Task.Delay(grace, ct)).ConfigureAwait(false) == inFlight.Task;
            if (!done)
            {
                FaultCore(new HaasWorkerException(RecoveryCodes.HaasDecodeTimeout, "取消の間にデコードが終わりませんでした"));
                return false;
            }
        }
        try
        {
            await WriteBytesAsync(HaasFrameType.Abort, 0, 0, [], ct).ConfigureAwait(false);
            return true;
        }
        catch (HaasWorkerException) { return false; }
    }

    private Task WriteJsonAsync<T>(HaasFrameType type, ushort segment, ulong rec, T value, CancellationToken ct) =>
        WriteAsync(s => HaasProtocol.WriteJsonAsync(s, type, segment, _generation, rec, value, ct), ct);

    private Task WriteBytesAsync(HaasFrameType type, ushort segment, ulong rec, byte[] payload, CancellationToken ct) =>
        WriteAsync(s => HaasProtocol.WriteAsync(s, type, segment, _generation, rec, payload, ct), ct);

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
            FaultCore(new HaasWorkerException(RecoveryCodes.HaasWorkerExit, "Haas ワーカーへ書き込めません", ex));
            throw _fault!;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<T> WaitOrFaultAsync<T>(Task<T> task, TimeSpan timeout, CancellationToken ct)
    {
        var done = await Task.WhenAny(task, Task.Delay(timeout, ct)).ConfigureAwait(false);
        if (done == task) return await task.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        FaultCore(new HaasWorkerException(RecoveryCodes.HaasDecodeTimeout, "Haas ワーカーが時間内に応答しません"));
        throw _fault!;
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var f = await HaasProtocol.ReadAsync(_proc.Stdout, _cts.Token).ConfigureAwait(false);
                Dispatch(f);
            }
        }
        catch (EndOfStreamException)
        {
            FaultCore(new HaasWorkerException(RecoveryCodes.HaasWorkerExit, "Haas ワーカーが終了しました"));
        }
        catch (OperationCanceledException) { }
        catch (HaasWorkerException ex)
        {
            FaultCore(ex);
        }
        catch (InvalidDataException ex)
        {
            FaultCore(new HaasWorkerException(RecoveryCodes.HaasProtocolError, "Haas ワーカーが不正な応答を返しました", ex));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            FaultCore(new HaasWorkerException(RecoveryCodes.HaasWorkerExit, "Haas ワーカーが終了しました", ex));
        }
    }

    private void Dispatch(HaasFrame f)
    {
        if (f.Type == HaasFrameType.Error)
        {
            var e = HaasProtocol.ParseJson<HaasWorkerError>(f.Payload);
            var code = MapWorkerCode(e.Code, init: false);
            if (e.Fatal) throw new HaasWorkerException(code, "Haas ワーカーが致命的なエラーを返しました");
            Pending? p;
            lock (_gate) p = _pending;
            if (p is not null && p.Segment == f.Segment && p.Recording == f.RecordingId && f.Generation == _generation) p.Completion.TrySetException(new HaasWorkerException(code, "Haas ワーカーがデコードに失敗しました"));
            else Interlocked.Increment(ref _staleDropped);
            return;
        }
        if (f.Type != HaasFrameType.Result) throw new HaasWorkerException(RecoveryCodes.HaasProtocolError, "想定外のフレームです");
        if (f.Generation != _generation) throw new HaasWorkerException(RecoveryCodes.HaasProtocolError, "世代が一致しません");
        Pending? pending;
        lock (_gate) pending = _pending;
        if (pending is null || pending.Segment != f.Segment || pending.Recording != f.RecordingId)
        {
            Interlocked.Increment(ref _staleDropped); // 取消済みの録音・終端済みの区間への遅延結果
            return;
        }
        var r = HaasProtocol.ParseJson<HaasResult>(f.Payload);
        if (r.Samples != pending.Samples || r.DecodeUs < 0 || Encoding.UTF8.GetByteCount(r.Text ?? "") > HaasProtocol.MaxTextBytes)
            throw new HaasWorkerException(RecoveryCodes.HaasProtocolError, "結果が不正です");
        pending.Completion.TrySetResult(r with { Text = r.Text ?? "" });
    }

    /// <summary>子を回収し、以後の操作と未完了の待ちを失敗させる。</summary>
    internal void FaultCore(Exception ex)
    {
        if (Interlocked.CompareExchange(ref _fault, ex, null) is not null) return;
        _proc.Kill();
        Pending? p;
        lock (_gate) p = _pending;
        p?.Completion.TrySetException(ex);
        _faulted.TrySetResult(ex); // 子の回収と待ちの失敗が済んでから知らせる（録音の障害化はその後）
    }

    private void ThrowIfFaulted()
    {
        if (_fault is HaasWorkerException h) throw new HaasWorkerException(h.Code, h.Message);
        if (_fault is { } f) throw new HaasWorkerException(RecoveryCodes.HaasWorkerExit, "Haas ワーカーは使用できません", f);
    }

    /// <summary>子を回収する（stdin を閉じて EOF で終了させ、待っても戻らなければ強制終了）。</summary>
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
