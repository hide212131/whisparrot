using System.Diagnostics;

namespace Whisparrot.Core;

/// <summary>
/// 確定済み本文の回収（docs/design-reliability.md §1）。現在の録音セッションのメモリだけに本文を持ち、ファイル・設定へは出さない。
/// 本文は投入の結果・期限・UI の例外では解放せず、利用者の明示操作（破棄・反映確認・次の録音前の確認）でだけ手放す。
/// 状態はループスレッドだけが変更し、UI へは不変の <see cref="RecoveryView"/> を公開する。
/// </summary>
public sealed partial class SessionCoordinator
{
    /// <summary>再投入の確認待ちが失効するまで（本文は失効しても残す）。テストだけが短くする。</summary>
    internal TimeSpan ReinjectConfirmTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private sealed record ConfirmAppliedEvt(long RecordingId, int? Seq) : Evt;
    private sealed record DismissRecoveryEvt(long RecordingId) : Evt;
    private sealed record ReinjectRequestEvt(long RecordingId, bool IncludeSent) : Evt;
    private sealed record ReinjectConfirmEvt(int Attempt) : Evt;
    private sealed record ReinjectCancelEvt : Evt;
    private sealed record ReinjectExpiredEvt(int Attempt) : Evt;
    private sealed record ReinjectDoneEvt(long RecordingId, int Attempt, int[] Seqs, InjectResult Result) : Evt;

    private sealed class RecItem(long recordingId, int seq, string text)
    {
        public long RecordingId { get; } = recordingId;
        public int Seq { get; } = seq;
        public string Text { get; set; } = text;
        public DeliveryEffect Effect { get; set; } = DeliveryEffect.NotApplied;
        public string? Reason { get; set; }
        public bool InDocument { get; set; }
        public RecoverySegment ToSegment() => new(Seq, Text, Effect, Reason, InDocument);
    }

    private sealed class ReinjectState(long recordingId, int attempt, bool includeSent, int[] seqs)
    {
        public long RecordingId { get; } = recordingId;
        public int Attempt { get; } = attempt;
        public bool IncludeSent { get; } = includeSent;
        public int[] Seqs { get; } = seqs;
        public ReinjectPhase Phase { get; set; } = ReinjectPhase.AwaitingTarget;
    }

    private readonly List<RecItem> _recItems = [];
    private readonly Dictionary<long, int> _recUnrecognized = [];
    private RecItem? _heldItem;
    private ReinjectState? _reinject;
    private int _attemptSeq;
    private long _curRecId;
    private string _curLogId = "";
    private string _logComponent = "standalone"; // エンジンモードの録音は "engine"（session_id は Hane が発行した voice/1 の sessionId）
    private long _curStartTs;
    private RecoveryView? _recView;

    private readonly object _clipGate = new();
    private int _clipOps; // 貼り付け等でクリップボードを使う投入の実行数（_clipGate で保護）

    /// <summary>ローカル診断ログ（設計 §4）。既定は何も書かない。書き込みの失敗は録音・回収に影響しない。</summary>
    public IDiagnosticLog Diagnostics { get; set; } = NullDiagnosticLog.Instance;

    /// <summary>現在の回収データ。無ければ null。</summary>
    public RecoveryView? Recovery => Volatile.Read(ref _recView);

    /// <summary>回収データが変わった。ループスレッドから呼ばれる。UI 側でディスパッチすること。</summary>
    public event Action<RecoveryView?>? RecoveryChanged;

    /// <summary>未解決の結果があるため録音を始められなかった。UI はピルを開いて確認・コピー・破棄を求める。</summary>
    public event Action<RecoveryView?>? RecoveryPrompted;

    /// <summary>終了・更新の前に回収または明示破棄を促すべき本文があるか。</summary>
    public bool HasUnresolvedRecovery => Recovery?.HasUnresolved == true;

    // ── UI からの操作（すべてイベントでループスレッドへ渡す。録音 ID・試行番号で別の録音・古い試行を解決しない）──

    /// <summary>送出済み・未確認の区間を反映確認済みにする。<paramref name="seq"/> が null なら録音の全区間。</summary>
    public void ConfirmApplied(long recordingId, int? seq = null) => Post(new ConfirmAppliedEvt(recordingId, seq));

    /// <summary>録音の回収データを明示的に破棄する（「閉じる」「破棄」）。</summary>
    public void DismissRecovery(long recordingId) => Post(new DismissRecoveryEvt(recordingId));

    /// <summary>
    /// 再投入を始める。この時点では何も送らず、利用者が入力先にフォーカスを合わせて確認操作（<see cref="ConfirmReinject"/>）をするまで待つ。
    /// 対象は未投入の区間。<paramref name="includeSent"/> は、送出済み・未確認の区間も重複し得ることを承知で含める明示選択。
    /// </summary>
    public void RequestReinject(long recordingId, bool includeSent) => Post(new ReinjectRequestEvt(recordingId, includeSent));

    /// <summary>確認待ちの再投入を確定する。この時点の前景・フォーカスを入力先として記録し、厳密な照合のうえ一度だけ送る。</summary>
    public void ConfirmReinject(int attempt) => Post(new ReinjectConfirmEvt(attempt));

    public void CancelReinject() => Post(new ReinjectCancelEvt());

    /// <summary>
    /// 回収本文をクリップボードへコピーする（明示操作）。<paramref name="write"/> は書き込み成功を返す。貼り付け等の投入中は拒否する
    /// （一時貼り付けの復元処理が明示コピーを上書きしないよう直列化）。失敗しても状態は変えず、再試行できる。成功後も「閉じる」まで本文を保持する。
    /// </summary>
    public bool TryCopyRecovery(long recordingId, bool includeSent, Func<string, bool> write, out string? refusal)
    {
        refusal = null;
        var view = Recovery;
        if (view is null || view.RecordingId != recordingId) { refusal = "対象の入力結果がありません"; return false; }
        var text = includeSent ? view.CopyText(true) : view.DefaultCopyText;
        if (text.Length == 0) { refusal = "コピーできる本文がありません"; return false; }
        lock (_clipGate)
        {
            if (_clipOps > 0)
            {
                refusal = "入力操作の完了後にコピーしてください";
                Log("copy", "refused", reason: null);
                return false;
            }
            var ok = false;
            try { ok = write(text); } catch { /* 失敗として扱う */ }
            Log("copy", ok ? "ok" : "failed", reason: ok ? null : RecoveryCodes.ClipboardWriteFailed);
            if (!ok) refusal = "コピーできませんでした。もう一度お試しください";
            return ok;
        }
    }

    // ── 登録・更新（ループスレッド）──

    /// <summary>認識原文（または整文）を採用した区間を、投入に入る前に登録する。未配送の区間なら本文を更新する。</summary>
    private RecItem RecAdopt(int seq, string text)
    {
        var item = _recItems.FirstOrDefault(i => i.RecordingId == _curRecId && i.Seq == seq);
        if (item is null)
        {
            item = new RecItem(_curRecId, seq, text);
            _recItems.Add(item);
            Log("adopt", "ok", seq: seq, effect: item.Effect);
        }
        else if (item.Effect == DeliveryEffect.NotApplied && item.Reason is null) item.Text = text;
        PublishRecovery();
        return item;
    }

    private RecItem? RecFind(int seq) => _recItems.FirstOrDefault(i => i.RecordingId == _curRecId && i.Seq == seq);

    /// <summary>区間の配送結果を記録する。<paramref name="reason"/> が null で未確認なら「通常の送出」。</summary>
    private void RecSet(RecItem item, DeliveryEffect effect, string? reason, string? route = null, int? attempt = null)
    {
        item.Effect = effect;
        item.Reason = reason;
        Log("deliver", EffectName(effect), reason: reason, seq: item.Seq, attempt: attempt, effect: effect, route: route);
    }

    private static string EffectName(DeliveryEffect e) => e switch
    {
        DeliveryEffect.Applied => "applied",
        DeliveryEffect.Unconfirmed => "unconfirmed",
        _ => "not_applied",
    };

    private void RecSetUnrecognized() => _recUnrecognized[_curRecId] = _recUnrecognized.GetValueOrDefault(_curRecId) + 1;

    private bool Blocking() => _recItems.Any(i => i.ToSegment().IsBlocking);

    /// <summary>録音開始の前: 未解決の結果があれば始めず、ピルで回収を求める（新規録音による無言の上書きをしない）。</summary>
    private bool RecoveryGateBlocks()
    {
        if (_reinject is { Phase: ReinjectPhase.Sending }) return true; // 再投入の送出中はクリップボードを共有するため始めない
        if (!Blocking()) return false;
        Notify(NoticeKind.Warning, "未解決の入力結果があります。コピーして閉じるか破棄してから録音を始めてください");
        Log("recording", "blocked", reason: null);
        PublishRecovery(prompt: true);
        return true;
    }

    /// <summary>録音開始: 通常送出・確認済みの区間を手放し（履歴は持たない）、この録音の ID を発行する。</summary>
    private void BeginRecoveryScope()
    {
        _recItems.RemoveAll(i => i.Effect == DeliveryEffect.Applied || i.ToSegment().IsPlainSent);
        foreach (var id in _recUnrecognized.Keys.ToArray())
            if (!_recItems.Any(i => i.RecordingId == id)) _recUnrecognized.Remove(id);
        _reinject = null; // 録音開始は明示操作。確認待ちは破棄する（本文は残る）
        _curRecId = _sessionId;
        _logComponent = "standalone";
        _curLogId = Guid.NewGuid().ToString("N");
        _curStartTs = Stopwatch.GetTimestamp();
        PublishRecovery();
    }

    private void PublishRecovery(bool prompt = false)
    {
        // すべて確認済みの録音は解決済み。本文を手放す。
        foreach (var id in _recItems.GroupBy(i => i.RecordingId).Where(g => g.All(i => i.Effect == DeliveryEffect.Applied)).Select(g => g.Key).ToArray())
            _recItems.RemoveAll(i => i.RecordingId == id);
        if (_heldItem is not null && !_recItems.Contains(_heldItem)) ReleaseHeld();
        var view = BuildView();
        Volatile.Write(ref _recView, view);
        try { RecoveryChanged?.Invoke(view); } catch { /* UI の例外で本文を解放しない */ }
        if (prompt) { try { RecoveryPrompted?.Invoke(view); } catch { } }
    }

    private RecoveryView? BuildView()
    {
        if (_recItems.Count == 0) return null;
        var blocking = _recItems.Where(i => i.ToSegment().IsBlocking).Select(i => i.RecordingId).ToArray();
        var gid = blocking.Length > 0 ? blocking.Min() : _recItems.Max(i => i.RecordingId);
        var segs = _recItems.Where(i => i.RecordingId == gid).OrderBy(i => i.Seq).Select(i => i.ToSegment()).ToArray();
        var others = _recItems.Select(i => i.RecordingId).Distinct().Count() - 1;
        var (phase, attempt) = _reinject is { } r && r.RecordingId == gid ? (r.Phase, r.Attempt) : (ReinjectPhase.None, 0);
        bool busy;
        lock (_clipGate) busy = _clipOps > 0;
        return new RecoveryView(gid, segs, _recUnrecognized.GetValueOrDefault(gid), phase, attempt, busy, others);
    }

    private void Log(string stage, string outcome, string? reason = null, int? seq = null, int? attempt = null, DeliveryEffect? effect = null,
        string? route = null, string? deadlineKind = null, long? budgetMs = null, long? stageMs = null, int? queueDepth = null)
    {
        try
        {
            var ms = _curStartTs == 0 ? 0 : (long)((Stopwatch.GetTimestamp() - _curStartTs) * 1000.0 / Stopwatch.Frequency);
            Diagnostics.Write(new DiagnosticEntry(_logComponent, _curLogId, ms, stage, outcome, reason, seq, attempt,
                effect is { } e ? EffectName(e) : null, route, deadlineKind, budgetMs, stageMs, queueDepth));
        }
        catch { /* 診断の失敗で録音・回収を止めない */ }
    }

    /// <summary>投入呼び出しの間、クリップボード使用中として数える（コピーとの直列化）。完了は呼び出し自身の終了で数え戻す。</summary>
    private async Task<InjectResult> GuardClipboard(Func<Task<InjectResult>> inject)
    {
        lock (_clipGate) _clipOps++;
        try { return await inject().ConfigureAwait(false); }
        finally { lock (_clipGate) _clipOps--; }
    }

    // ── 明示操作の処理 ──

    private IEnumerable<RecItem> GroupItems(long recordingId) => _recItems.Where(i => i.RecordingId == recordingId);

    /// <summary>バッチの失敗状態（Failed）は、その録音の未解決がなくなれば待機へ戻す。</summary>
    private void ResolveFailedIfClear(long recordingId)
    {
        if (_state != SessionState.Failed || recordingId != _curRecId) return;
        if (GroupItems(recordingId).Any(i => i.ToSegment().IsBlocking)) return;
        _pendingText = null;
        SetState(SessionState.Idle);
    }

    private void OnConfirmApplied(ConfirmAppliedEvt e)
    {
        var any = false;
        foreach (var i in GroupItems(e.RecordingId).Where(x => x.Effect == DeliveryEffect.Unconfirmed && (e.Seq is null || x.Seq == e.Seq)).ToArray())
        {
            RecSet(i, DeliveryEffect.Applied, null);
            any = true;
        }
        if (!any) return;
        Log("confirm", "applied", seq: e.Seq);
        PublishRecovery();
        ResolveFailedIfClear(e.RecordingId);
    }

    private void OnDismissRecovery(DismissRecoveryEvt e)
    {
        var removed = _recItems.RemoveAll(i => i.RecordingId == e.RecordingId);
        if (removed == 0) return;
        _recUnrecognized.Remove(e.RecordingId);
        if (_reinject is { Phase: ReinjectPhase.AwaitingTarget } r && r.RecordingId == e.RecordingId) _reinject = null;
        Log("dismiss", "user_discarded");
        PublishRecovery(); // 状態変更の前に公開する（UI は StateChanged で最新の回収データを読む）
        if (_state == SessionState.Failed && e.RecordingId == _curRecId)
        {
            _pendingText = null;
            SetState(SessionState.Idle);
        }
    }

    private void OnReinjectRequest(ReinjectRequestEvt e)
    {
        if (_state is not (SessionState.Idle or SessionState.Failed) || _reinject is { Phase: ReinjectPhase.Sending })
        {
            Notify(NoticeKind.Info, "処理中のため、再投入は完了後に始めてください");
            return;
        }
        var seqs = GroupItems(e.RecordingId)
            .Where(i => i.Effect == DeliveryEffect.NotApplied || (e.IncludeSent && i.Effect == DeliveryEffect.Unconfirmed))
            .Select(i => i.Seq).OrderBy(s => s).ToArray();
        if (seqs.Length == 0)
        {
            Notify(NoticeKind.Info, "再投入できる未投入の本文がありません。送出済みを含める場合は明示的に選んでください");
            return;
        }
        var attempt = ++_attemptSeq;
        _reinject = new ReinjectState(e.RecordingId, attempt, e.IncludeSent, seqs);
        Log("reinject", "awaiting_target", attempt: attempt);
        PublishRecovery();
        _ = Task.Delay(ReinjectConfirmTimeout).ContinueWith(_ => Post(new ReinjectExpiredEvt(attempt)), TaskScheduler.Default);
    }

    private void OnReinjectConfirm(ReinjectConfirmEvt e)
    {
        if (_reinject is not { Phase: ReinjectPhase.AwaitingTarget } r || r.Attempt != e.Attempt) return; // 失効・取消・別の試行
        var target = CaptureTarget(); // 確認の時点の前景・フォーカスを入力先にする（録音ホットキーによる暗黙選択はしない）
        if (target is null)
        {
            Notify(NoticeKind.Warning, "入力先を取得できません。入力先にフォーカスを合わせてから確認してください");
            Log("reinject", "target_missing", reason: RecoveryCodes.TargetMissing, attempt: r.Attempt);
            return; // 送出していないので試行ではない。失効まで待つ
        }
        var items = GroupItems(r.RecordingId).Where(i => r.Seqs.Contains(i.Seq)).OrderBy(i => i.Seq).ToArray();
        var text = new RecoveryView(r.RecordingId, items.Select(i => i.ToSegment()).ToArray(), 0, ReinjectPhase.None, 0, false, 0).CopyText(true);
        if (text.Length == 0) { _reinject = null; PublishRecovery(); return; }
        r.Phase = ReinjectPhase.Sending;
        Log("reinject", "sending", attempt: r.Attempt);
        PublishRecovery();
        var (rec, attempt, seqs) = (r.RecordingId, r.Attempt, r.Seqs);
        _ = Task.Run(async () =>
        {
            InjectResult result;
            try { result = await GuardClipboard(() => _injector.InjectSegmentAsync(text, target, CancellationToken.None)).ConfigureAwait(false); }
            catch { result = new InjectResult(InjectOutcome.Failed, null, EffectUnknown: true, Reason: RecoveryCodes.InternalError); }
            Post(new ReinjectDoneEvt(rec, attempt, seqs, result));
        });
    }

    private void OnReinjectDone(ReinjectDoneEvt e)
    {
        if (_reinject is not { } r || r.Attempt != e.Attempt) { Log("reinject", "stale", attempt: e.Attempt); return; } // 古い試行は新しい状態に触れない
        _reinject = null;
        var (effect, reason) = RecoveryCodes.Classify(e.Result);
        var sent = e.Result.Outcome == InjectOutcome.Success || reason == RecoveryCodes.ClipboardRestoreFailed; // 復元失敗は付随結果
        foreach (var i in GroupItems(e.RecordingId).Where(x => e.Seqs.Contains(x.Seq)).ToArray())
        {
            if (sent) RecSet(i, DeliveryEffect.Unconfirmed, null, e.Result.Route, e.Attempt);
            else if (i.Effect == DeliveryEffect.Unconfirmed) RecSet(i, DeliveryEffect.Unconfirmed, reason ?? i.Reason, e.Result.Route, e.Attempt);
            else RecSet(i, effect, reason, e.Result.Route, e.Attempt);
        }
        if (sent) Notify(NoticeKind.Info, "入力操作を送りました。反映を確認してください");
        else
        {
            Notify(NoticeKind.Error, effect == DeliveryEffect.Unconfirmed ? "入力できたか確認できません。入力先を確認してください" : $"再投入できませんでした（{RecoveryCodes.Describe(reason)}）");
        }
        if (reason == RecoveryCodes.ClipboardRestoreFailed) Log("deliver", "accessory", reason: reason, attempt: e.Attempt);
        PublishRecovery();
        ResolveFailedIfClear(e.RecordingId);
    }

    private void OnReinjectExpired(ReinjectExpiredEvt e)
    {
        if (_reinject is not { Phase: ReinjectPhase.AwaitingTarget } r || r.Attempt != e.Attempt) return;
        _reinject = null;
        Log("reinject", "failed", reason: RecoveryCodes.RetryDeadline, attempt: e.Attempt, deadlineKind: "retry_confirm", budgetMs: (long)ReinjectConfirmTimeout.TotalMilliseconds);
        Notify(NoticeKind.Info, "再投入の確認が時間切れになりました。本文は残っています");
        PublishRecovery();
    }
}
