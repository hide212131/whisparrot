using Whisparrot.App.Windows;
using Whisparrot.Core;
using Whisparrot.Core.Settings;

namespace Whisparrot.Tests;

/// <summary>
/// 信頼性フェーズ1（docs/design-reliability.md §1）: 確定済み本文を現在の録音のメモリに保持し、投入結果を
/// not_applied / unconfirmed / applied でモデル化する。コピー・対象確認付きの再投入・反映確認・破棄、再録音と期限が本文を消さないこと。
/// </summary>
public sealed class RecoveryTests : IDisposable
{
    private const string Text = "こんにちは";

    private readonly FakeRecorder _rec = new();
    private readonly FakeRecognizer _stt = new();
    private readonly FakeInjector _inj = new() { NextTarget = new FakeTarget("t") };
    private readonly SessionCoordinator _c;
    private readonly List<SessionNotice> _notices = [];
    private readonly CapturingLog _log = new();

    public RecoveryTests()
    {
        _c = new SessionCoordinator(_rec, _stt, _inj) { Diagnostics = _log };
        _c.Noticed += n => { lock (_notices) _notices.Add(n); };
    }

    public void Dispose() => _c.Dispose();

    private sealed class CapturingLog : IDiagnosticLog
    {
        private readonly List<DiagnosticEntry> _entries = [];
        public void Write(DiagnosticEntry entry) { lock (_entries) _entries.Add(entry); }
        public DiagnosticEntry[] Entries { get { lock (_entries) return _entries.ToArray(); } }
    }

    private Task InState(SessionState s) => Wait.UntilAsync(() => _c.Snapshot.State == s, $"state {s} (now {_c.Snapshot.State})");

    private async Task Dictate(SessionState end)
    {
        _c.Toggle(); await InState(SessionState.Recording);
        _c.Toggle(); await InState(end);
    }

    private static InjectResult Fail(string reason, bool unknown = false) => new(InjectOutcome.Failed, "x", EffectUnknown: unknown, Reason: reason);

    // ── 効果のモデル化 ──

    [Fact]
    public async Task A_plain_send_keeps_the_text_as_unconfirmed_without_blocking()
    {
        await Dictate(SessionState.Idle);

        var v = _c.Recovery!;
        var seg = Assert.Single(v.Segments);
        Assert.Equal(DeliveryEffect.Unconfirmed, seg.Effect);
        Assert.True(seg.IsPlainSent);
        Assert.Equal(Text, seg.Text);
        Assert.False(v.Blocking);
        Assert.False(v.HasUnresolved);
        Assert.True(v.OnlyPlainSent);
    }

    [Fact]
    public async Task A_rejected_injection_is_not_applied_and_the_text_stays_copyable()
    {
        _inj.Next = Fail(RecoveryCodes.TargetMissing);
        await Dictate(SessionState.Failed);

        var v = _c.Recovery!;
        var seg = Assert.Single(v.Segments);
        Assert.Equal(DeliveryEffect.NotApplied, seg.Effect);
        Assert.Equal(RecoveryCodes.TargetMissing, seg.Reason);
        Assert.True(v.Blocking);
        Assert.Equal(Text, v.DefaultCopyText);
    }

    [Fact]
    public async Task A_failure_after_the_send_boundary_is_unconfirmed_and_is_not_offered_to_the_legacy_retry()
    {
        _inj.Next = Fail(RecoveryCodes.PasteSendFailed, unknown: true);
        await Dictate(SessionState.Failed);

        Assert.Equal(DeliveryEffect.Unconfirmed, _c.Recovery!.Segments[0].Effect);
        Assert.Equal(RecoveryCodes.PasteSendFailed, _c.Recovery.Segments[0].Reason);
        _inj.Next = new InjectResult(InjectOutcome.Success);
        _c.RetryInsert(); // 送出済み・未確認は、直接の再試行では二重投入しない
        await _c.FlushAsync();
        Assert.Single(_inj.Texts);
        Assert.Equal(SessionState.Failed, _c.Snapshot.State);
    }

    [Fact]
    public async Task A_clipboard_restore_failure_is_an_accessory_result_and_does_not_override_the_effect()
    {
        _inj.Next = Fail(RecoveryCodes.ClipboardRestoreFailed);
        await Dictate(SessionState.Idle);

        Assert.True(_c.Recovery!.Segments[0].IsPlainSent); // 貼り付けは送出済み。再試行を促さない
        Assert.Contains(_log.Entries, e => e.Stage == "deliver" && e.Outcome == "accessory" && e.Reason == RecoveryCodes.ClipboardRestoreFailed);
    }

    [Fact]
    public async Task An_injector_exception_keeps_the_text_with_unknown_effect()
    {
        using var c2 = new SessionCoordinator(new FakeRecorder(), new FakeRecognizer(), new ThrowingInjector());
        c2.Toggle();
        await Wait.UntilAsync(() => c2.Snapshot.State == SessionState.Recording, "rec");
        c2.Toggle();
        await Wait.UntilAsync(() => c2.Snapshot.State == SessionState.Failed, "failed");

        var seg = Assert.Single(c2.Recovery!.Segments);
        Assert.Equal(DeliveryEffect.Unconfirmed, seg.Effect);
        Assert.Equal(Text, seg.Text);
    }

    private sealed class ThrowingInjector : ITextInjector
    {
        public Task<InjectResult> InjectAsync(string text, CancellationToken ct) => throw new InvalidOperationException("boom");
    }

    [Fact]
    public async Task Confirm_applied_resolves_and_releases_the_text()
    {
        _inj.Next = Fail(RecoveryCodes.PasteSendFailed, unknown: true);
        await Dictate(SessionState.Failed);
        var id = _c.Recovery!.RecordingId;

        _c.ConfirmApplied(id);
        await InState(SessionState.Idle);

        Assert.Null(_c.Recovery);
    }

    [Fact]
    public async Task Dismiss_releases_the_text_only_on_explicit_request_and_returns_to_idle()
    {
        _inj.Next = Fail(RecoveryCodes.TargetChanged);
        await Dictate(SessionState.Failed);

        _c.DismissRecovery(_c.Recovery!.RecordingId);
        await InState(SessionState.Idle);

        Assert.Null(_c.Recovery);
        Assert.False(_c.Snapshot.HasPendingText);
    }

    [Fact]
    public async Task A_dismiss_for_another_recording_does_not_resolve_this_one()
    {
        _inj.Next = Fail(RecoveryCodes.TargetChanged);
        await Dictate(SessionState.Failed);

        _c.DismissRecovery(_c.Recovery!.RecordingId + 100);
        await _c.FlushAsync();

        Assert.NotNull(_c.Recovery);
        Assert.Equal(SessionState.Failed, _c.Snapshot.State);
    }

    // ── 再録音・例外・期限で本文を消さない ──

    [Fact]
    public async Task A_new_recording_is_refused_while_an_unresolved_result_exists_and_the_pill_is_prompted()
    {
        var h = StreamHarness.Make(t => t == "文2" ? Fail(RecoveryCodes.TargetChanged) : new InjectResult(InjectOutcome.Success));
        await h.Start();
        h.Rec.PushSeconds(1, 4);
        h.Rec.PushSeconds(2, 4);
        await Wait.UntilAsync(() => h.C.Recovery?.Blocking == true, "blocking");
        await h.InState(SessionState.Idle);
        var prompted = 0;
        h.C.RecoveryPrompted += _ => Interlocked.Increment(ref prompted);

        h.C.Toggle();
        await h.C.FlushAsync();

        Assert.Equal(SessionState.Idle, h.C.Snapshot.State); // 無言で上書きする録音は始めない
        Assert.Equal(1, Volatile.Read(ref prompted));
        Assert.Contains("文2", h.C.Recovery!.DefaultCopyText);

        h.C.DismissRecovery(h.C.Recovery.RecordingId); // 明示破棄の後は始められる
        await h.C.FlushAsync();
        h.C.Toggle();
        await h.InState(SessionState.Recording);
        h.Dispose();
    }

    [Fact]
    public async Task A_new_recording_clears_plain_sent_text_but_keeps_nothing_blocking_behind()
    {
        await Dictate(SessionState.Idle);
        var first = _c.Recovery!.RecordingId;
        await Dictate(SessionState.Idle);

        Assert.NotEqual(first, _c.Recovery!.RecordingId); // 履歴は持たない（前の録音は手放す）
        Assert.Single(_c.Recovery.Segments);
    }

    [Fact]
    public async Task Cancelling_the_polish_is_an_explicit_discard_as_before()
    {
        var gate = new TaskCompletionSource<PolishResult>();
        using var c2 = new SessionCoordinator(new FakeRecorder(), new FakeRecognizer(), new FakeInjector(), new FakePolisher((_, _) => gate.Task, TimeSpan.FromSeconds(15)));
        c2.Toggle(); await Wait.UntilAsync(() => c2.Snapshot.State == SessionState.Recording, "rec");
        c2.Toggle(); await Wait.UntilAsync(() => c2.Snapshot.State == SessionState.Polishing, "polishing");
        Assert.Equal(Text, c2.Recovery!.Segments[0].Text); // 認識原文を採用した時点で保持している

        c2.Cancel();
        await Wait.UntilAsync(() => c2.Snapshot.State == SessionState.Idle, "idle");
        Assert.Null(c2.Recovery);
    }

    [Fact]
    public async Task The_adopted_polished_text_replaces_the_raw_for_the_same_segment()
    {
        var gate = new TaskCompletionSource<PolishResult>();
        using var c2 = new SessionCoordinator(new FakeRecorder(), new FakeRecognizer(), new FakeInjector { Manual = true, NextTarget = new FakeTarget("t") },
            new FakePolisher((_, _) => gate.Task, TimeSpan.FromSeconds(15)));
        c2.Toggle(); await Wait.UntilAsync(() => c2.Snapshot.State == SessionState.Recording, "rec");
        c2.Toggle(); await Wait.UntilAsync(() => c2.Snapshot.State == SessionState.Polishing, "polishing");
        gate.SetResult(PolishResult.Success("整えた本文"));
        await Wait.UntilAsync(() => c2.Snapshot.State == SessionState.Inserting, "inserting");

        Assert.Equal("整えた本文", Assert.Single(c2.Recovery!.Segments).Text);
    }

    // ── コピー ──

    [Fact]
    public async Task Copy_keeps_the_text_after_success_and_a_failed_copy_can_be_retried()
    {
        _inj.Next = Fail(RecoveryCodes.TargetMissing);
        await Dictate(SessionState.Failed);
        var id = _c.Recovery!.RecordingId;

        Assert.False(_c.TryCopyRecovery(id, false, _ => false, out var refusal));
        Assert.NotNull(refusal);
        Assert.NotNull(_c.Recovery); // 状態は変わらない

        string? copied = null;
        Assert.True(_c.TryCopyRecovery(id, false, t => { copied = t; return true; }, out _));
        Assert.Equal(Text, copied);
        Assert.NotNull(_c.Recovery); // 成功後も「閉じる」まで保持
        Assert.Equal(SessionState.Failed, _c.Snapshot.State);
    }

    [Fact]
    public async Task Copy_throwing_is_a_failure_not_a_crash()
    {
        _inj.Next = Fail(RecoveryCodes.TargetMissing);
        await Dictate(SessionState.Failed);

        Assert.False(_c.TryCopyRecovery(_c.Recovery!.RecordingId, false, _ => throw new InvalidOperationException("clip"), out _));
        Assert.NotNull(_c.Recovery);
    }

    [Fact]
    public async Task Copy_is_refused_while_an_injection_may_be_using_the_clipboard()
    {
        _inj.Manual = true;
        _c.Toggle(); await InState(SessionState.Recording);
        _c.Toggle(); await InState(SessionState.Inserting);
        await Wait.UntilAsync(() => _inj.Texts.Count == 1, "inject started");

        Assert.False(_c.TryCopyRecovery(_c.Recovery!.RecordingId, true, _ => true, out var refusal));
        Assert.NotNull(refusal);

        _inj.Release(new InjectResult(InjectOutcome.Success));
        await InState(SessionState.Idle);
        Assert.True(_c.TryCopyRecovery(_c.Recovery!.RecordingId, true, _ => true, out _));
    }

    // ── 再投入（対象確認付き）──

    [Fact]
    public async Task Reinject_waits_for_the_confirmation_and_then_sends_once_to_the_target_captured_at_confirmation()
    {
        _inj.Next = Fail(RecoveryCodes.TargetMissing);
        await Dictate(SessionState.Failed);
        var id = _c.Recovery!.RecordingId;
        var capturesBefore = _inj.Captures;
        _inj.Next = new InjectResult(InjectOutcome.Success);

        _c.RequestReinject(id, includeSent: false);
        await Wait.UntilAsync(() => _c.Recovery?.Reinject == ReinjectPhase.AwaitingTarget, "awaiting");
        Assert.Empty(_inj.Segments);                    // 確認までは何も送らない
        Assert.Equal(capturesBefore, _inj.Captures);    // 対象も取得しない

        _c.ConfirmReinject(_c.Recovery!.Attempt);
        await InState(SessionState.Idle);

        Assert.Equal([Text], _inj.Segments);
        Assert.Equal(capturesBefore + 1, _inj.Captures);
        Assert.True(_c.Recovery!.Segments[0].IsPlainSent);
    }

    [Fact]
    public async Task A_failed_reinject_is_one_attempt_and_keeps_the_text()
    {
        _inj.Next = Fail(RecoveryCodes.TargetMissing);
        await Dictate(SessionState.Failed);
        _inj.SegmentHandler = (_, _) => Task.FromResult(Fail(RecoveryCodes.TargetChanged));

        _c.RequestReinject(_c.Recovery!.RecordingId, false);
        await Wait.UntilAsync(() => _c.Recovery?.Reinject == ReinjectPhase.AwaitingTarget, "awaiting");
        _c.ConfirmReinject(_c.Recovery!.Attempt);
        await Wait.UntilAsync(() => _c.Recovery?.Reinject == ReinjectPhase.None, "attempt done");

        Assert.Single(_inj.Segments);
        var seg = _c.Recovery!.Segments[0];
        Assert.Equal(DeliveryEffect.NotApplied, seg.Effect);
        Assert.Equal(RecoveryCodes.TargetChanged, seg.Reason);
        Assert.Equal(SessionState.Failed, _c.Snapshot.State);
    }

    [Fact]
    public async Task A_confirmation_without_a_capturable_target_does_not_consume_the_attempt()
    {
        _inj.Next = Fail(RecoveryCodes.TargetMissing);
        await Dictate(SessionState.Failed);
        _c.RequestReinject(_c.Recovery!.RecordingId, false);
        await Wait.UntilAsync(() => _c.Recovery?.Reinject == ReinjectPhase.AwaitingTarget, "awaiting");

        _inj.NextTarget = null;
        _c.ConfirmReinject(_c.Recovery!.Attempt);
        await _c.FlushAsync();

        Assert.Empty(_inj.Segments);
        Assert.Equal(ReinjectPhase.AwaitingTarget, _c.Recovery!.Reinject);
    }

    [Fact]
    public async Task The_confirmation_expires_but_the_text_stays()
    {
        _c.ReinjectConfirmTimeout = TimeSpan.FromMilliseconds(80);
        _inj.Next = Fail(RecoveryCodes.TargetMissing);
        await Dictate(SessionState.Failed);

        _c.RequestReinject(_c.Recovery!.RecordingId, false);
        await Wait.UntilAsync(() => _c.Recovery?.Reinject == ReinjectPhase.AwaitingTarget, "awaiting");
        await Wait.UntilAsync(() => _c.Recovery?.Reinject == ReinjectPhase.None, "expired");

        Assert.Equal(Text, _c.Recovery!.DefaultCopyText);
        Assert.Contains(_log.Entries, e => e.Reason == RecoveryCodes.RetryDeadline);
        Assert.Empty(_inj.Segments);
    }

    [Fact]
    public async Task A_stale_confirmation_for_an_expired_attempt_does_nothing()
    {
        _c.ReinjectConfirmTimeout = TimeSpan.FromMilliseconds(60);
        _inj.Next = Fail(RecoveryCodes.TargetMissing);
        await Dictate(SessionState.Failed);
        _c.RequestReinject(_c.Recovery!.RecordingId, false);
        await Wait.UntilAsync(() => _c.Recovery?.Reinject == ReinjectPhase.AwaitingTarget, "awaiting");
        var attempt = _c.Recovery!.Attempt;
        await Wait.UntilAsync(() => _c.Recovery?.Reinject == ReinjectPhase.None, "expired");

        _c.ConfirmReinject(attempt);
        await _c.FlushAsync();

        Assert.Empty(_inj.Segments);
    }

    [Fact]
    public async Task Unconfirmed_text_is_reinjected_only_when_the_duplicate_is_explicitly_chosen()
    {
        _inj.Next = Fail(RecoveryCodes.PasteSendFailed, unknown: true);
        await Dictate(SessionState.Failed);
        var id = _c.Recovery!.RecordingId;

        _c.RequestReinject(id, includeSent: false);
        await _c.FlushAsync();
        Assert.Equal(ReinjectPhase.None, _c.Recovery!.Reinject); // 未投入分がないので始まらない
        Assert.Contains(_notices, n => n.Message.Contains("未投入"));

        _inj.Next = new InjectResult(InjectOutcome.Success);
        _c.RequestReinject(id, includeSent: true);
        await Wait.UntilAsync(() => _c.Recovery?.Reinject == ReinjectPhase.AwaitingTarget, "awaiting");
        _c.ConfirmReinject(_c.Recovery!.Attempt);
        await InState(SessionState.Idle);
        Assert.Equal([Text], _inj.Segments);
    }

    [Fact]
    public async Task Confirming_applied_in_the_failed_state_resolves_it_and_allows_the_next_recording()
    {
        _inj.Next = Fail(RecoveryCodes.PasteSendFailed, unknown: true);
        await Dictate(SessionState.Failed);
        _c.ConfirmApplied(_c.Recovery!.RecordingId);
        await InState(SessionState.Idle);
        Assert.Null(_c.Recovery);

        _inj.Next = new InjectResult(InjectOutcome.Success);
        await Dictate(SessionState.Idle);
        Assert.True(Assert.Single(_c.Recovery!.Segments).IsPlainSent);
    }

    // ── 分類 ──

    [Fact]
    public void Classification_never_reads_a_lost_response_as_not_applied()
    {
        Assert.Equal((DeliveryEffect.Unconfirmed, (string?)null), RecoveryCodes.Classify(new InjectResult(InjectOutcome.Success)));
        Assert.Equal((DeliveryEffect.NotApplied, RecoveryCodes.TargetMissing), RecoveryCodes.Classify(Fail(RecoveryCodes.TargetMissing)));
        Assert.Equal((DeliveryEffect.Unconfirmed, RecoveryCodes.PasteSendFailed), RecoveryCodes.Classify(Fail(RecoveryCodes.PasteSendFailed, unknown: true)));
        Assert.Equal((DeliveryEffect.Unconfirmed, RecoveryCodes.DeliveryUnconfirmed), RecoveryCodes.Classify(new InjectResult(InjectOutcome.Failed, "x", EffectUnknown: true)));
        Assert.Equal((DeliveryEffect.NotApplied, RecoveryCodes.InternalError), RecoveryCodes.Classify(new InjectResult(InjectOutcome.Failed, "自由文は理由コードにしない")));
        Assert.Equal((DeliveryEffect.Unconfirmed, RecoveryCodes.ClipboardRestoreFailed), RecoveryCodes.Classify(Fail(RecoveryCodes.ClipboardRestoreFailed)));
    }

    [Fact]
    public void Unknown_external_codes_collapse_to_unknown_code()
    {
        Assert.Equal("unknown_code", RecoveryCodes.Normalize("something new"));
        Assert.Equal(RecoveryCodes.TargetChanged, RecoveryCodes.Normalize(RecoveryCodes.TargetChanged));
    }

    [Fact]
    public void Injector_rejection_messages_map_to_reason_codes()
    {
        Assert.Equal(RecoveryCodes.TargetChanged, TextInjector.ReasonFor(TextInjector.TargetChangedMessage));
        Assert.Equal(RecoveryCodes.TargetMissing, TextInjector.ReasonFor("入力先のウィンドウが見つかりません"));
        Assert.Equal(RecoveryCodes.ModifierTimeout, TextInjector.ReasonFor("修飾キーが押されたままです"));
        Assert.Equal(RecoveryCodes.InternalError, TextInjector.ReasonFor("未知の文言"));
    }

    [Fact]
    public void The_copy_text_uses_the_existing_join_rule_and_skips_applied_segments()
    {
        var v = new RecoveryView(1,
            [new RecoverySegment(1, "hello", DeliveryEffect.NotApplied, "target_missing"), new RecoverySegment(2, "world", DeliveryEffect.NotApplied, "target_missing"),
             new RecoverySegment(3, "済み", DeliveryEffect.Applied, null), new RecoverySegment(4, "送出", DeliveryEffect.Unconfirmed, "delivery_unconfirmed")],
            0, ReinjectPhase.None, 0, false, 0);

        Assert.Equal("hello world", v.CopyText(false));      // 英数字の境界だけ空白を足す
        Assert.Equal("hello world送出", v.CopyText(true));
        Assert.DoesNotContain("hello", v.Segments[0].ToString()); // ToString は本文を出さない
    }

    // ── ログ ──

    [Fact]
    public async Task Diagnostics_carry_reason_codes_and_never_the_text()
    {
        _inj.Next = Fail(RecoveryCodes.TargetMissing);
        await Dictate(SessionState.Failed);

        var entries = _log.Entries;
        Assert.Contains(entries, e => e.Stage == "deliver" && e.Outcome == "not_applied" && e.Reason == RecoveryCodes.TargetMissing);
        Assert.All(entries, e =>
        {
            Assert.Equal("standalone", e.Component);
            Assert.Matches("^[0-9a-f]{32}$", e.SessionId);
            Assert.DoesNotContain(Text, e.ToString());
        });
        Assert.Single(entries.Select(e => e.SessionId).Distinct()); // 録音ごとに一つの ID
    }

    [Fact]
    public async Task A_throwing_log_does_not_stop_recording_or_recovery()
    {
        _c.Diagnostics = new ThrowingLog();
        _inj.Next = Fail(RecoveryCodes.TargetMissing);
        await Dictate(SessionState.Failed);

        Assert.Equal(Text, _c.Recovery!.DefaultCopyText);
    }

    private sealed class ThrowingLog : IDiagnosticLog
    {
        public void Write(DiagnosticEntry entry) => throw new IOException("disk full");
    }

    // ── ストリーミング ──

    private sealed class StreamHarness : IDisposable
    {
        public readonly FakeStreamingRecorder Rec = new();
        public readonly FakeInjector Inj = new() { NextTarget = new FakeTarget("t") };
        public SessionCoordinator C = null!;

        public static StreamHarness Make(Func<string, InjectResult> inject, StreamingLimits? limits = null)
        {
            var h = new StreamHarness();
            h.Inj.SegmentHandler = (t, _) => Task.FromResult(inject(t));
            var s = new StreamingSettings(true, 4);
            h.C = new SessionCoordinator(h.Rec,
                new FakeRecognitionSource((r, _) => Task.FromResult(new RecognitionResult($"文{(int)r.Pcm.Samples[0]}", "cloud"))), h.Inj, null, null, () => s);
            h.C.StreamingLimits = limits ?? new StreamingLimits { Tick = TimeSpan.FromMilliseconds(10) };
            return h;
        }

        public async Task Start() { C.Toggle(); await InState(SessionState.Recording); }
        public Task InState(SessionState st) => Wait.UntilAsync(() => C.Snapshot.State == st, $"state {st} (now {C.Snapshot.State})");
        public void Dispose() => C.Dispose();
    }

    [Fact]
    public async Task Streaming_failure_keeps_every_confirmed_segment_in_order_and_collects_accepted_ones()
    {
        using var h = StreamHarness.Make(t => t == "文2" ? Fail(RecoveryCodes.TargetChanged) : new InjectResult(InjectOutcome.Success));
        await h.Start();
        h.Rec.PushSeconds(1, 4);
        h.Rec.PushSeconds(2, 4);
        h.Rec.PushSeconds(3, 4);
        await Wait.UntilAsync(() => h.C.Held is not null, "held");
        await h.InState(SessionState.Idle);

        var v = h.C.Recovery!;
        Assert.Equal([1, 2, 3], v.Segments.Select(s => s.Seq));
        Assert.True(v.Segments[0].IsPlainSent);
        Assert.Equal(DeliveryEffect.NotApplied, v.Segments[1].Effect);
        Assert.Equal(RecoveryCodes.TargetChanged, v.Segments[1].Reason);
        Assert.Equal(DeliveryEffect.NotApplied, v.Segments[2].Effect);
        Assert.Equal(RecoveryCodes.AutoStopped, v.Segments[2].Reason);
        Assert.DoesNotContain("文3", h.Inj.Segments);       // 自動入力は止まっている
        Assert.Equal("文2文3", v.CopyText(false));          // 既定は未投入分だけ
        Assert.Equal("文1文2文3", v.CopyText(true));        // 送出済みは明示して含める
        Assert.Equal("文2", h.C.Held!.Text);                // 従来の代表も同じ区間を指す
    }

    [Fact]
    public async Task Streaming_ready_segments_past_the_output_wait_are_kept_not_discarded()
    {
        using var h = StreamHarness.Make(_ => new InjectResult(InjectOutcome.Success), new StreamingLimits { Tick = TimeSpan.FromMilliseconds(10), OutputWait = TimeSpan.FromMilliseconds(200) });
        var first = new TaskCompletionSource<InjectResult>();
        h.Inj.SegmentHandler = (t, _) => t == "文1" ? first.Task : Task.FromResult(new InjectResult(InjectOutcome.Success));
        await h.Start();
        h.Rec.PushSeconds(1, 4);
        h.Rec.PushSeconds(2, 4);
        await Wait.UntilAsync(() => h.Inj.Segments.Count >= 1, "first injecting");
        await Task.Delay(500);
        first.SetResult(new InjectResult(InjectOutcome.Success));
        h.C.Toggle();
        await h.InState(SessionState.Idle);

        Assert.Equal(["文1"], h.Inj.Segments);
        var seg2 = h.C.Recovery!.Segments.Single(s => s.Seq == 2);
        Assert.Equal("文2", seg2.Text);
        Assert.Equal(DeliveryEffect.NotApplied, seg2.Effect);
        Assert.Equal(RecoveryCodes.OutputDeadline, seg2.Reason);
    }

    [Fact]
    public async Task Streaming_cancel_does_not_discard_adopted_text()
    {
        var gate = new TaskCompletionSource<InjectResult>();
        using var h = StreamHarness.Make(_ => new InjectResult(InjectOutcome.Success));
        h.Inj.SegmentHandler = (_, _) => gate.Task;
        await h.Start();
        h.Rec.PushSeconds(1, 4);
        await Wait.UntilAsync(() => h.Inj.Segments.Count == 1, "injecting");

        h.C.Cancel();
        await h.InState(SessionState.Idle);
        Assert.Equal("文1", Assert.Single(h.C.Recovery!.Segments).Text);
        Assert.True(h.C.Recovery.Blocking); // 取消は本文を破棄しない。破棄は明示操作

        gate.SetResult(new InjectResult(InjectOutcome.Success)); // 取消の後に届いた送出結果は効果として反映する
        await Wait.UntilAsync(() => h.C.Recovery?.Segments[0].IsPlainSent == true, "late result applied");
    }
}
