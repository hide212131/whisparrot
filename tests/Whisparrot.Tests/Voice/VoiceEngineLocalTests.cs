using System.Text.Json.Nodes;
using Whisparrot.Core;
using Whisparrot.Core.Settings;

namespace Whisparrot.Tests.Voice;

/// <summary>
/// エンジンモードのローカル認識。偽のローカル認識器（<see cref="IWarmableRecognizer"/>）を <see cref="FixedRecognitionSource"/> 経由で渡し、
/// 区間ごとの認識・原文の順序・失敗の写像・認識子の準備と回収（終了経路ごと）を確かめる。実プロセスの子の挙動は <c>WhisperRecognizerTests</c> が見る。
/// </summary>
public sealed class VoiceEngineLocalTests
{
    private sealed class FakeLocal : IWarmableRecognizer
    {
        public string? NotReady { get; init; }
        public Exception? WarmError { get; init; }
        public Func<RecognitionRequest, CancellationToken, Task<RecognitionResult>>? Handler { get; init; }
        public int Warmed;
        public int Recognized;
        public int Disposed;

        public string? CheckReady() => NotReady;

        public Task WarmUpAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Warmed);
            return WarmError is null ? Task.CompletedTask : Task.FromException(WarmError);
        }

        public Task<RecognitionResult> RecognizeAsync(RecognitionRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Recognized);
            return Handler?.Invoke(request, ct) ?? Task.FromResult(new RecognitionResult($"文{(int)request.Pcm.Samples[0]}", "cpu"));
        }

        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    /// <summary>回収の呼び出しを数える。<see cref="Gate"/> を与えると、それが完了するまで回収は終わらない。</summary>
    private sealed class ReleaseProbe(Task? gate = null)
    {
        public int Calls;
        public Task Release()
        {
            Interlocked.Increment(ref Calls);
            return gate ?? Task.CompletedTask;
        }
    }

    private static StreamingLimits Fast() => new() { Tick = TimeSpan.FromMilliseconds(10) };

    private static EngineRig Rig(FakeLocal local, Func<string, CancellationToken, Task<PolishResult>>? polish = null, StreamingLimits? limits = null) =>
        new(polish: polish, limits: limits ?? Fast(), source: new FixedRecognitionSource(local));

    private static void AssertContract(VoiceTestHost h, string id) => Assert.Empty(VoiceContract.Violations(h.ForSession(id), id));

    private static string[] Types(VoiceTestHost h, string id) => h.ForSession(id).Select(e => (string)e["type"]!).ToArray();

    // ── 正常系・順序 ──

    [Fact]
    public async Task Local_recognition_yields_raw_segments_in_order_and_prepares_the_recognizer_once()
    {
        var local = new FakeLocal();
        var probe = new ReleaseProbe();
        await using var h = await VoiceTestHost.StartAsync(Rig(local), releaseRecognizer: probe.Release);
        var id = await h.BeginAsync();
        h.Rig.Segment(1);
        h.Rig.Segment(2);
        h.Rig.Segment(3, 1);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        var ev = h.ForSession(id);
        Assert.Equal(["文1", "文2", "文3"], ev.Where(e => (string)e["type"]! == "segment.raw").Select(e => (string)e["text"]!).ToArray());
        Assert.All(ev.Where(e => (string)e["type"]! == "segment.raw"), e => Assert.Equal("off", (string?)e["polish"]));
        Assert.Equal("completed", (string?)ev[^1]["status"]);
        Assert.Equal(3, (int?)ev[^1]["lastSeq"]);
        Assert.Equal(1, local.Warmed);    // セッション内で一度だけ準備し、区間ごとに再起動しない
        Assert.Equal(3, local.Recognized);
    }

    [Fact]
    public async Task Local_raw_is_sent_before_polish_starts_and_polish_may_finish_out_of_order()
    {
        var local = new FakeLocal();
        var polishStarted = new List<string>();
        var firstDone = new TaskCompletionSource();
        async Task<PolishResult> Polish(string raw, CancellationToken ct)
        {
            lock (polishStarted) polishStarted.Add(raw);
            if (raw == "文1") await firstDone.Task.WaitAsync(ct); // 区間 1 の整文を遅らせ、区間 2 が先に終わる
            return PolishResult.Success("整:" + raw);
        }
        await using var h = await VoiceTestHost.StartAsync(Rig(local, Polish));
        var id = await h.BeginAsync();
        h.Rig.Segment(1);
        h.Rig.Segment(2);
        await h.UntilAsync(e => e.Any(x => (string?)x["type"] == "segment.polished" && (int?)x["seq"] == 2), "polished 2 before polished 1");
        // 整文の開始は対応する原文を送った後（イベント列では原文 1 が整文 2 より前）。
        var types = h.ForSession(id).Select(e => $"{e["type"]}:{e["seq"]}").ToList();
        Assert.True(types.IndexOf("segment.raw:1") < types.IndexOf("segment.polished:2"));
        firstDone.SetResult();
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal("completed", (string?)h.ForSession(id)[^1]["status"]);
    }

    [Fact]
    public async Task Slow_local_recognition_does_not_reorder_or_skip_raw_segments()
    {
        // 区間 1 の認識が長引いても、区間 2 の原文は区間 1 の後（ローカルは同時 1 件なので追い越しも起きない）。
        var release1 = new TaskCompletionSource();
        var local = new FakeLocal
        {
            Handler = async (r, ct) =>
            {
                if ((int)r.Pcm.Samples[0] == 1) await release1.Task.WaitAsync(ct);
                return new RecognitionResult($"文{(int)r.Pcm.Samples[0]}", "cpu");
            },
        };
        await using var h = await VoiceTestHost.StartAsync(Rig(local));
        var id = await h.BeginAsync();
        h.Rig.Segment(1);
        h.Rig.Segment(2);
        await Task.Delay(200);
        Assert.DoesNotContain(h.ForSession(id), e => (string?)e["type"] == "segment.raw");
        release1.SetResult();
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal([1, 2], h.ForSession(id).Where(e => (string)e["type"]! == "segment.raw").Select(e => (int)e["seq"]!).ToArray());
    }

    // ── 失敗の写像 ──

    [Fact]
    public async Task Missing_model_fails_the_session_without_recording()
    {
        var local = new FakeLocal { NotReady = "モデルがありません" };
        var rig = Rig(local);
        await using var h = await VoiceTestHost.StartAsync(rig);
        var id = await h.BeginAsync();
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        var end = h.ForSession(id)[^1];
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("recognition_failed", (string?)end["code"]);
        Assert.Equal(0, rig.Recorder.StreamStarts);
        Assert.Equal(0, local.Warmed);
    }

    [Fact]
    public async Task Recognizer_that_cannot_start_ends_the_session_as_recognition_failed_and_releases_the_microphone()
    {
        var local = new FakeLocal { WarmError = new RecognitionException("認識子が起動できませんでした") };
        var probe = new ReleaseProbe();
        var rig = Rig(local);
        await using var h = await VoiceTestHost.StartAsync(rig, releaseRecognizer: probe.Release);
        var id = await h.BeginAsync();
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        Assert.Equal(["session.start", "session.end"], Types(h, id));
        var end = h.ForSession(id)[^1];
        Assert.Equal("failed", (string?)end["status"]);
        Assert.Equal("recognition_failed", (string?)end["code"]);
        Assert.Equal(0, (int?)end["lastSeq"]);
        await Wait.UntilAsync(() => rig.Recorder.CancelCount >= 1, "microphone released");
        await Wait.UntilAsync(() => probe.Calls >= 1, "recognizer released");
    }

    [Fact]
    public async Task A_failed_segment_is_reported_as_failed_and_the_session_still_completes()
    {
        var local = new FakeLocal
        {
            Handler = (r, _) => (int)r.Pcm.Samples[0] == 2
                ? Task.FromException<RecognitionResult>(new RecognitionException("認識に失敗しました"))
                : Task.FromResult(new RecognitionResult($"文{(int)r.Pcm.Samples[0]}", "cpu")),
        };
        await using var h = await VoiceTestHost.StartAsync(Rig(local));
        var id = await h.BeginAsync();
        h.Rig.Segment(1);
        h.Rig.Segment(2);
        h.Rig.Segment(3, 1);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        var raws = h.ForSession(id).Where(e => (string)e["type"]! == "segment.raw").ToArray();
        Assert.Equal(["ok", "failed", "ok"], raws.Select(e => (string)e["status"]!).ToArray());
        Assert.Equal("recognition_failed", (string?)raws[1]["code"]);
        Assert.Equal("completed", (string?)h.ForSession(id)[^1]["status"]);
    }

    [Fact]
    public async Task Local_backlog_follows_the_existing_overload_rule()
    {
        var hold = new TaskCompletionSource();
        var local = new FakeLocal { Handler = async (r, ct) => { await hold.Task.WaitAsync(ct); return new RecognitionResult("文", "cpu"); } };
        var limits = Fast() with { MaxBufferedSegments = 2 };
        await using var h = await VoiceTestHost.StartAsync(Rig(local, limits: limits));
        var id = await h.BeginAsync();
        for (var i = 1; i <= 4; i++) h.Rig.Segment(i);
        hold.SetResult();
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        AssertContract(h, id);
        var codes = h.ForSession(id).Where(e => (string)e["type"]! == "segment.raw" && (string)e["status"]! == "failed").Select(e => (string)e["code"]!).ToArray();
        Assert.NotEmpty(codes);
        Assert.All(codes, c => Assert.Equal("overloaded", c));
    }

    // ── 認識子の回収（終了経路ごと）──

    [Fact]
    public async Task Recognizer_is_released_after_a_completed_session_and_before_the_next_begin_proceeds()
    {
        var gate = new TaskCompletionSource();
        var probe = new ReleaseProbe(gate.Task);
        await using var h = await VoiceTestHost.StartAsync(Rig(new FakeLocal()), releaseRecognizer: probe.Release);
        var id = await h.BeginAsync();
        h.Rig.Segment(1, 1);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        await Wait.UntilAsync(() => probe.Calls == 1, "released after completed");

        // 回収が終わるまで、次のセッションは始まらない（回収中の子と新しい子が重ならない）。
        var id2 = await h.BeginAsync(waitFirstEvent: false);
        await Task.Delay(200);
        Assert.Empty(h.ForSession(id2));
        gate.SetResult();
        await h.UntilAsync(e => e.Any(x => (string?)x["sessionId"] == id2), "second session starts");
        await h.StopAsync(id2);
        await h.UntilEndAsync(id2);
        Assert.Equal(2, probe.Calls);
    }

    [Fact]
    public async Task Recognizer_is_released_after_a_cancelled_session()
    {
        var local = new FakeLocal { Handler = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; } };
        var probe = new ReleaseProbe();
        await using var h = await VoiceTestHost.StartAsync(Rig(local), releaseRecognizer: probe.Release);
        var id = await h.BeginAsync();
        h.Rig.Segment(1);
        await Wait.UntilAsync(() => local.Recognized == 1, "recognition in flight");
        await h.CancelAsync(id);
        await h.UntilEndAsync(id);
        Assert.Equal("cancelled", (string?)h.ForSession(id)[^1]["status"]);
        await Wait.UntilAsync(() => probe.Calls == 1, "released after cancel");
    }

    [Fact]
    public async Task Recognizer_is_released_after_a_failed_session()
    {
        var probe = new ReleaseProbe();
        await using var h = await VoiceTestHost.StartAsync(Rig(new FakeLocal()), releaseRecognizer: probe.Release);
        var id = await h.BeginAsync();
        h.Rig.Recorder.RaiseFailed(new RecorderError(RecorderErrorKind.Disconnected, "lost"));
        await h.UntilEndAsync(id);
        Assert.Equal("failed", (string?)h.ForSession(id)[^1]["status"]);
        await Wait.UntilAsync(() => probe.Calls == 1, "released after failure");
    }

    [Fact]
    public async Task Recognizer_is_released_when_the_connection_drops_mid_session()
    {
        var local = new FakeLocal { Handler = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; } };
        var probe = new ReleaseProbe();
        var rig = Rig(local);
        var h = await VoiceTestHost.StartAsync(rig, releaseRecognizer: probe.Release);
        try
        {
            await h.BeginAsync();
            h.Rig.Segment(1);
            await Wait.UntilAsync(() => local.Recognized == 1, "recognition in flight");
            h.Disconnect();
            Assert.Equal(0, await h.Engine!.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(probe.Calls >= 1); // 接続が終わる前に回収が済んでいる
            await Wait.UntilAsync(() => rig.Recorder.CancelCount >= 1, "microphone released");
        }
        finally { await h.DisposeAsync(); }
    }

    [Fact]
    public async Task A_throwing_release_does_not_break_the_engine()
    {
        await using var h = await VoiceTestHost.StartAsync(Rig(new FakeLocal()), releaseRecognizer: () => throw new InvalidOperationException("boom"));
        var id = await h.BeginAsync();
        h.Rig.Segment(1, 1);
        await h.StopAsync(id);
        await h.UntilEndAsync(id);
        var id2 = await h.BeginAsync();
        h.Rig.Segment(2, 1);
        await h.StopAsync(id2);
        await h.UntilEndAsync(id2);
        Assert.Equal("completed", (string?)h.ForSession(id2)[^1]["status"]);
    }
}
