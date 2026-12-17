using System.Diagnostics;
using Whisparrot.Core.Settings;

namespace Whisparrot.Core;

/// <summary>
/// エンジンモード（docs/design-voice-composition.md の P2）。ストリーミングの区間経路（連続録音 → 固定秒数の区間 → 認識 → 整文）をそのまま使い（Nemotron を選んでいて使えるときは、固定秒数の区間の代わりに発話確定ごとの区間。SessionCoordinator.Continuous.cs）、
/// 区間結果を貼り付けではなく <see cref="ISegmentSink"/> へ出す。原文は区間順にそろえて整文の開始より前に送り、整文は対応する原文の後に区間順を問わず送る。
/// 投入・前景取得・クリップボードは通らない。
/// </summary>
public sealed partial class SessionCoordinator
{
    private sealed record EngineBeginEvt(ISegmentSink Sink, PolishContext? Context, string? SessionId) : Evt;

    /// <summary>区間テキストの上限（UTF-8、設計 §2.1）。超えた原文は認識失敗、超えた整文は整文失敗として扱う。</summary>
    internal const int MaxSegmentTextBytes = 32 * 1024;

    private sealed record EnginePreparedEvt(long Id, bool Ok) : Evt;

    /// <summary>エンジンの区間長（秒）。ローカル認識は専用の設定（既定 12 秒、明示は 4〜20）、クラウドは共有の <see cref="StreamingSettings.IntervalSeconds"/>。</summary>
    internal static int EngineIntervalSeconds(StreamingSettings cfg, RecognitionEngine engine) =>
        engine == RecognitionEngine.Local
            ? cfg.EffectiveLocalIntervalSeconds
            : cfg.IntervalSeconds;

    /// <summary>
    /// エンジンモードで録音を始める。待機中でなければ、または開始できなければ <see cref="ISegmentSink.SessionEnded"/>（<c>session.start</c> なし）で失敗を返す。
    /// 停止は <see cref="Stop"/>、取消は <see cref="Cancel"/>。ストリーミング設定の ON/OFF には従わず、区間の秒数だけを使う。
    /// </summary>
    /// <param name="context">録音開始時の文書文脈。文脈の送信許可は呼び出し側（Hane）が判断済みで、渡されたものを設定済みの整文へだけ載せる。</param>
    /// <param name="sessionId">診断ログの <c>session_id</c> に使う、Hane が発行した voice/1 の sessionId（本文ではない固定形式の識別子）。省略時は録音ごとに採番する。</param>
    public void BeginCapture(ISegmentSink sink, PolishContext? context = null, string? sessionId = null) => Post(new EngineBeginEvt(sink, context, sessionId));

    private void OnEngineBegin(EngineBeginEvt e)
    {
        var sink = e.Sink;
        var logId = e.SessionId ?? Guid.NewGuid().ToString("N");
        if (_state != SessionState.Idle)
        {
            LogEngineReject(logId, RecoveryCodes.EngineBusy); // 進行中のセッションの記録先は変えない
            sink.SessionEnded(EndStatus.Failed, 0, VoiceCodes.EngineFailed);
            return;
        }
        _logComponent = "engine";
        _curLogId = logId;
        _curStartTs = Stopwatch.GetTimestamp();

        // 連続認識（Nemotron）を選んでいて使えるならそれを、使用不能な回だけ Whisper を使う（設定は書き換えず、クラウドへも送らない）。
        var setup = PrepareRecognition();
        if (setup is not RecognitionSetup.Ready recognize)
        {
            Log("session", "begin_rejected", reason: RecoveryCodes.RecognitionUnavailable);
            sink.SessionEnded(EndStatus.Failed, 0, VoiceCodes.RecognitionFailed);
            return;
        }
        if (_recorder is not IStreamingRecorder streaming)
        {
            Log("session", "begin_rejected", reason: VoiceCodes.EngineFailed);
            sink.SessionEnded(EndStatus.Failed, 0, VoiceCodes.EngineFailed);
            return;
        }

        StreamingSettings cfg;
        try { cfg = _streamingSettings?.Invoke() ?? StreamingSettings.Default; }
        catch { cfg = StreamingSettings.Default; }
        var interval = EngineIntervalSeconds(cfg, recognize.Engine); // 録音開始時に固定する

        var polish = PreparePolish();
        System.Threading.Channels.ChannelReader<PcmFrame> reader;
        if (recognize.Continuous is { } logged) logged.SessionLogId = logId; // 認識器の診断も voice/1 の sessionId で記録する
        _sessionId++;
        try
        {
            reader = streaming.StartStreaming();
        }
        catch
        {
            SafeCancelRecorder();
            Log("session", "begin_rejected", reason: VoiceCodes.MicrophoneUnavailable);
            sink.SessionEnded(EndStatus.Failed, 0, VoiceCodes.MicrophoneUnavailable);
            return;
        }

        _stopping = false;
        _recognize = recognize;
        _target = null;
        _polish = polish;
        var cts = new CancellationTokenSource();
        var cold = false;
        var run = new StreamRun(_sessionId, cts, recognize, polish as PolishSetup.Ready, null!, StreamingLimits)
        {
            Recorder = streaming,
            Sink = sink,
            Context = e.Context,
            Cont = recognize.Continuous is { } continuous ? NewContRun(continuous, cts, out cold) : null,
        };
        _stream = run;
        SetState(SessionState.Recording);
        sink.SessionStarted(); // ウォームアップ中も録音の開始は通知する
        Log("recording", "started");
        if (recognize.Fallback is { } fallback) Log("recognizer", "fallback", reason: fallback.Code); // 選んだ認識が使えず、この回だけ Whisper
        PerfTrace.Emit("session.capture_begin", fields: new() { ["interval_s"] = interval, ["local"] = recognize.Engine == RecognitionEngine.Local ? 1 : 0, ["continuous"] = run.Cont is null ? 0 : 1 });
        if (run.Cont is not null)
        {
            LaunchContinuous(run, reader, cold);
            return;
        }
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
        Log("recognizer", e.Ok ? "prepared" : "prepare_failed", reason: e.Ok ? null : VoiceCodes.RecognitionFailed, queueDepth: run.Reprepared ? 1 : 0);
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
        Log("recognizer", "fault", reason: VoiceCodes.RecognitionFailed, queueDepth: run.Reprepared ? 1 : 0);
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
        ClearLive();
        _sessionId++;
        Log("stream", "failed", reason: code, seq: run.SentSeq);
        LogSummary(run);
        run.Sink!.SessionEnded(EndStatus.Failed, run.SentSeq, code);
        SetState(SessionState.Idle);
    }

    /// <summary>セッション開始前の拒否（別セッション進行中）を、進行中のセッションの記録先を変えずに残す。</summary>
    private void LogEngineReject(string sessionId, string reason)
    {
        try { Diagnostics.Write(new DiagnosticEntry("engine", sessionId, 0, "session", "begin_rejected", reason)); }
        catch { /* 診断の失敗で録音を止めない */ }
    }

    /// <summary>区間として数えた失敗・無音・整文フォールバックの件数（completed でも残す）。0 件の項目は書かない。</summary>
    private void LogSummary(StreamRun run)
    {
        if (run.Sink is null) return;
        if (run.Dropped > 0) Log("summary", "raw_failed", queueDepth: run.Dropped);
        if (run.Empty > 0) Log("summary", "silent", queueDepth: run.Empty);
        if (run.PolishFallbacks > 0) Log("summary", "polish_fallback", queueDepth: run.PolishFallbacks);
    }

    private long ElapsedMs(long ts) => (long)Math.Max(0, (Now() - ts) * 1000.0 / Stopwatch.Frequency);

    /// <summary>エンジンモードの区間ごとの診断（区間番号・各段の待ち時間つき。本文は含めない）。エンジン以外では何もしない。</summary>
    private void LogSeg(StreamRun run, string stage, string outcome, Seg s, string? reason = null, string? deadlineKind = null, long? budgetMs = null, int? queueDepth = null)
    {
        if (run.Sink is null) return;
        Log(stage, outcome, reason, s.Seq, deadlineKind: deadlineKind, budgetMs: budgetMs, stageMs: ElapsedMs(s.ConfirmedTs), queueDepth: queueDepth);
    }

    private void ScheduleEngine(StreamRun run)
    {
        CheckContinuousDeadline(run);
        CheckDeadlines(run);
        EmitRaws(run);        // 原文は整文の開始より前に送る
        StartPolishes(run);
        StartRecognitions(run);
        EmitPolished(run);
        TryFinishEngine(run);
    }

    /// <summary>原文を連番順に送る。先頭が認識待ちなら、後続が先に完了していても待つ（有界バッファは区間の滞留上限が担う）。</summary>
    private void EmitRaws(StreamRun run)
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
                    LogSeg(run, "raw", "emitted", s); // 区間確定から原文の送出までの待ち（先頭の認識待ちを含む）
                    sink.RawSegment(s.Seq, RawStatus.Ok, s.Raw, run.Polish is not null, null);
                    if (run.Polish is null) run.Segs.Remove(s.Seq);
                    break;
            }
            run.SentSeq = run.NextSeq;
            run.NextSeq++;
        }
    }

    /// <summary>整文の結果を、原文を送り終えた区間について送る（区間順は問わない）。失敗は原文のまま。</summary>
    private void EmitPolished(StreamRun run)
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
        // 回収期限で未確定の音声を打ち切った録音は、認識器の回収（abort の猶予）を待たずに終端する。確定済みの区間はすべて送り終えている。
        var cut = run.Cont is { DrainIncomplete: true };
        if (!(run.IntakeEnded || cut) || run.Segs.Count > 0 || run.NextSeq <= run.LastSeq) return;
        _stream = null;
        try { run.Cts.Cancel(); } catch (ObjectDisposedException) { }
        ClearLive();
        // 欠落・遅れの上限や回収期限で未確定の音声を打ち切った録音は、確定済みの区間を送り終えたうえで失敗として終える。
        Log("stream", run.EndCode is null ? "completed" : "failed", reason: run.EndCode, seq: run.SentSeq);
        LogSummary(run);
        run.Sink!.SessionEnded(run.EndCode is null ? EndStatus.Completed : EndStatus.Failed, run.SentSeq, run.EndCode);
        SetState(SessionState.Idle);
    }
}
