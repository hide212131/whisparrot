using Whisparrot.Core.Settings;

namespace Whisparrot.Core;

/// <summary>
/// エンジンモード（docs/design-voice-composition.md の P2）。ストリーミングの区間経路（連続録音 → 固定秒数の区間 → 認識 → 整文）をそのまま使い、
/// 区間結果を貼り付けではなく <see cref="ISegmentSink"/> へ出す。原文は区間順にそろえて整文の開始より前に送り、整文は対応する原文の後に区間順を問わず送る。
/// 投入・前景取得・クリップボードは通らない。
/// </summary>
public sealed partial class SessionCoordinator
{
    private sealed record EngineBeginEvt(ISegmentSink Sink, PolishContext? Context) : Evt;

    /// <summary>区間テキストの上限（UTF-8、設計 §2.1）。超えた原文は認識失敗、超えた整文は整文失敗として扱う。</summary>
    internal const int MaxSegmentTextBytes = 32 * 1024;

    private sealed record EnginePreparedEvt(long Id, bool Ok) : Evt;

    /// <summary>エンジンの区間長（秒）。ローカル認識は専用の設定（既定 12 秒、明示は 4〜20）、クラウドは共有の <see cref="StreamingSettings.IntervalSeconds"/>。</summary>
    internal static int EngineIntervalSeconds(StreamingSettings cfg, RecognitionEngine engine) =>
        engine == RecognitionEngine.Local
            ? Math.Clamp(cfg.LocalIntervalSeconds ?? StreamingSettings.DefaultLocalIntervalSeconds, StreamingSettings.MinIntervalSeconds, StreamingSettings.MaxIntervalSeconds)
            : cfg.IntervalSeconds;

    /// <summary>
    /// エンジンモードで録音を始める。待機中でなければ、または開始できなければ <see cref="ISegmentSink.SessionEnded"/>（<c>session.start</c> なし）で失敗を返す。
    /// 停止は <see cref="Stop"/>、取消は <see cref="Cancel"/>。ストリーミング設定の ON/OFF には従わず、区間の秒数だけを使う。
    /// </summary>
    /// <param name="context">録音開始時の文書文脈。文脈の送信許可は呼び出し側（Hane）が判断済みで、渡されたものを設定済みの整文へだけ載せる。</param>
    public void BeginCapture(ISegmentSink sink, PolishContext? context = null) => Post(new EngineBeginEvt(sink, context));

    private void OnEngineBegin(EngineBeginEvt e)
    {
        var sink = e.Sink;
        if (_state != SessionState.Idle) { sink.SessionEnded(EndStatus.Failed, 0, VoiceCodes.EngineFailed); return; }

        var setup = PrepareRecognition();
        if (setup is not RecognitionSetup.Ready recognize)
        {
            sink.SessionEnded(EndStatus.Failed, 0, VoiceCodes.RecognitionFailed);
            return;
        }
        if (_recorder is not IStreamingRecorder streaming)
        {
            sink.SessionEnded(EndStatus.Failed, 0, VoiceCodes.EngineFailed);
            return;
        }

        StreamingSettings cfg;
        try { cfg = _streamingSettings?.Invoke() ?? StreamingSettings.Default; }
        catch { cfg = StreamingSettings.Default; }
        var interval = EngineIntervalSeconds(cfg, recognize.Engine); // 録音開始時に固定する

        var polish = PreparePolish();
        System.Threading.Channels.ChannelReader<PcmFrame> reader;
        _sessionId++;
        try
        {
            reader = streaming.StartStreaming();
        }
        catch
        {
            SafeCancelRecorder();
            sink.SessionEnded(EndStatus.Failed, 0, VoiceCodes.MicrophoneUnavailable);
            return;
        }

        _stopping = false;
        _recognize = recognize;
        _target = null;
        _polish = polish;
        var run = new StreamRun(_sessionId, new CancellationTokenSource(), recognize, polish as PolishSetup.Ready, null!, StreamingLimits)
        {
            Recorder = streaming,
            Sink = sink,
            Context = e.Context,
        };
        _stream = run;
        SetState(SessionState.Recording);
        sink.SessionStarted();
        PerfTrace.Emit("session.capture_begin", fields: new() { ["interval_s"] = interval, ["local"] = recognize.Engine == RecognitionEngine.Local ? 1 : 0 });
        _ = Task.Run(() => PumpAsync(run, reader, SegmentSplitter.ForSeconds(interval)));
        _ = Task.Run(() => TickAsync(run));
        if (recognize.WarmUpAsync is { } warmUp)
        {
            run.Preparing = true; // 準備ができるまで区間は待機する
            _ = Task.Run(() => PrepareAsync(run, warmUp));
        }
    }

    /// <summary>認識の準備（ローカルは子プロセスの起動・モデル読み込み・推論状態の初期化）を録音と並行して進める。準備できなければ認識失敗でセッションを終える。</summary>
    private async Task PrepareAsync(StreamRun run, Func<CancellationToken, Task> warmUp)
    {
        try
        {
            await warmUp(run.Cts.Token).ConfigureAwait(false);
            Post(new EnginePreparedEvt(run.Id, true));
        }
        catch (OperationCanceledException) when (run.Cts.IsCancellationRequested) { }
        catch { Post(new EnginePreparedEvt(run.Id, false)); }
    }

    private void OnEnginePrepared(EnginePreparedEvt e)
    {
        if (_stream is not { Sink: not null } run || run.Id != e.Id) return;
        PerfTrace.Emit("recognizer.prepared", fields: new() { ["ok"] = e.Ok ? 1 : 0, ["again"] = run.Reprepared ? 1 : 0 });
        if (!e.Ok) { EndEngineFailed(run, VoiceCodes.RecognitionFailed); return; }
        run.Preparing = false;
        ScheduleStream(run);
    }

    /// <summary>
    /// ローカル認識の子が回収対象になった（監視期限・EOF・プロトコル不整合・復元不能なエラー）。該当区間は失敗で終端済み。
    /// セッション中に一度だけ再準備し（失敗した GPU は認識側が CPU へ切り替える）、再準備後にまた回収を要した場合は継続不能として終える。
    /// 通常停止のドレイン期限に達していれば再起動せず、残りは期限で終端する。呼び出し側がスケジューラーを続けてよいときだけ true。
    /// </summary>
    private bool HandleLocalFault(StreamRun run)
    {
        if (run.Reprepared)
        {
            EndEngineFailed(run, VoiceCodes.RecognitionFailed);
            return false;
        }
        if (run.FlushDeadlineTs != 0 && Now() >= run.FlushDeadlineTs)
        {
            run.Preparing = true; // 再起動しない。待機中の区間はこの Tick で期限切れとして終端する
            return true;
        }
        run.Reprepared = true;
        run.Preparing = true;
        var warmUp = run.Recognize.WarmUpAsync ?? (_ => Task.CompletedTask);
        _ = Task.Run(() => PrepareAsync(run, warmUp));
        return true;
    }

    /// <summary>エンジンモードのセッションを、継続できない障害として打ち切って失敗で終える。未確定分は Hane が破棄する。</summary>
    private void EndEngineFailed(StreamRun run, string code)
    {
        SafeCancelRecorder();
        _stopping = false;
        _stream = null;
        CancelRun(run);
        _sessionId++;
        run.Sink!.SessionEnded(EndStatus.Failed, run.SentSeq, code);
        SetState(SessionState.Idle);
    }

    private void ScheduleEngine(StreamRun run)
    {
        CheckDeadlines(run);
        EmitRaws(run);        // 原文は整文の開始より前に送る
        StartPolishes(run);
        StartRecognitions(run);
        EmitPolished(run);
        TryFinishEngine(run);
    }

    /// <summary>原文を連番順に送る。先頭が認識待ちなら、後続が先に完了していても待つ（有界バッファは区間の滞留上限が担う）。</summary>
    private static void EmitRaws(StreamRun run)
    {
        var sink = run.Sink!;
        while (run.Segs.TryGetValue(run.NextSeq, out var s))
        {
            switch (s.State)
            {
                case SegState.Queued or SegState.Recognizing:
                    return;
                case SegState.Silent:
                    sink.RawSegment(s.Seq, RawStatus.Silent, null, false, null);
                    run.Segs.Remove(s.Seq);
                    break;
                case SegState.Dropped:
                    sink.RawSegment(s.Seq, RawStatus.Failed, null, false, s.Code ?? VoiceCodes.RecognitionFailed);
                    run.Segs.Remove(s.Seq);
                    break;
                default:
                    s.RawSent = true;
                    PerfTrace.Emit("raw.emit", fields: new() { ["seq"] = s.Seq });
                    sink.RawSegment(s.Seq, RawStatus.Ok, s.Raw, run.Polish is not null, null);
                    if (run.Polish is null) run.Segs.Remove(s.Seq);
                    break;
            }
            run.SentSeq = run.NextSeq;
            run.NextSeq++;
        }
    }

    /// <summary>整文の結果を、原文を送り終えた区間について送る（区間順は問わない）。失敗は原文のまま。</summary>
    private static void EmitPolished(StreamRun run)
    {
        var sink = run.Sink!;
        foreach (var s in run.Segs.Values.ToArray())
        {
            if (!s.RawSent || s.State != SegState.Ready) continue;
            if (s.RawFallback) sink.PolishedSegment(s.Seq, null, s.PolishCode ?? VoiceCodes.PolishFailed);
            else sink.PolishedSegment(s.Seq, s.Final, null);
            run.Segs.Remove(s.Seq);
        }
    }

    private void TryFinishEngine(StreamRun run)
    {
        if (!run.IntakeEnded || run.Segs.Count > 0 || run.NextSeq <= run.LastSeq) return;
        _stream = null;
        try { run.Cts.Cancel(); } catch (ObjectDisposedException) { }
        run.Sink!.SessionEnded(EndStatus.Completed, run.SentSeq, null);
        SetState(SessionState.Idle);
    }
}
