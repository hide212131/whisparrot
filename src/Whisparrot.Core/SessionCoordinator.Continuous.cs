using System.Threading.Channels;

namespace Whisparrot.Core;

/// <summary>
/// 連続認識（docs/design-nemotron-engine.md §1・§2、Nemotron フェーズ 2・3）。録音を続けたまま PCM を認識器（<see cref="IContinuousRecognizer"/>）へ流し、
/// 発話の確定結果（final）1 件を 1 区間として、ストリーミングの区間経路（整文 → 順序付き投入 → 回収）へ直接登録する。
/// エンジンモード（voice/1、<see cref="BeginCapture"/>）も同じ取り込み・送り手を使い、区間の出力先だけが <see cref="ISegmentSink"/>（確定原文を連番つきで先に、整文を後で）になる。
/// 暫定文はピルの表示だけに使い、区間台帳にも外部にも出さない。確定した本文は登録の時点で回収へ載せる（信頼性フェーズ 1 の規則）。
/// <para>
/// 遅れの扱い（設計 §1）: 録音チャンネルを常時読む取り込みと、認識器へ送る送り手を分ける。録音位置と認識済み位置の差が認識待ちの PCM で、
/// 準備中・負荷時はこの差が 32 秒（<see cref="StreamingLimits.ContinuousBuffer"/>）まで溜まる。差が 3 秒を超える間はピルに「遅れ」を示し、16 秒で一度だけ警告し、
/// 32 秒に達したら録音を止めてそこまでを入力する（欠落位置より前の確定だけを採用する）。停止後の認識の回収は、通常 25 秒、準備中・追いつき中は 32 秒が上限で、
/// 超えた未確定の音声は明示して終える。ワーカーの障害ではセッション内の再開をせず、確定済みの区間だけを入力して終える。
/// </para>
/// </summary>
public sealed partial class SessionCoordinator
{
    private sealed record ContFinalEvt(long Id, string Text, bool Forced) : Evt;
    private sealed record ContPartialEvt(long Id, string Text) : Evt;
    private sealed record ContNoteEvt(long Id, RecognitionNote Note, double LagSeconds, bool Warn) : Evt;
    private sealed record ContFailedEvt(long Id, string Code, string Message) : Evt;
    private sealed record ContLostEvt(long Id, string Code, string Message) : Evt;

    /// <summary>認識器へ 1 回で送る PCM（320 ms、5,120 サンプル）。</summary>
    internal const int ContinuousChunkSamples = 5120;

    private const double BehindSeconds = 3.0;
    private const double CaughtUpSeconds = 1.0;
    private const double PreparingShownSeconds = 0.5;

    /// <summary>連続認識の録音 1 回分の状態。取り込み・送り手・結果の読み手（別スレッド）が使う欄は <see cref="Gate"/> かインターロックで守る。</summary>
    private sealed class ContRun(IContinuousRecognizer recognizer, CancellationTokenSource drain, bool startedCold)
    {
        public IContinuousRecognizer Recognizer { get; } = recognizer;
        public CancellationTokenSource Drain { get; } = drain;
        public bool StartedCold { get; } = startedCold;
        public object Gate { get; } = new();
        public Channel<PcmFrame> Queue { get; } = Channel.CreateUnbounded<PcmFrame>(new UnboundedChannelOptions { SingleReader = true });
        public long Captured;                 // 取り込んだ録音位置（サンプル）
        public long Acked;                    // 認識器が受け入れた位置
        public volatile bool Began;
        public volatile bool Closed;          // 取り込みを閉じた（欠落・遅れの上限・障害）。以降のフレームは捨てる
        public bool CaughtUp;
        public RecognitionNote Note;          // 取り込み・送り手側が計算した現在の注記（Gate で保護）
        public bool LagWarned;
        public Exception? ConsumerError;

        // ループスレッドだけが触る欄
        public RecognitionNote LiveNote;
        public string? Partial;
        public bool Failed;
        public bool DrainIncomplete;
        public bool LimitNotified;
        public bool OverloadNotified;
        public int Finals;
        public string LastRaw = "";          // 直前に確定した原文の末尾（整文の読み取り専用の文脈）
    }

    private LiveRecognition _live = LiveRecognition.None;

    /// <summary>認識の状況（注記と暫定文）が変わった。ループスレッドから呼ばれる。UI 側でディスパッチすること。</summary>
    public event Action<LiveRecognition>? LiveChanged;

    public LiveRecognition Live => _live;

    private void SetLive(LiveRecognition live)
    {
        if (_live == live) return;
        _live = live;
        try { LiveChanged?.Invoke(live); } catch { /* UI の例外でセッションを止めない */ }
    }

    private void PublishLive(StreamRun run)
    {
        if (run.Cont is { } c) SetLive(new LiveRecognition(c.LiveNote, c.Partial, c.Recognizer.EngineId));
    }

    // ── 開始 ──

    /// <summary>
    /// 連続認識で録音を始める。連続認識が選ばれていなければ false で従来の経路へ進む。Hane 連携が有効な録音は、この回だけ Whisper へ切り替える
    /// （<paramref name="fallback"/> に理由を入れて false）。開始できなかったときは通知して true を返す（録音しない）。
    /// </summary>
    private bool TryBeginContinuous(RecognitionSetup.Ready recognize, IInjectTarget? target, ref RecognitionFallback? fallback)
    {
        if (recognize.Continuous is not { } continuous) return false;
        if (_recorder is not IStreamingRecorder streaming) return false;
        if (HaneLinkReady())
        {
            // 連続認識の確定原文を Hane の一括投入へ渡す経路は未接続。選択は変えず、この回だけ Whisper で認識する。
            if (recognize.BatchProblem?.Invoke() is { } problem)
            {
                Notify(NoticeKind.Error, $"Hane 連携中は {continuous.DisplayName} を使えず、Whisper も準備できていません（{problem}）");
                return true;
            }
            fallback = new RecognitionFallback($"Hane 連携中は {continuous.DisplayName} を使えないため、今回は Whisper で認識します", continuous.HaneLinkedCode);
            return false;
        }
        if (target is null)
        {
            Notify(NoticeKind.Error, "連続認識の入力先を記録できませんでした。入力先のウィンドウを選んでから始めてください");
            return true;
        }

        var polish = PreparePolish();
        var limits = StreamingLimits;
        ChannelReader<PcmFrame> reader;
        try
        {
            reader = streaming.StartStreaming();
        }
        catch (Exception ex)
        {
            SafeCancelRecorder();
            Notify(NoticeKind.Error, ex is RecorderException ? ex.Message : "マイクを開始できませんでした");
            return true;
        }

        _stopping = false;
        _recognize = recognize;
        _target = null;
        _polish = polish;
        if (polish is PolishSetup.Unconfigured u)
            Notify(NoticeKind.Warning, $"整文の設定が未完了のため、そのまま入力します（{u.Reason}）");

        var cts = new CancellationTokenSource();
        var run = new StreamRun(_sessionId, cts, recognize, polish as PolishSetup.Ready, target, limits) { Recorder = streaming, Cont = NewContRun(continuous, cts, out var cold) };
        _stream = run;
        SetState(SessionState.Recording);
        LaunchContinuous(run, reader, cold);
        return true;
    }

    private static ContRun NewContRun(IContinuousRecognizer continuous, CancellationTokenSource cts, out bool cold)
    {
        cold = continuous.Status.State != ContinuousState.Ready;
        return new ContRun(continuous, CancellationTokenSource.CreateLinkedTokenSource(cts.Token), cold);
    }

    /// <summary>取り込み・送り手・期限の監視を始める。単体とエンジンモードで共通（区間の出力先だけが違う）。</summary>
    private void LaunchContinuous(StreamRun run, ChannelReader<PcmFrame> reader, bool cold)
    {
        var cont = run.Cont!;
        Log("recognizer", cold ? $"{cont.Recognizer.EngineId}_cold" : $"{cont.Recognizer.EngineId}_ready");
        PerfTrace.Emit("session.continuous_begin", fields: new() { ["cold"] = cold ? 1 : 0 });
        if (cold) { cont.Note = cont.LiveNote = RecognitionNote.Preparing; SetLive(new LiveRecognition(RecognitionNote.Preparing, null, cont.Recognizer.EngineId)); }
        else if (cont.Recognizer.AnnouncesActive) SetLive(new LiveRecognition(RecognitionNote.None, null, cont.Recognizer.EngineId));

        _ = Task.Run(() => ContinuousIntakeAsync(run, reader));
        _ = Task.Run(() => ContinuousSendAsync(run));
        _ = Task.Run(() => TickAsync(run));
    }

    /// <summary>連続認識が使えず（または使わず）この回だけ別の認識で始めたことを、通知・診断ログ・ピルへ示す。</summary>
    private void AnnounceFallback(RecognitionFallback? fallback)
    {
        if (fallback is null) return;
        Notify(NoticeKind.Warning, fallback.Notice);
        Log("recognizer", "fallback", reason: fallback.Code);
        SetLive(new LiveRecognition(RecognitionNote.WhisperFallback, null, fallback.Engine));
    }

    // ── 取り込み（録音チャンネルを常時読む。準備中・遅れの間は認識待ちとして溜める）──

    private async Task ContinuousIntakeAsync(StreamRun run, ChannelReader<PcmFrame> reader)
    {
        var c = run.Cont!;
        var maxSamples = (long)(run.Limits.MaxRecording.TotalSeconds * PcmAudio.SampleRate);
        var cap = (long)(run.Limits.ContinuousBuffer.TotalSeconds * PcmAudio.SampleRate);
        long expected = 0;
        var limitHit = false;
        try
        {
            await foreach (var frame in reader.ReadAllAsync(run.Cts.Token).ConfigureAwait(false))
            {
                if (c.Closed) continue; // 閉じた後も読み続け、録音側のチャンネルを詰まらせない
                var samples = frame.Samples;
                var start = frame.StartSample;
                if (start < expected)
                {
                    var skip = expected - start;
                    if (skip >= samples.Length) continue;
                    samples = samples[(int)skip..];
                    start = expected;
                }
                else if (start > expected)
                {
                    // 録音側が取り込みを省いた（サンプル飛び）。連続した認識ストリームに欠落は入れられないので、ここまでを採用して止める。
                    c.Closed = true;
                    Post(new ContLostEvt(run.Id, RecoveryCodes.AudioLost, "録音の取り込みが間に合わず音声が欠けたため、録音を止めました。欠けるより前を入力します"));
                    continue;
                }
                if (samples.Length == 0) continue;

                expected = start + samples.Length;
                Volatile.Write(ref c.Captured, expected);
                if (expected - Volatile.Read(ref c.Acked) > cap)
                {
                    // 認識待ちが上限（32 秒）を超えた。以降の音声は保持できない。
                    c.Closed = true;
                    Post(new ContLostEvt(run.Id, RecoveryCodes.RecognitionBehind, c.Began
                        ? "認識が追いつかないため、録音を止めました。ここまでを入力します"
                        : "認識の準備が間に合わないため、録音を止めました。ここまでを入力します"));
                    continue;
                }
                c.Queue.Writer.TryWrite(new PcmFrame(start, samples));
                EvaluateNote(run);
                if (!limitHit && expected >= maxSamples)
                {
                    limitHit = true;
                    Post(new RecordingLimitEvt(run.Id));
                }
            }
        }
        catch (OperationCanceledException) { /* 取消。結果は使われない */ }
        finally
        {
            c.Queue.Writer.TryComplete();
        }
    }

    /// <summary>録音位置と認識済み位置の差から、ピルの注記（準備中・追いつき中・遅れ）を決める。変わったときだけイベントを戻す。</summary>
    private void EvaluateNote(StreamRun run)
    {
        var c = run.Cont!;
        double lag;
        bool warn;
        RecognitionNote note;
        lock (c.Gate)
        {
            lag = Math.Max(0, Volatile.Read(ref c.Captured) - Volatile.Read(ref c.Acked)) / (double)PcmAudio.SampleRate;
            if (!c.Began) note = c.StartedCold || lag > PreparingShownSeconds ? RecognitionNote.Preparing : RecognitionNote.None;
            else
            {
                if (lag <= CaughtUpSeconds) c.CaughtUp = true;
                var shown = c.Note is RecognitionNote.CatchingUp or RecognitionNote.Behind;
                note = lag > BehindSeconds || (shown && lag > CaughtUpSeconds)
                    ? (c.CaughtUp ? RecognitionNote.Behind : RecognitionNote.CatchingUp)
                    : RecognitionNote.None;
            }
            warn = !c.LagWarned && lag >= run.Limits.ContinuousLagWarn.TotalSeconds;
            if (warn) c.LagWarned = true;
            if (note == c.Note && !warn) return;
            c.Note = note;
        }
        Post(new ContNoteEvt(run.Id, note, lag, warn));
    }

    // ── 送り手（認識器の準備を待ち、320 ms ずつ送る。停止後は残りを送って finish）──

    private async Task ContinuousSendAsync(StreamRun run)
    {
        var c = run.Cont!;
        var token = c.Drain.Token;
        IContinuousSession? session = null;
        Task? consumer = null;
        try
        {
            await c.Recognizer.EnsureReadyAsync(token).ConfigureAwait(false);
            session = await c.Recognizer.BeginAsync(run.Limits.ContinuousForceEndpointMs, token).ConfigureAwait(false);
            lock (c.Gate) c.Began = true;
            EvaluateNote(run);
            consumer = Task.Run(() => ContinuousConsumeAsync(run, session));

            var chunk = new float[ContinuousChunkSamples];
            var fill = 0;
            long start = 0;
            async Task SendChunkAsync()
            {
                if (fill == 0) return;
                await session.SendAsync(start, chunk.AsMemory(0, fill), token).ConfigureAwait(false);
                start += fill;
                fill = 0;
                Volatile.Write(ref c.Acked, start);
                EvaluateNote(run);
            }
            await foreach (var frame in c.Queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                var off = 0;
                while (off < frame.Samples.Length)
                {
                    var n = Math.Min(chunk.Length - fill, frame.Samples.Length - off);
                    Array.Copy(frame.Samples, off, chunk, fill, n);
                    fill += n;
                    off += n;
                    if (fill == chunk.Length) await SendChunkAsync().ConfigureAwait(false);
                }
            }
            token.ThrowIfCancellationRequested(); // 取消で取り込みが閉じただけなら、残りを finish せず abort へ進む
            await SendChunkAsync().ConfigureAwait(false); // 末尾の端数
            await session.FinishAsync(TimeSpan.FromSeconds(40), token).ConfigureAwait(false);
            await consumer.ConfigureAwait(false);
            Post(new IntakeEndedEvt(run.Id));
        }
        catch (Exception ex)
        {
            await ContinuousSendFailedAsync(run, session, consumer, ex).ConfigureAwait(false);
        }
        finally
        {
            c.Drain.Dispose();
        }
    }

    private async Task ContinuousSendFailedAsync(StreamRun run, IContinuousSession? session, Task? consumer, Exception ex)
    {
        var c = run.Cont!;
        c.Closed = true;
        c.Queue.Writer.TryComplete();
        if (session is not null)
        {
            try { await session.AbortAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { /* 子の回収は認識器が行う */ }
        }
        if (consumer is not null)
        {
            try { await consumer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { /* 読み手の障害は ConsumerError に記録済み */ }
        }
        if (run.Cts.IsCancellationRequested) return; // 利用者の取消。結果は使われない
        // 停止後の回収期限で打ち切った（障害ではない）。ループスレッドが期限の通知を済ませている。
        var deadline = c.Drain.IsCancellationRequested && c.ConsumerError is null && ex is OperationCanceledException;
        if (!deadline)
        {
            var message = c.Began
                ? "認識を続けられなかったため、録音を止めました。確定済みの区間を入力します"
                : ex is RecognitionException re ? $"認識を準備できませんでした（{re.Message}）" : "認識を準備できませんでした。設定・診断を確認してください";
            Post(new ContFailedEvt(run.Id, c.Recognizer.LastFailureCode ?? c.Recognizer.FailedCode, message));
        }
        Post(new IntakeEndedEvt(run.Id));
    }

    private async Task ContinuousConsumeAsync(StreamRun run, IContinuousSession session)
    {
        var c = run.Cont!;
        string? lastPartial = null;
        try
        {
            await foreach (var e in session.Events.ReadAllAsync().ConfigureAwait(false))
            {
                switch (e)
                {
                    case ContinuousPartial p when p.Text != lastPartial:
                        lastPartial = p.Text;
                        Post(new ContPartialEvt(run.Id, p.Text));
                        break;
                    case ContinuousFinal f:
                        lastPartial = null;
                        Post(new ContFinalEvt(run.Id, f.Text, f.Forced));
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            c.ConsumerError = ex;
            try { c.Drain.Cancel(); } catch (ObjectDisposedException) { } // 送り手を解く
            throw;
        }
    }

    // ── 結果（ループスレッド）──

    private void OnContPartial(ContPartialEvt e)
    {
        if (_stream is not { Cont: { } c } run || run.Id != e.Id) return;
        c.Partial = e.Text.Length == 0 ? null : e.Text;
        PublishLive(run);
    }

    private void OnContNote(ContNoteEvt e)
    {
        if (_stream is not { Cont: { } c } run || run.Id != e.Id) return;
        c.LiveNote = e.Note;
        PublishLive(run);
        if (e.Warn)
        {
            Notify(NoticeKind.Warning, $"認識が遅れています（約 {e.LagSeconds:0} 秒）。{run.Limits.ContinuousBuffer.TotalSeconds:0} 秒に達すると録音を止めます");
            Log("recognizer", "behind", reason: RecoveryCodes.RecognitionBehind, queueDepth: (int)e.LagSeconds);
        }
    }

    /// <summary>発話の確定。区間台帳へ直接登録し、整文・投入（エンジンモードは原文・整文の送出）・回収は既存の区間経路が担う。</summary>
    private void OnContFinal(ContFinalEvt e)
    {
        if (_stream is not { Cont: { } c } run || run.Id != e.Id) return;
        c.Partial = null;
        PublishLive(run);
        var text = e.Text.Trim();
        var engine = run.Sink is not null;
        // 空白だけの確定: 単体は区間にしない。エンジンモードは連番を割り当てて silent で送る（設計 §2）。
        if (text.Length == 0 && !engine) { run.Empty++; return; }
        var tooLarge = System.Text.Encoding.UTF8.GetByteCount(text) > MaxSegmentTextBytes; // プロトコル上限の防御（実際には到達しない）
        if (tooLarge && !engine) { run.Dropped++; return; }

        // 区間数の上限（512）。末尾のために最後の 1 枠を残す: 上限に達したら停止へ進み、残りの 1 枠で停止時の末尾を受ける。
        var seq = run.LastSeq + 1;
        if (seq > run.Limits.MaxSegments)
        {
            if (!c.LimitNotified) { c.LimitNotified = true; Notify(NoticeKind.Warning, "区間の上限を超えたため、これ以降の認識結果は入力しません"); Log("recognizer", "segment_limit", reason: RecoveryCodes.SegmentLimit, seq: run.Limits.MaxSegments); }
            run.Dropped++; // エンジンモードも連番を割り当てない（512 を越えた分は明示的な上限停止）
            return;
        }
        var seg = new Seg(seq, Now(), null);
        run.LastSeq = seq;
        run.Segs[seq] = seg;
        if (text.Length == 0)
        {
            seg.State = SegState.Silent;
            run.Empty++;
            LogSeg(run, "segment", "silent_empty", seg);
            if (seq >= run.Limits.MaxSegments - 1) StopForSegmentLimit(run);
            ScheduleStream(run);
            return;
        }
        if (tooLarge)
        {
            MarkDropped(run, seg, VoiceCodes.RecognitionFailed, RecoveryCodes.RawTooLarge);
            if (seq >= run.Limits.MaxSegments - 1) StopForSegmentLimit(run);
            ScheduleStream(run);
            return;
        }

        BackendReported?.Invoke(c.Recognizer.EngineId);
        seg.Raw = text;
        seg.Previous = c.LastRaw;
        c.LastRaw = Hane.PolishContextBuilder.TailScalars(text, PolishContext.PreviousMaxScalars);
        c.Finals++;
        if (!engine) RecAdopt(seq, text); // 確定した本文は、整文・投入より前に回収へ登録する
        PerfTrace.Emit("continuous.final", fields: new() { ["seq"] = seq, ["forced"] = e.Forced ? 1 : 0 });

        // 未終端の区間が上限（8）に達していたら、先頭の整文待ちを期限前でも原文へ確定して枠を空ける。空けられなければ、
        // 単体は回収へ渡し、エンジンモードはこの区間を過負荷として終端する（連番は割り当て済み）。
        var live = run.Segs.Values.Count(s => s != seg && s.State is not (SegState.Done or SegState.Dropped or SegState.Silent or SegState.Held));
        if (live >= run.Limits.MaxBufferedSegments)
        {
            var victim = run.Segs.Values.FirstOrDefault(s => s != seg && s.State is SegState.AwaitPolish or SegState.Polishing);
            if (victim is not null)
            {
                CancelSeg(victim);
                UseRaw(run, victim, VoiceCodes.Overloaded, queueDepth: live);
            }
            else if (engine)
            {
                MarkDropped(run, seg, VoiceCodes.Overloaded, queueDepth: live);
                if (seq >= run.Limits.MaxSegments - 1) StopForSegmentLimit(run);
                ScheduleStream(run);
                return;
            }
            else if (!c.OverloadNotified)
            {
                c.OverloadNotified = true;
                Notify(NoticeKind.Warning, "入力が詰まっています。新しい区間は入力せず、回収へ渡します");
            }
            if (victim is null)
            {
                HoldSegment(run, seg, RecoveryCodes.OutputDeadline);
                ScheduleStream(run);
                if (seq >= run.Limits.MaxSegments - 1) StopForSegmentLimit(run);
                return;
            }
        }

        if (run.Polish is null) { seg.Final = text; seg.State = SegState.Ready; }
        else seg.State = SegState.AwaitPolish;
        if (seq >= run.Limits.MaxSegments - 1) StopForSegmentLimit(run);
        ScheduleStream(run);
    }

    private void StopForSegmentLimit(StreamRun run)
    {
        if (_state != SessionState.Recording || run.Cont!.LimitNotified) return;
        run.Cont.LimitNotified = true;
        Notify(NoticeKind.Warning, "区間の上限に達したため、ここまでを入力します");
        BeginStreamStop();
    }

    /// <summary>認識を続けられない（準備の失敗・ワーカーの障害）。録音を止め、確定済みの区間だけを入力して終える。セッション内の再開はしない。</summary>
    private void OnContFailed(ContFailedEvt e)
    {
        if (_stream is not { Cont: { } c } run || run.Id != e.Id) return;
        c.Failed = true;
        c.Partial = null;
        c.LiveNote = RecognitionNote.None;
        PublishLive(run);
        Notify(NoticeKind.Error, e.Message);
        // エンジンモードは、失敗した区間（次に確定するはずだった番号）を seq に残す。準備の失敗は区間がまだ無いので付けない。
        Log("recognizer", "failed", reason: e.Code, seq: run.Sink is not null && c.Began ? run.LastSeq + 1 : null);
        if (run.Sink is not null)
        {
            // エンジンモード: 発話途中の PCM を別の認識器へ再送せず、セッション内の再開もしない。送出済みの原文は再送せず、失敗で終える。
            EndEngineFailed(run, VoiceCodes.RecognitionFailed);
            return;
        }
        SafeCancelRecorder();
        _stopping = false;
        ArmContinuousDrain(run);
        if (_state == SessionState.Recording) SetState(SessionState.Flushing);
    }

    /// <summary>音声の欠落・遅れの上限。ここまでの確定だけを採用して通常の停止へ進む。</summary>
    private void OnContLost(ContLostEvt e)
    {
        if (_stream is not { Cont: { } } run || run.Id != e.Id) return;
        Notify(NoticeKind.Warning, e.Message);
        Log("recognizer", "audio_lost", reason: e.Code);
        if (run.Sink is not null) run.EndCode ??= VoiceCodes.Overloaded; // 欠落位置より前の確定を送り終えてから、失敗として終える
        if (_state == SessionState.Recording) BeginStreamStop();
    }

    // ── 停止後の回収期限 ──

    /// <summary>
    /// 停止指示から認識の回収・整文・送出までの期限を起動する（冪等）。通常は <see cref="StreamingLimits.Flush"/>（25 秒）、
    /// 準備中・追いつき中・遅れのある停止は <see cref="StreamingLimits.ContinuousColdDrain"/>（32 秒）。
    /// </summary>
    private void ArmContinuousDrain(StreamRun run)
    {
        if (run.Cont is not { } c || run.FlushDeadlineTs != 0) return;
        bool cold;
        lock (c.Gate) cold = !c.Began || c.Note != RecognitionNote.None;
        var budget = cold ? (run.Sink is not null ? TimeSpan.FromTicks(Math.Min(run.Limits.ContinuousColdDrain.Ticks, run.Limits.EngineColdDrain.Ticks)) : run.Limits.ContinuousColdDrain) : run.Limits.Flush;
        run.FlushDeadlineTs = Now() + Ticks(budget);
        run.SendDeadlineTs = run.FlushDeadlineTs + Ticks(run.Limits.SendWindow);
        Log("recognizer", cold ? "drain_cold" : "drain", budgetMs: (long)budget.TotalMilliseconds);
    }

    /// <summary>期限を過ぎても認識の回収が終わらなければ、残りの音声は未確定として打ち切る（送り手が取消し、認識器へ abort する）。</summary>
    private void CheckContinuousDeadline(StreamRun run)
    {
        if (run.Cont is not { } c || run.IntakeEnded || run.FlushDeadlineTs == 0 || Now() < run.FlushDeadlineTs || c.DrainIncomplete) return;
        c.DrainIncomplete = true;
        Notify(NoticeKind.Warning, "時間内に認識できなかった音声があります。確定した部分までを入力します");
        Log("recognizer", "drain_incomplete", reason: run.Sink is null ? RecoveryCodes.RecognitionBehind : RecoveryCodes.DrainDeadline);
        if (run.Sink is not null) run.EndCode ??= VoiceCodes.Timeout; // 未確定の音声を明示して終端する
        try { c.Drain.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void ClearLive() => SetLive(LiveRecognition.None);
}
