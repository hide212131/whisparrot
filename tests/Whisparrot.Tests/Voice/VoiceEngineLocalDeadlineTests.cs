using System.Collections.Concurrent;
using System.Diagnostics;
using Whisparrot.Core;
using Whisparrot.Core.Settings;

namespace Whisparrot.Tests.Voice;

/// <summary>
/// エンジンのローカル認識の期限・回収・競合（偽時計・偽の認識器）。結果期限は区間確定から 24 秒、実行中の区間は論理終端するだけで認識の呼び出しは取り消さず、
/// 応答を読み切って捨ててから次の区間へ進む。子の回収対象の失敗はセッション中に一度だけ再準備する。
/// </summary>
[Collection("PerfTrace")] // PerfTrace.Sink は静的なので、差し替えるテスト同士は直列にする
public sealed class VoiceEngineLocalDeadlineTests
{
    /// <summary>手で進める単調時計（<see cref="Stopwatch.Frequency"/> の刻み）。</summary>
    private sealed class ManualClock
    {
        private long _t = Stopwatch.Frequency * 1000L;
        public long Now() => Interlocked.Read(ref _t);
        public void Advance(double seconds) => Interlocked.Add(ref _t, (long)(seconds * Stopwatch.Frequency));
    }

    private sealed class FakeLocal : IWarmableRecognizer
    {
        public Func<int, Task>? Warm { get; init; }
        public Func<RecognitionRequest, int, CancellationToken, Task<RecognitionResult>>? Handler { get; init; }
        public ConcurrentQueue<CancellationToken> Tokens { get; } = new();
        public int Warmed;
        public int Recognized;
        public string? CheckReady() => null;

        public Task WarmUpAsync(CancellationToken ct)
        {
            var n = Interlocked.Increment(ref Warmed);
            return Warm?.Invoke(n) ?? Task.CompletedTask;
        }

        public Task<RecognitionResult> RecognizeAsync(RecognitionRequest request, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref Recognized);
            Tokens.Enqueue(ct);
            return Handler?.Invoke(request, n, ct) ?? Task.FromResult(new RecognitionResult($"文{(int)request.Pcm.Samples[0]}", "cpu"));
        }

        public void Dispose() { }
    }

    private static StreamingLimits Fast() => new() { Tick = TimeSpan.FromMilliseconds(10) };

    private static EngineRig Rig(FakeLocal local, ManualClock clock, StreamingLimits? limits = null, bool defaultLocalInterval = false)
    {
        var rig = new EngineRig(limits: limits ?? Fast(), source: new FixedRecognitionSource(local), defaultLocalInterval: defaultLocalInterval);
        rig.Coordinator.Clock = clock.Now;
        return rig;
    }

    private static JsonObjectList Raws(VoiceTestHost h, string id) => new(h.ForSession(id).Where(e => (string)e["type"]! == "segment.raw"));

    private sealed class JsonObjectList(IEnumerable<System.Text.Json.Nodes.JsonObject> items) : List<System.Text.Json.Nodes.JsonObject>(items);

    private static Task CutsAsync(EngineRig rig, int n) => Wait.UntilAsync(() => rig.Coordinator.CutCount >= n, $"{n} segment(s) cut");

    private static Task UntilRaw(VoiceTestHost h, string id, int seq, string status, string? codeOrText = null) =>
        h.UntilAsync(_ => Raws(h, id).Any(e => (int)e["seq"]! == seq && (string)e["status"]! == status
                                              && (codeOrText is null || (string?)e["code"] == codeOrText || (string?)e["text"] == codeOrText)),
            $"raw {seq} {status} {codeOrText}");

    [Fact]
    public async Task Running_segment_is_terminated_at_24s_without_cancelling_the_call_and_the_next_segment_succeeds_on_the_same_recognizer()
    {
        var gate = new TaskCompletionSource();
        var local = new FakeLocal
        {
            Handler = async (r, n, _) =>
            {
                if (n == 1) { await gate.Task; return new RecognitionResult("遅れた結果", "cpu"); } // 取消を無視して遅れて成功する子
                return new RecognitionResult($"文{(int)r.Pcm.Samples[0]}", "cpu");
            },
        };
        var clock = new ManualClock();
        var rig = Rig(local, clock);
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        await CutsAsync(rig, 1);
        await Wait.UntilAsync(() => local.Recognized == 1, "segment 1 in flight");
        clock.Advance(20);
        rig.Segment(2);
        await CutsAsync(rig, 2);
        clock.Advance(5); // 区間 1 は確定から 25 秒、区間 2 は 5 秒
        await UntilRaw(h, id, 1, "failed", "timeout");
        Assert.False(local.Tokens.First().IsCancellationRequested); // 結果期限は子の呼び出しの取消に渡さない
        Assert.Equal(1, local.Recognized);                          // 実行枠は物理的な終了まで返らず、区間 2 はまだ送られない
        gate.SetResult();                                           // 遅れた応答を読み切って捨て、同じ認識器で区間 2 へ進む
        await UntilRaw(h, id, 2, "ok", "文2");
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
        var end = h.ForSession(id)[^1];
        Assert.Equal("completed", (string?)end["status"]);
        Assert.Equal(2, (int?)end["lastSeq"]);
        Assert.DoesNotContain(Raws(h, id), e => (string?)e["text"] == "遅れた結果"); // 後着の成功は失敗を差し替えない
        Assert.Equal(1, local.Warmed);   // 子の再準備（コールド起動）は起きない
        Assert.Equal(2, local.Recognized);
    }

    [Fact]
    public async Task A_success_that_arrives_after_the_deadline_is_rejected_even_before_the_next_tick()
    {
        var gate = new TaskCompletionSource();
        var local = new FakeLocal { Handler = async (_, _, _) => { await gate.Task; return new RecognitionResult("遅い成功", "cpu"); } };
        var clock = new ManualClock();
        var rig = Rig(local, clock, Fast() with { Tick = TimeSpan.FromHours(1) }); // 点検 Tick は来ない
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        await Wait.UntilAsync(() => local.Recognized == 1, "in flight");
        clock.Advance(24.5);
        gate.SetResult(); // 期限を過ぎてから、Tick より先に成功が届く
        await UntilRaw(h, id, 1, "failed", "timeout");
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
        Assert.DoesNotContain(Raws(h, id), e => (string)e["status"]! == "ok");
    }

    [Fact]
    public async Task Queued_segments_expire_24s_after_confirmation_without_being_sent_and_each_is_failed_once()
    {
        var gate = new TaskCompletionSource();
        var local = new FakeLocal { Handler = async (_, _, ct) => { await gate.Task; return new RecognitionResult("x", "cpu"); } };
        var clock = new ManualClock();
        var rig = Rig(local, clock);
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        rig.Segment(2);
        await CutsAsync(rig, 2);
        await Wait.UntilAsync(() => local.Recognized == 1, "segment 1 in flight");
        clock.Advance(24.1);
        await UntilRaw(h, id, 2, "failed", "timeout");
        Assert.Equal(1, local.Recognized); // 待機中だった区間 2 は認識へ渡らない
        Assert.Equal(["failed", "failed"], Raws(h, id).Select(e => (string)e["status"]!).ToArray());
        gate.SetResult();
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
        Assert.Equal(2, Raws(h, id).Count); // 一度だけ
    }

    [Fact]
    public async Task Drain_ends_at_the_earlier_of_segment_deadline_and_25s_after_intake_and_reclaims_the_running_call()
    {
        var gate = new TaskCompletionSource();
        var local = new FakeLocal { Handler = async (_, n, ct) => { if (n == 1) await gate.Task; return new RecognitionResult("x", "cpu"); } };
        var clock = new ManualClock();
        var rig = Rig(local, clock);
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);                 // t=0 確定、認識が止まる
        rig.Segment(2, 1.0);            // 先頭 1 秒は区間にならず、停止時の末尾として確定する
        await CutsAsync(rig, 1);
        clock.Advance(10);
        await h.StopAsync(id);          // t=10: 末尾（区間 2）を確定し、取り込み完了
        await CutsAsync(rig, 2);
        clock.Advance(14.1);            // t=24.1: 区間 1 が期限
        await UntilRaw(h, id, 1, "failed", "timeout");
        Assert.DoesNotContain(h.ForSession(id), e => (string?)e["type"] == "session.end"); // 区間 2 は確定から 14 秒、まだ生きている
        clock.Advance(10);              // t=34.1: 区間 2 が確定から 24 秒（取り込み完了 +25 秒 = 35 より前）
        await h.UntilEndAsync(id);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
        var end = h.ForSession(id)[^1];
        Assert.Equal("completed", (string?)end["status"]);
        Assert.Equal(2, (int?)end["lastSeq"]);
        Assert.All(Raws(h, id), e => Assert.Equal("timeout", (string?)e["code"]));
        await Wait.UntilAsync(() => local.Tokens.First().IsCancellationRequested, "running call reclaimed at session end");
        gate.TrySetResult();
    }

    [Fact]
    public async Task A_fault_fails_that_segment_and_reprepares_once_then_the_session_continues()
    {
        var local = new FakeLocal
        {
            Handler = (r, n, _) => n == 1
                ? Task.FromException<RecognitionResult>(new RecognitionFaultException("子が回収対象になりました"))
                : Task.FromResult(new RecognitionResult($"文{(int)r.Pcm.Samples[0]}", "cpu")),
        };
        var rig = Rig(local, new ManualClock());
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        rig.Segment(2);
        rig.Segment(3);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
        Assert.Equal(["failed", "ok", "ok"], Raws(h, id).Select(e => (string)e["status"]!).ToArray());
        Assert.Equal("recognition_failed", (string?)Raws(h, id)[0]["code"]);
        Assert.Equal(2, local.Warmed); // 初回 + セッション中の再準備が一度
        Assert.Equal("completed", (string?)h.ForSession(id)[^1]["status"]);
    }

    [Fact]
    public async Task A_second_fault_after_the_reprepare_ends_the_session_as_recognition_failed()
    {
        var local = new FakeLocal { Handler = (_, _, _) => Task.FromException<RecognitionResult>(new RecognitionFaultException("回収")) };
        var rig = Rig(local, new ManualClock());
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        rig.Segment(2);
        rig.Segment(3);
        await h.UntilEndAsync(id);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
        var end = h.ForSession(id)[^1];
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("recognition_failed", (string?)end["code"]);
        Assert.Equal(1, (int?)end["lastSeq"]); // 失敗終端した区間 1 の原文までが送出済み
        Assert.Equal(2, local.Warmed);          // 再準備は一度だけ
        Assert.Equal(2, local.Recognized);      // 区間 3 は送られない
    }

    [Fact]
    public async Task A_failed_reprepare_ends_the_session_as_recognition_failed()
    {
        var local = new FakeLocal
        {
            Handler = (_, _, _) => Task.FromException<RecognitionResult>(new RecognitionFaultException("回収")),
            Warm = n => n == 1 ? Task.CompletedTask : Task.FromException(new RecognitionException("再準備できません")),
        };
        var rig = Rig(local, new ManualClock());
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        rig.Segment(2);
        await h.UntilEndAsync(id);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
        Assert.Equal("recognition_failed", (string?)h.ForSession(id)[^1]["code"]);
        Assert.Equal(2, local.Warmed);
        Assert.Equal(1, local.Recognized);
    }

    [Fact]
    public async Task A_recoverable_error_does_not_reprepare()
    {
        var local = new FakeLocal
        {
            Handler = (r, n, _) => n == 1
                ? Task.FromException<RecognitionResult>(new RecognitionException("認識に失敗しました"))
                : Task.FromResult(new RecognitionResult("文", "cpu")),
        };
        var rig = Rig(local, new ManualClock());
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        rig.Segment(2);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Equal(1, local.Warmed);
        Assert.Equal(["failed", "ok"], Raws(h, id).Select(e => (string)e["status"]!).ToArray());
    }

    [Fact]
    public async Task A_running_call_that_ended_its_segment_by_deadline_still_holds_a_buffer_slot()
    {
        var gate = new TaskCompletionSource();
        var local = new FakeLocal { Handler = async (r, n, _) => { if (n == 1) await gate.Task; return new RecognitionResult($"文{(int)r.Pcm.Samples[0]}", "cpu"); } };
        var clock = new ManualClock();
        var rig = Rig(local, clock, Fast() with { MaxBufferedSegments = 2 });
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        await CutsAsync(rig, 1);
        await Wait.UntilAsync(() => local.Recognized == 1, "in flight");
        clock.Advance(20);
        rig.Segment(2);
        await CutsAsync(rig, 2);
        clock.Advance(5);                       // 区間 1 は論理終端（実行は続く）、区間 2 は待機中
        await UntilRaw(h, id, 1, "failed", "timeout");
        rig.Segment(3);                         // 待機 1 + 論理終端済みの実行中 1 = 保持上限 2
        await CutsAsync(rig, 3);
        gate.SetResult();
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
        var raws = Raws(h, id);
        Assert.Equal(["failed", "ok", "failed"], raws.Select(e => (string)e["status"]!).ToArray());
        Assert.Equal("overloaded", (string?)raws[2]["code"]);
    }

    [Fact]
    public async Task Segments_wait_for_the_recognizer_to_become_ready_and_are_then_processed()
    {
        var warmGate = new TaskCompletionSource();
        var local = new FakeLocal { Warm = _ => warmGate.Task };
        var rig = Rig(local, new ManualClock());
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        await CutsAsync(rig, 1);
        await Task.Delay(150);
        Assert.Equal(0, local.Recognized); // Ready の前は認識へ渡さない
        warmGate.SetResult();
        await UntilRaw(h, id, 1, "ok", "文1");
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));
    }

    [Fact]
    public async Task Segments_that_waited_for_preparation_past_the_deadline_expire_without_being_sent()
    {
        var warmGate = new TaskCompletionSource();
        var local = new FakeLocal { Warm = _ => warmGate.Task };
        var clock = new ManualClock();
        var rig = Rig(local, clock);
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1);
        await CutsAsync(rig, 1);
        clock.Advance(24.5);
        await UntilRaw(h, id, 1, "failed", "timeout");
        warmGate.SetResult();
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Equal(0, local.Recognized);
        Assert.Equal("completed", (string?)h.ForSession(id)[^1]["status"]);
    }

    // ── 区間長 ──

    [Fact]
    public void Engine_interval_defaults_to_12s_for_local_and_keeps_the_shared_setting_for_cloud()
    {
        var cfg = new StreamingSettings(false, 8);
        Assert.Equal(12, SessionCoordinator.EngineIntervalSeconds(cfg, RecognitionEngine.Local));
        Assert.Equal(8, SessionCoordinator.EngineIntervalSeconds(cfg, RecognitionEngine.Cloud));
        Assert.Equal(4, SessionCoordinator.EngineIntervalSeconds(cfg with { LocalIntervalSeconds = 4 }, RecognitionEngine.Local));
        Assert.Equal(20, SessionCoordinator.EngineIntervalSeconds(cfg with { LocalIntervalSeconds = 20 }, RecognitionEngine.Local));
        Assert.Equal(8, SessionCoordinator.EngineIntervalSeconds(cfg with { LocalIntervalSeconds = 20 }, RecognitionEngine.Cloud));
        Assert.Equal(20, SessionCoordinator.EngineIntervalSeconds(cfg with { LocalIntervalSeconds = 99 }, RecognitionEngine.Local)); // 範囲外は丸める（検証は設定読込側）
        Assert.Equal(4, SessionCoordinator.EngineIntervalSeconds(cfg with { LocalIntervalSeconds = 1 }, RecognitionEngine.Local));
    }

    [Fact]
    public async Task Local_engine_cuts_segments_at_12s_by_default()
    {
        var local = new FakeLocal();
        var rig = Rig(local, new ManualClock(), defaultLocalInterval: true);
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        rig.Segment(1, 11.9);
        await Task.Delay(250);
        Assert.Equal(0, rig.Coordinator.CutCount); // 11.9 秒ではまだ確定しない
        rig.Segment(1, 0.1);
        await CutsAsync(rig, 1);
        await UntilRaw(h, id, 1, "ok", "文1");
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        Assert.Equal(1, rig.Coordinator.CutCount);
    }

    // ── 計測の記録 ──

    [Fact]
    public async Task Perf_trace_records_only_names_and_numbers()
    {
        var events = new ConcurrentQueue<PerfEvent>();
        var local = new FakeLocal();
        var rig = Rig(local, new ManualClock());
        var previous = PerfTrace.Sink;
        PerfTrace.Sink = e => { previous?.Invoke(e); events.Enqueue(e); };
        try
        {
            await using var h = await VoiceTestHost.StartAsync(rig);
            var id = await h.BeginAsync();
            rig.Segment(1);
            await UntilRaw(h, id, 1, "ok", "文1");
            await h.StopAsync(id);
            await h.UntilEndAsync(id);
        }
        finally { PerfTrace.Sink = previous; }
        var names = events.Select(e => e.Name).ToHashSet();
        var expectedNames = new[] { "session.capture_begin", "recognizer.prepared", "segment.cut", "recognize.start", "recognize.done", "raw.emit" };
        foreach (var expected in expectedNames)
            Assert.Contains(expected, names);
        var allowed = new HashSet<string> { "interval_s", "local", "ok", "again", "seq", "samples", "loop_delay_ms", "queued_ms", "fault", "rms_ppm", "peak_ppm", "silent", "continuous" };
        Assert.All(events.Where(e => expectedNames.Contains(e.Name)), // 静的な Sink には並行する他のテスト（子プロセスの記録など）の事象も入る
            e => Assert.All(e.Fields.Keys, k => Assert.Contains(k, allowed)));
        Assert.DoesNotContain(events, e => e.Name.Contains("文") || e.Fields.Keys.Any(k => k.Contains("文")));
    }
}
