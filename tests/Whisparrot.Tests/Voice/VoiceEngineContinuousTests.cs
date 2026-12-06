using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Whisparrot.Core;
using Whisparrot.Core.Settings;
using Whisparrot.Infrastructure.Voice;
using Whisparrot.Infrastructure.Polish;

namespace Whisparrot.Tests.Voice;

/// <summary>
/// Nemotron フェーズ 3: エンジンモード（voice/1）の連続認識。確定原文を seq つきで先に送り、同じ seq の整文を後で返す。
/// 使用不能な回だけ Whisper、障害・欠落では失敗で終える。設計 B §2・§3 の診断ログ（sessionId・区間番号つき、本文なし）も確認する。
/// </summary>
public sealed class VoiceEngineContinuousTests
{
    private sealed class FakeSession : IContinuousSession
    {
        private readonly Channel<ContinuousEvent> _events = Channel.CreateUnbounded<ContinuousEvent>();
        private long _sent;
        public ChannelReader<ContinuousEvent> Events => _events.Reader;
        public long Sent => Interlocked.Read(ref _sent);
        public volatile bool FailSend;
        public bool Finished { get; private set; }
        public bool Aborted { get; private set; }

        public Task SendAsync(long startSample, ReadOnlyMemory<float> pcm, CancellationToken ct)
        {
            if (FailSend) throw new InvalidOperationException("worker down");
            if (startSample != Sent) throw new InvalidOperationException("not contiguous");
            Interlocked.Add(ref _sent, pcm.Length);
            return Task.CompletedTask;
        }

        public void Emit(ContinuousEvent e) => _events.Writer.TryWrite(e);

        public Task FinishAsync(TimeSpan timeout, CancellationToken ct) { Finished = true; _events.Writer.TryComplete(); return Task.CompletedTask; }

        public Task AbortAsync(TimeSpan grace) { Aborted = true; _events.Writer.TryComplete(); return Task.CompletedTask; }
    }

    private sealed class FakeContinuous : IContinuousRecognizer
    {
        public readonly List<FakeSession> Sessions = [];
        public readonly TaskCompletionSource Ready = new();
        public ContinuousStatus Status { get; set; } = new(ContinuousState.Ready);
        public FakeSession Session => Sessions[^1];
        public Task EnsureReadyAsync(CancellationToken ct) => Status.State == ContinuousState.Ready ? Task.CompletedTask : Ready.Task.WaitAsync(ct);

        public Task<IContinuousSession> BeginAsync(long forceEndpointMs, CancellationToken ct)
        {
            var s = new FakeSession();
            lock (Sessions) Sessions.Add(s);
            return Task.FromResult<IContinuousSession>(s);
        }
    }

    private sealed class Source(Func<RecognitionSetup> prepare) : IRecognitionSource
    {
        public RecognitionSetup Prepare() => prepare();
    }

    private sealed class CapturingLog : IDiagnosticLog
    {
        private readonly ConcurrentQueue<DiagnosticEntry> _entries = new();
        public DiagnosticEntry[] Entries => _entries.ToArray();
        public void Write(DiagnosticEntry entry) => _entries.Enqueue(entry);
        public DiagnosticEntry[] Of(string stage, string outcome) => Entries.Where(e => e.Stage == stage && e.Outcome == outcome).ToArray();
    }

    private static StreamingLimits Fast() => new() { Tick = TimeSpan.FromMilliseconds(10) };

    private static RecognitionSetup.Ready Continuous(FakeContinuous c, RecognitionFallback? fallback = null) =>
        new(RecognitionEngine.Local, (_, _) => throw new InvalidOperationException("whisper must not run"), null, null, c, fallback);

    private static void AssertContract(VoiceTestHost h, string id) => Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));

    private static JsonObject Raw(VoiceTestHost h, string id, int seq) =>
        h.ForSession(id).Single(e => (string?)e["type"] == "segment.raw" && (int?)e["seq"] == seq);

    private static Task UntilRaw(VoiceTestHost h, string id, int seq) =>
        h.UntilAsync(_ => h.ForSession(id).Any(e => (string?)e["type"] == "segment.raw" && (int?)e["seq"] == seq), $"raw {seq}");

    private static async Task<(VoiceTestHost Host, FakeContinuous Cont, CapturingLog Log)> StartAsync(
        Func<string, CancellationToken, Task<PolishResult>>? polish = null, StreamingLimits? limits = null, Action<FakeContinuous>? setup = null)
    {
        var cont = new FakeContinuous();
        setup?.Invoke(cont);
        var log = new CapturingLog();
        var rig = new EngineRig(polish: polish, limits: limits ?? Fast(), source: new Source(() => Continuous(cont)));
        rig.Coordinator.Diagnostics = log;
        var host = await VoiceTestHost.StartAsync(rig, diagnostics: log);
        return (host, cont, log);
    }

    private static async Task<string> BeginSendingAsync(VoiceTestHost h, FakeContinuous c, JsonObject? context = null)
    {
        var id = await h.BeginAsync(context);
        h.Rig.Recorder.Push(0.1f, 5120 * 2);
        await Wait.UntilAsync(() => c.Sessions.Count > 0 && c.Session.Sent >= 10240, "audio sent");
        return id;
    }

    // ── 確定原文の先行送出と整文 ──

    [Fact]
    public async Task Each_final_is_a_raw_with_a_seq_first_and_the_polished_text_follows_with_the_same_seq()
    {
        var (h, c, _) = await StartAsync(polish: (s, _) => Task.FromResult(PolishResult.Success("整:" + s)));
        await using var _h = h;
        var id = await BeginSendingAsync(h, c);
        c.Session.Emit(new ContinuousFinal("こんにちは", 5120, false));
        c.Session.Emit(new ContinuousFinal("世界", 10240, false));
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal("こんにちは", (string?)Raw(h, id, 1)["text"]);
        Assert.Equal("pending", (string?)Raw(h, id, 1)["polish"]);
        Assert.Equal("世界", (string?)Raw(h, id, 2)["text"]);
        var polished = h.ForSession(id).Where(e => (string?)e["type"] == "segment.polished").ToDictionary(e => (int)e["seq"]!, e => (string?)e["text"]);
        Assert.Equal("整:こんにちは", polished[1]);
        Assert.Equal("整:世界", polished[2]);
        var end = h.ForSession(id)[^1];
        Assert.Equal("completed", (string?)end["status"]);
        Assert.Equal(2, (int?)end["lastSeq"]);
        Assert.True(c.Session.Finished);
    }

    [Fact]
    public async Task Polish_gets_the_previous_raw_as_read_only_context_next_to_the_document_context()
    {
        var (h, c, _) = await StartAsync(polish: (s, _) => Task.FromResult(PolishResult.Success(s)));
        await using var _h = h;
        var id = await BeginSendingAsync(h, c, new JsonObject { ["before"] = "前の文章", ["after"] = "" });
        c.Session.Emit(new ContinuousFinal("一つめ", 5120, false));
        await UntilRaw(h, id, 1);
        c.Session.Emit(new ContinuousFinal(new string('あ', 250), 10240, false));
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        var inputs = h.Rig.PolishInputs.ToArray();
        var first = inputs.Single(i => i.Utterance == "一つめ");
        Assert.Equal("", first.Context!.Previous);
        Assert.Equal("前の文章", first.Context.Before);
        var second = inputs.Single(i => i.Utterance.StartsWith('あ'));
        Assert.Equal("一つめ", second.Context!.Previous);
        Assert.Equal("前の文章", second.Context.Before);
    }

    [Fact]
    public async Task Previous_raw_is_capped_at_200_characters_and_written_to_the_polish_request()
    {
        var (h, c, _) = await StartAsync(polish: (s, _) => Task.FromResult(PolishResult.Success(s)));
        await using var _h = h;
        var id = await BeginSendingAsync(h, c);
        c.Session.Emit(new ContinuousFinal(new string('あ', 250), 5120, false));
        await UntilRaw(h, id, 1);
        c.Session.Emit(new ContinuousFinal("次", 10240, false));
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        var second = h.Rig.PolishInputs.Single(i => i.Utterance == "次");
        Assert.Equal(PolishContext.PreviousMaxScalars, second.Context!.Previous.Length);
        var body = PolishPrompts.UserContentFor(second);
        Assert.Contains("\"previous\"", body);
        Assert.Contains("previous", PolishPrompts.ContextInstructions);
    }

    [Fact]
    public async Task A_polish_that_misses_the_three_second_cutoff_falls_back_to_the_raw_with_a_timeout_code()
    {
        var never = new TaskCompletionSource<PolishResult>();
        var limits = Fast() with { ContinuousPolishCutoff = TimeSpan.FromMilliseconds(150) };
        var (h, c, log) = await StartAsync(polish: (_, ct) => never.Task.WaitAsync(ct), limits: limits);
        await using var _h = h;
        var id = await BeginSendingAsync(h, c);
        c.Session.Emit(new ContinuousFinal("遅い整文", 5120, false));
        await h.UntilAsync(_ => h.ForSession(id).Any(e => (string?)e["type"] == "segment.polished"), "polished fallback");
        var p = h.ForSession(id).Single(e => (string?)e["type"] == "segment.polished");
        Assert.Equal("failed", (string?)p["status"]);
        Assert.Equal("timeout", (string?)p["code"]);
        Assert.Equal("遅い整文", (string?)Raw(h, id, 1)["text"]); // 原文は先に送出済みで残る
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        var entry = Assert.Single(log.Of("polish", "fallback"));
        Assert.Equal(1, entry.Seq);
        Assert.Equal(RecoveryCodes.PolishRunDeadline, entry.Reason);
        Assert.Equal(150, entry.BudgetMs);
    }

    [Fact]
    public async Task An_empty_final_takes_a_seq_and_is_sent_as_silent()
    {
        var (h, c, log) = await StartAsync();
        await using var _h = h;
        var id = await BeginSendingAsync(h, c);
        c.Session.Emit(new ContinuousFinal("  ", 5120, false));
        c.Session.Emit(new ContinuousFinal("本文", 10240, false));
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal("silent", (string?)Raw(h, id, 1)["status"]);
        Assert.Equal("本文", (string?)Raw(h, id, 2)["text"]);
        Assert.Equal("off", (string?)Raw(h, id, 2)["polish"]);
        Assert.Contains(log.Of("segment", "silent_empty"), e => e.Seq == 1);
    }

    [Fact]
    public async Task While_the_worker_is_preparing_the_start_is_announced_and_buffered_audio_is_caught_up()
    {
        var (h, c, _) = await StartAsync(setup: c => c.Status = new(ContinuousState.Preparing));
        await using var _h = h;
        var id = await h.BeginAsync(); // session.start はウォームアップ中でも届く
        Assert.Contains(h.ForSession(id), e => (string?)e["type"] == "session.start");
        h.Rig.Recorder.Push(0.1f, 5120 * 3);
        await Task.Delay(50);
        Assert.Empty(c.Sessions);
        c.Status = new(ContinuousState.Ready);
        c.Ready.SetResult();
        await Wait.UntilAsync(() => c.Sessions.Count > 0 && c.Session.Sent == 5120 * 3, "caught up");
        c.Session.Emit(new ContinuousFinal("準備後", 15360, false));
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal("準備後", (string?)Raw(h, id, 1)["text"]);
    }

    // ── 使用不能・障害・欠落 ──

    [Fact]
    public async Task An_unusable_nemotron_uses_whisper_for_that_session_only_and_the_fallback_is_logged()
    {
        var cont = new FakeContinuous();
        var log = new CapturingLog();
        var fallbackOnce = true;
        var rig = new EngineRig(limits: Fast(), source: new Source(() =>
        {
            if (!fallbackOnce) return Continuous(cont);
            fallbackOnce = false;
            return new RecognitionSetup.Ready(RecognitionEngine.Local, (r, _) => Task.FromResult(new RecognitionResult($"文{(int)r.Pcm.Samples[0]}", "whisper")), null, null, null,
                new RecognitionFallback("Nemotron を使えないため", RecoveryCodes.NemotronModelMissing));
        }));
        rig.Coordinator.Diagnostics = log;
        await using var h = await VoiceTestHost.StartAsync(rig, diagnostics: log);

        var a = await h.BeginAsync();
        h.Rig.Segment(1);
        await UntilRaw(h, a, 1);
        Assert.Equal("文1", (string?)Raw(h, a, 1)["text"]); // Whisper の固定長区間
        await h.StopAsync(a);
        await h.UntilEndAsync(a);
        AssertContract(h, a);
        var fb = Assert.Single(log.Of("recognizer", "fallback"));
        Assert.Equal(a, fb.SessionId);
        Assert.Equal(RecoveryCodes.NemotronModelMissing, fb.Reason);
        Assert.Equal("engine", fb.Component);

        var b = await BeginSendingAsync(h, cont); // 次の回は Nemotron へ戻る（設定は書き換えない）
        cont.Session.Emit(new ContinuousFinal("戻った", 10240, false));
        await h.StopAsync(b);
        await h.UntilEndAsync(b);
        Assert.Equal("戻った", (string?)Raw(h, b, 1)["text"]);
        Assert.Single(log.Of("recognizer", "fallback"));
    }

    [Fact]
    public async Task When_neither_nemotron_nor_whisper_is_usable_the_session_ends_failed_without_a_start()
    {
        var log = new CapturingLog();
        var rig = new EngineRig(limits: Fast(), source: new Source(() => new RecognitionSetup.Unconfigured("両方使えません")));
        rig.Coordinator.Diagnostics = log;
        await using var h = await VoiceTestHost.StartAsync(rig, diagnostics: log);
        var id = await h.BeginAsync();
        var events = h.ForSession(id);
        var end = Assert.Single(events);
        Assert.Equal("session.end", (string?)end["type"]);
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("recognition_failed", (string?)end["code"]);
        Assert.Equal(0, (int?)end["lastSeq"]);
        var e = Assert.Single(log.Of("session", "begin_rejected"));
        Assert.Equal(id, e.SessionId);
        Assert.Equal(RecoveryCodes.RecognitionUnavailable, e.Reason);
    }

    [Fact]
    public async Task A_worker_failure_ends_the_session_failed_and_keeps_the_raws_already_sent()
    {
        var (h, c, log) = await StartAsync();
        await using var _h = h;
        var id = await BeginSendingAsync(h, c);
        c.Session.Emit(new ContinuousFinal("確定済み", 5120, false));
        await UntilRaw(h, id, 1);
        c.Session.FailSend = true;
        h.Rig.Recorder.Push(0.1f, 5120);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        var end = h.ForSession(id)[^1];
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("recognition_failed", (string?)end["code"]);
        Assert.Equal(1, (int?)end["lastSeq"]);
        Assert.Equal("確定済み", (string?)Raw(h, id, 1)["text"]);
        Assert.Contains(log.Of("recognizer", "failed"), e => e.Reason == RecoveryCodes.NemotronWorkerFailed && e.SessionId == id);
        Assert.Contains(log.Of("stream", "failed"), e => e.Reason == "recognition_failed");
    }

    [Fact]
    public async Task A_gap_in_the_audio_stops_recording_and_ends_failed_after_the_earlier_finals()
    {
        var (h, c, log) = await StartAsync();
        await using var _h = h;
        var id = await BeginSendingAsync(h, c);
        c.Session.Emit(new ContinuousFinal("欠落より前", 10240, false));
        await UntilRaw(h, id, 1);
        h.Rig.Recorder.Skip(5120);
        h.Rig.Recorder.Push(0.1f, 5120); // サンプル飛び
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        var end = h.ForSession(id)[^1];
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("overloaded", (string?)end["code"]);
        Assert.Equal(1, (int?)end["lastSeq"]);
        Assert.Contains(log.Of("recognizer", "audio_lost"), e => e.Reason == RecoveryCodes.AudioLost);
    }

    [Fact]
    public async Task Audio_waiting_beyond_the_buffer_limit_ends_failed_with_overloaded()
    {
        var limits = Fast() with { ContinuousBuffer = TimeSpan.FromSeconds(1) };
        var (h, c, log) = await StartAsync(limits: limits, setup: c => c.Status = new(ContinuousState.Preparing));
        await using var _h = h;
        var id = await h.BeginAsync();
        h.Rig.Recorder.PushSeconds(0.1f, 2); // 準備が終わらないまま 1 秒の上限を越える
        c.Ready.SetResult();
        c.Status = new(ContinuousState.Ready);
        await h.UntilEndAsync(id);
        var end = h.ForSession(id)[^1];
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("overloaded", (string?)end["code"]);
        Assert.Contains(log.Of("recognizer", "audio_lost"), e => e.Reason == RecoveryCodes.RecognitionBehind);
    }

    [Fact]
    public async Task Cancel_ends_cancelled_and_aborts_the_worker_session()
    {
        var (h, c, _) = await StartAsync();
        await using var _h = h;
        var id = await BeginSendingAsync(h, c);
        c.Session.Emit(new ContinuousFinal("取消前", 5120, false));
        await UntilRaw(h, id, 1);
        await h.CancelAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal("cancelled", (string?)h.ForSession(id)[^1]["status"]);
        await Wait.UntilAsync(() => c.Session.Aborted, "worker session aborted");
    }

    [Fact]
    public async Task A_second_session_on_the_same_connection_reuses_the_recognizer()
    {
        var (h, c, _) = await StartAsync();
        await using var _h = h;
        var a = await BeginSendingAsync(h, c);
        c.Session.Emit(new ContinuousFinal("一回目", 10240, false));
        await h.StopAsync(a);
        await h.UntilEndAsync(a);
        var b = await BeginSendingAsync(h, c);
        c.Session.Emit(new ContinuousFinal("二回目", 10240, false));
        await h.StopAsync(b);
        await h.UntilEndAsync(b);
        AssertContract(h, a);
        AssertContract(h, b);
        Assert.Equal(2, c.Sessions.Count);
        Assert.Equal("二回目", (string?)Raw(h, b, 1)["text"]);
        Assert.Equal(1, (int?)Raw(h, b, 1)["seq"]);
    }

    // ── 診断（設計 B §2）──

    [Fact]
    public async Task Diagnostics_are_keyed_by_the_voice_session_id_with_known_codes_and_no_text()
    {
        var limits = Fast() with { ContinuousPolishCutoff = TimeSpan.FromMilliseconds(100) };
        var (h, c, log) = await StartAsync(polish: (_, ct) => new TaskCompletionSource<PolishResult>().Task.WaitAsync(ct), limits: limits);
        await using var _h = h;
        var id = await BeginSendingAsync(h, c);
        c.Session.Emit(new ContinuousFinal("秘密の本文ABC", 5120, false));
        c.Session.Emit(new ContinuousFinal("", 10240, false));
        await h.UntilAsync(_ => h.ForSession(id).Any(e => (string?)e["type"] == "segment.polished"), "polished");
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        await Wait.UntilAsync(() => log.Of("stream", "completed").Length == 1, "completed log");
        var entries = log.Entries.Where(e => e.SessionId.Length > 0).ToArray();
        Assert.NotEmpty(entries);
        Assert.All(entries, e =>
        {
            Assert.Equal("engine", e.Component);
            Assert.Equal(id, e.SessionId);
            if (e.Reason is not null) Assert.True(RecoveryCodes.IsKnown(e.Reason), e.Reason);
            Assert.DoesNotContain("秘密", e.ToString());
        });
        Assert.Contains(entries, e => e is { Stage: "raw", Outcome: "emitted", Seq: 1, StageMs: not null });
        Assert.Contains(entries, e => e is { Stage: "polish", Outcome: "fallback", Seq: 1 });
        var summary = log.Of("summary", "polish_fallback");
        Assert.Equal(1, Assert.Single(summary).QueueDepth); // completed でも整文フォールバックの区間数を残す
        Assert.Equal(1, Assert.Single(log.Of("summary", "silent")).QueueDepth);
    }

    [Fact]
    public async Task The_engine_diagnostic_log_never_receives_segment_text_even_through_the_jsonl_writer()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wp-diag-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var jsonl = new Whisparrot.Infrastructure.Logging.JsonlDiagnosticLog(dir, "test", component: "engine");
            var cont = new FakeContinuous();
            var rig = new EngineRig(polish: (s, _) => Task.FromResult(PolishResult.Success(s)), limits: Fast(), source: new Source(() => Continuous(cont)));
            rig.Coordinator.Diagnostics = jsonl;
            await using var h = await VoiceTestHost.StartAsync(rig, diagnostics: jsonl);
            var id = await BeginSendingAsync(h, cont);
            cont.Session.Emit(new ContinuousFinal("機密テキストXYZ", 5120, false));
            await h.StopAsync(id);
            await h.UntilEndAsync(id);
            await jsonl.FlushAsync();
            var text = string.Join("\n", Directory.GetFiles(dir).Select(File.ReadAllText));
            Assert.Contains(id, text);
            Assert.Contains("\"component\":\"engine\"", text);
            Assert.DoesNotContain("機密", text);
            Assert.DoesNotContain("XYZ", text);
            Assert.DoesNotContain("unknown_code", text);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ── Hane 連携の失敗の記録（設計 B §3 の whisparrot 側）──

    [Fact]
    public async Task A_second_begin_while_a_session_is_active_is_logged_as_session_active_and_closes_the_connection()
    {
        var (h, c, log) = await StartAsync();
        await using var _h = h;
        var id = await h.BeginAsync();
        var second = VoiceTestHost.NewSessionId();
        await h.BeginAsync(sessionId: second, waitFirstEvent: false);
        await Wait.UntilAsync(() => log.Of("session", "begin_rejected").Length == 1, "begin_rejected");
        var e = log.Of("session", "begin_rejected").Single();
        Assert.Equal(second, e.SessionId);
        Assert.Equal(RecoveryCodes.SessionActive, e.Reason);
        await Wait.UntilAsync(() => log.Of("link", "disconnected").Length == 1, "disconnected");
        Assert.Contains(log.Of("link", "session_lost"), x => x.SessionId == id && x.Reason == RecoveryCodes.ConnectionLost); // 契約違反で閉じ、進行中の録音は失われる
    }

    [Fact]
    public async Task An_unknown_stop_and_a_protocol_violation_are_logged_with_fixed_reasons()
    {
        var (h, _, log) = await StartAsync();
        await using var _h = h;
        var stale = VoiceTestHost.NewSessionId();
        await h.StopAsync(stale);
        await Wait.UntilAsync(() => log.Of("link", "stale_command").Length == 1, "stale_command");
        Assert.Equal(stale, log.Of("link", "stale_command").Single().SessionId);
        Assert.Equal(RecoveryCodes.UnknownSession, log.Of("link", "stale_command").Single().Reason);
        await h.SendAsync(new JsonObject { ["type"] = "nonsense" });
        await Wait.UntilAsync(() => log.Of("link", "contract_violation").Length == 1, "contract_violation");
        Assert.Equal(RecoveryCodes.ProtocolRejected, log.Of("link", "contract_violation").Single().Reason);
    }

    [Fact]
    public async Task Connection_loss_with_an_active_session_is_logged_once_with_the_session_id()
    {
        var (h, c, log) = await StartAsync();
        await using var _h = h;
        var id = await BeginSendingAsync(h, c);
        h.Disconnect();
        await Wait.UntilAsync(() => log.Of("link", "disconnected").Length == 1, "disconnected");
        var lost = Assert.Single(log.Of("link", "session_lost"));
        Assert.Equal(id, lost.SessionId);
        Assert.Equal(RecoveryCodes.ConnectionLost, lost.Reason);
    }

    [Fact]
    public async Task A_server_that_is_not_the_parent_is_logged_as_a_handshake_failure_without_sending_hello()
    {
        var log = new CapturingLog();
        var rig = new EngineRig(limits: Fast());
        await using var h = await VoiceTestHost.StartAsync(rig, serverPid: 1, diagnostics: log);
        var code = await h.Engine!;
        Assert.Equal(VoiceEngineHost.ExitHandshake, code);
        var e = Assert.Single(log.Of("link", "hello_failed"));
        Assert.Equal(RecoveryCodes.ServerMismatch, e.Reason);
    }

    [Fact]
    public async Task The_handshake_hook_runs_once_after_hello_ok()
    {
        var calls = 0;
        var rig = new EngineRig(limits: Fast());
        await using var h = await VoiceTestHost.StartAsync(rig, onHandshake: () => Interlocked.Increment(ref calls));
        await Wait.UntilAsync(() => Volatile.Read(ref calls) == 1, "handshake hook");
        await h.BeginAsync();
        Assert.Equal(1, Volatile.Read(ref calls));
    }
}
