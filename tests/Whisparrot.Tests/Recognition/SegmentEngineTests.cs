using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Tests.Recognition;

/// <summary>
/// 区間専用の子の中核（<see cref="SegmentEngine"/>）。推論状態の作成・解放の回数を数え、「状態はセッション内で一度、要求ごとの作り直しがない」ことと、
/// 要求境界での初回相当への戻し（乱数を消費し得る要求の後だけ作り直す）・復元不能エラーの扱いを、偽の認識器で確かめる。
/// 実モデルでの A → B → A の同値は <see cref="RealModelReuseTests"/>。
/// </summary>
public sealed class SegmentEngineTests
{
    private sealed class FakeProcessor : ISegmentProcessor
    {
        public int Inits;
        public int Resets;
        public int Runs;
        public int Disposed;
        public Func<int, float[], SegmentRun>? OnRun { get; init; }
        public Exception? InitError { get; init; }
        public Func<int, Exception?>? ResetError { get; init; }

        public TimeSpan InitState()
        {
            if (InitError is not null) throw InitError;
            Inits++;
            return TimeSpan.FromMilliseconds(15);
        }

        public TimeSpan ResetState()
        {
            Resets++;
            if (ResetError?.Invoke(Resets) is { } ex) throw ex;
            return TimeSpan.FromMilliseconds(15);
        }

        public Task<SegmentRun> RunAsync(float[] samples)
        {
            Runs++;
            try { return Task.FromResult(OnRun?.Invoke(Runs, samples) ?? Normal(samples)); }
            catch (Exception ex) { return Task.FromException<SegmentRun>(ex); }
        }

        public void Dispose() => Disposed++;
    }

    private static SegmentRun Normal(float[] samples) =>
        new($"文{(int)samples[0]}", TimeSpan.Zero, TimeSpan.FromMilliseconds(3), TimeSpan.FromMilliseconds(400), DecodeSteps: 60);

    private static float[] Pcm(float v, int n = 16000) { var a = new float[n]; Array.Fill(a, v); return a; }

    [Fact]
    public async Task State_is_created_once_and_never_created_or_freed_per_request()
    {
        var p = new FakeProcessor();
        using var e = new SegmentEngine(p);
        e.Prepare();
        foreach (var v in new[] { 1f, 2f, 1f, 3f, 1f }) // A → B → A …
        {
            Assert.Equal($"文{(int)v}", (await e.RecognizeAsync(Pcm(v))).Text);
            await e.SettleAsync();
        }
        Assert.Equal(1, p.Inits);   // 初回のみ
        Assert.Equal(0, p.Resets);  // 要求ごとの state init/free が消えた
        Assert.Equal(5, p.Runs);
        Assert.Equal((1, 0), (e.StateInits, e.StateResets));
    }

    [Fact]
    public async Task A_temperature_fallback_request_is_followed_by_exactly_one_state_reset_before_the_next_request()
    {
        var p = new FakeProcessor { OnRun = (n, s) => n == 2 ? Normal(s) with { RandomSamplingPossible = true, DecodeSteps = 900 } : Normal(s) };
        using var e = new SegmentEngine(p);
        e.Prepare();
        await e.RecognizeAsync(Pcm(1));
        await e.SettleAsync();
        Assert.Equal(0, p.Resets);
        await e.RecognizeAsync(Pcm(2)); // 乱数を消費し得る要求
        Assert.True(e.ResetPending);
        await e.SettleAsync();          // 応答の後の空き時間に作り直す
        Assert.Equal(1, p.Resets);
        await e.RecognizeAsync(Pcm(1));
        await e.SettleAsync();
        Assert.Equal(1, p.Resets);      // 以後は再利用
        Assert.Equal(1, p.Inits);
    }

    [Fact]
    public async Task A_reset_that_was_not_settled_yet_is_done_before_the_next_request()
    {
        var p = new FakeProcessor { OnRun = (n, s) => n == 1 ? Normal(s) with { RandomSamplingPossible = true } : Normal(s) };
        using var e = new SegmentEngine(p);
        e.Prepare();
        await e.RecognizeAsync(Pcm(1));
        await e.RecognizeAsync(Pcm(2)); // Settle を挟まずに次の要求が来ても、先に作り直す
        Assert.Equal(1, p.Resets);
        Assert.Equal(TimeSpan.FromMilliseconds(15), e.TakeLastSettle());
        Assert.Equal(TimeSpan.Zero, e.TakeLastSettle());
    }

    [Fact]
    public async Task A_request_whose_decoding_could_not_be_observed_resets_on_the_safe_side_but_a_too_short_one_does_not()
    {
        var p = new FakeProcessor { OnRun = (_, s) => Normal(s) with { DecodeSteps = 0 } };
        using var e = new SegmentEngine(p);
        e.Prepare();
        await e.RecognizeAsync(Pcm(1, 800)); // 0.05 秒: whisper.cpp はデコードしない
        Assert.False(e.ResetPending);
        await e.RecognizeAsync(Pcm(1));      // 1 秒でデコードを観測できなかった
        Assert.True(e.ResetPending);
        await e.SettleAsync();
        Assert.Equal(1, p.Resets);
    }

    [Fact]
    public async Task A_native_error_is_recoverable_when_the_state_can_be_recreated()
    {
        var p = new FakeProcessor { OnRun = (n, s) => n == 1 ? throw new InvalidOperationException("native error -6") : Normal(s) };
        using var e = new SegmentEngine(p);
        e.Prepare();
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.RecognizeAsync(Pcm(1)));
        Assert.Equal(1, p.Resets);            // 壊れた状態は再利用しない
        Assert.Equal("文2", (await e.RecognizeAsync(Pcm(2))).Text); // 子は次の要求を受ける
    }

    [Fact]
    public async Task A_native_error_with_a_failed_reset_is_fatal_and_every_later_request_is_fatal()
    {
        var p = new FakeProcessor { OnRun = (_, _) => throw new InvalidOperationException("native error"), ResetError = _ => new InvalidOperationException("no memory") };
        using var e = new SegmentEngine(p);
        e.Prepare();
        await Assert.ThrowsAsync<SegmentFatalException>(() => e.RecognizeAsync(Pcm(1)));
        await Assert.ThrowsAsync<SegmentFatalException>(() => e.RecognizeAsync(Pcm(1)));
        Assert.Equal(1, p.Runs); // 壊れた状態では実行しない
    }

    [Fact]
    public async Task A_failed_settle_makes_the_next_request_fatal()
    {
        var p = new FakeProcessor { OnRun = (_, s) => Normal(s) with { RandomSamplingPossible = true }, ResetError = _ => new InvalidOperationException("reset failed") };
        using var e = new SegmentEngine(p);
        e.Prepare();
        await e.RecognizeAsync(Pcm(1));
        await e.SettleAsync();
        await Assert.ThrowsAsync<SegmentFatalException>(() => e.RecognizeAsync(Pcm(2)));
    }

    [Fact]
    public void A_state_that_cannot_be_initialized_fails_preparation()
    {
        var p = new FakeProcessor { InitError = new InvalidOperationException("whisper_init_state failed") };
        using var e = new SegmentEngine(p);
        Assert.Throws<InvalidOperationException>(() => e.Prepare()); // 呼び出し側（子）は Ready を返さない
        Assert.Equal(0, e.StateInits);
    }

    [Fact]
    public void Disposing_the_engine_releases_the_processor_once()
    {
        var p = new FakeProcessor();
        var e = new SegmentEngine(p);
        e.Prepare();
        e.Dispose();
        Assert.Equal(1, p.Disposed);
    }
}
