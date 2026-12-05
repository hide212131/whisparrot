using System.Threading.Channels;
using Whisparrot.Core;
using Whisparrot.Core.Settings;
using Whisparrot.Infrastructure.Network;
using Whisparrot.Infrastructure.Recognition;
using Whisparrot.Infrastructure.Settings;

namespace Whisparrot.Tests;

/// <summary>Nemotron フェーズ 2: 単体モードの連続認識（確定 → 区間、準備中の有界バッファ、遅れの上限、フォールバック）。</summary>
public sealed class ContinuousRecognitionTests : IDisposable
{
    private sealed class FakeSession : IContinuousSession
    {
        private readonly Channel<ContinuousEvent> _events = Channel.CreateUnbounded<ContinuousEvent>();
        private long _sent;
        public ChannelReader<ContinuousEvent> Events => _events.Reader;
        public long Sent => Interlocked.Read(ref _sent);
        public TaskCompletionSource? Gate { get; set; }
        public bool Finished { get; private set; }
        public bool Aborted { get; private set; }

        public async Task SendAsync(long startSample, ReadOnlyMemory<float> pcm, CancellationToken ct)
        {
            if (Gate is { } g) await g.Task.WaitAsync(ct);
            if (startSample != Sent) throw new InvalidOperationException("not contiguous");
            Interlocked.Add(ref _sent, pcm.Length);
        }

        public void Emit(ContinuousEvent e) => _events.Writer.TryWrite(e);

        public Task FinishAsync(TimeSpan timeout, CancellationToken ct)
        {
            Finished = true;
            _events.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public Task AbortAsync(TimeSpan grace) { Aborted = true; _events.Writer.TryComplete(); return Task.CompletedTask; }
    }

    private sealed class FakeContinuous : IContinuousRecognizer
    {
        public readonly FakeSession Session = new();
        public readonly TaskCompletionSource Ready = new();
        public ContinuousStatus Status { get; set; } = new(ContinuousState.Ready);
        public Task EnsureReadyAsync(CancellationToken ct) => Status.State == ContinuousState.Ready ? Task.CompletedTask : Ready.Task.WaitAsync(ct);
        public Task<IContinuousSession> BeginAsync(long forceEndpointMs, CancellationToken ct) => Task.FromResult<IContinuousSession>(Session);
    }

    private sealed class Source(FakeContinuous c) : IRecognitionSource
    {
        public RecognitionSetup Prepare() => new RecognitionSetup.Ready(RecognitionEngine.Local, (_, _) => throw new InvalidOperationException(), null, null, c);
    }

    private readonly FakeStreamingRecorder _rec = new();
    private readonly FakeInjector _inj = new() { NextTarget = new FakeTarget("t") };
    private readonly FakeContinuous _cont = new();
    private readonly SessionCoordinator _c;
    private readonly List<SessionNotice> _notices = [];

    public ContinuousRecognitionTests()
    {
        _c = new SessionCoordinator(_rec, new Source(_cont), _inj, null, null, () => new StreamingSettings(false, 4))
        {
            StreamingLimits = new StreamingLimits { Tick = TimeSpan.FromMilliseconds(10), ContinuousBuffer = TimeSpan.FromSeconds(2) },
        };
        _c.Noticed += n => { lock (_notices) _notices.Add(n); };
    }

    public void Dispose() => _c.Dispose();

    private string[] Messages { get { lock (_notices) return _notices.Select(n => n.Message).ToArray(); } }
    private Task InState(SessionState s) => Wait.UntilAsync(() => _c.Snapshot.State == s, $"state {s} (now {_c.Snapshot.State})");

    [Fact]
    public async Task A_final_becomes_one_segment_and_a_partial_is_pill_only()
    {
        _c.Toggle();
        await InState(SessionState.Recording);
        _rec.Push(0.1f, 15360); // 320 ms × 3
        await Wait.UntilAsync(() => _cont.Session.Sent >= 15360, "sent");
        _cont.Session.Emit(new ContinuousPartial("こんに"));
        await Wait.UntilAsync(() => _c.Live.Partial == "こんに", "partial");
        Assert.Empty(_inj.Segments); // 暫定は投入しない
        _cont.Session.Emit(new ContinuousFinal("こんにちは", 15360, false));
        await Wait.UntilAsync(() => _inj.Segments.Count == 1, "inject");
        Assert.Equal("こんにちは", _inj.Segments[0]);
        _c.Toggle();
        await InState(SessionState.Idle);
        Assert.True(_cont.Session.Finished);
        Assert.Equal(15360, _cont.Session.Sent);
        Assert.Single(_inj.Segments);
    }

    [Fact]
    public async Task While_preparing_audio_is_buffered_and_sent_in_order_after_ready()
    {
        _cont.Status = new(ContinuousState.Preparing);
        _c.Toggle();
        await InState(SessionState.Recording);
        Assert.Equal(RecognitionNote.Preparing, _c.Live.Note);
        _rec.Push(0.1f, 15360);
        await Task.Delay(50);
        Assert.Equal(0, _cont.Session.Sent);
        _cont.Status = new(ContinuousState.Ready);
        _cont.Ready.SetResult();
        await Wait.UntilAsync(() => _cont.Session.Sent == 15360, "catch up");
        await Wait.UntilAsync(() => _c.Live.Note == RecognitionNote.None, "note cleared");
        _c.Toggle();
        await InState(SessionState.Idle);
    }

    [Fact]
    public async Task Lag_beyond_the_buffer_limit_stops_recording_and_keeps_confirmed_text()
    {
        _cont.Status = new(ContinuousState.Preparing);
        _c.Toggle();
        await InState(SessionState.Recording);
        _rec.PushSeconds(0.1f, 1);
        _rec.PushSeconds(0.1f, 1.5); // 上限 2 秒を超える
        await Wait.UntilAsync(() => _c.Snapshot.State != SessionState.Recording, "stopped");
        await Wait.UntilAsync(() => Messages.Any(m => m.Contains("録音を止めました")), "notice");
        _cont.Session.Emit(new ContinuousFinal("確定", 16000, false)); // 準備が済んだ後にまとめて読まれる
        _cont.Status = new(ContinuousState.Ready);
        _cont.Ready.SetResult();
        await InState(SessionState.Idle);
        Assert.Equal(["確定"], _inj.Segments.ToArray());
    }

    [Fact]
    public async Task A_worker_failure_ends_the_session_but_keeps_what_was_confirmed()
    {
        _c.Toggle();
        await InState(SessionState.Recording);
        _rec.Push(0.1f, 15360); // 320 ms × 3
        await Wait.UntilAsync(() => _cont.Session.Sent >= 15360, "sent");
        _cont.Session.Emit(new ContinuousFinal("先の文", 16000, false));
        await Wait.UntilAsync(() => _inj.Segments.Count == 1, "inject");
        _cont.Session.Gate = new TaskCompletionSource(); // 次の送信を止める
        _rec.PushSeconds(0.1f, 1);
        _cont.Session.Gate.SetException(new InvalidOperationException("boom"));
        await InState(SessionState.Idle);
        Assert.Equal(["先の文"], _inj.Segments.ToArray());
        Assert.Contains(Messages, m => m.Contains("認識を続けられなかった"));
    }

    [Fact]
    public async Task A_confirmed_text_whose_injection_fails_stays_recoverable()
    {
        _inj.SegmentHandler = (_, _) => Task.FromResult(new InjectResult(InjectOutcome.Failed, "x", Reason: RecoveryCodes.TargetMissing));
        _c.Toggle();
        await InState(SessionState.Recording);
        _rec.Push(0.1f, 15360);
        await Wait.UntilAsync(() => _cont.Session.Sent >= 15360, "sent");
        _cont.Session.Emit(new ContinuousFinal("回収される本文", 15360, false));
        await Wait.UntilAsync(() => _c.Recovery is not null, "recovery");
        _c.Toggle();
        await Wait.UntilAsync(() => _c.Snapshot.State is SessionState.Idle or SessionState.Failed, "end");
        Assert.Contains(_c.Recovery!.Segments, g => g.Text == "回収される本文");
    }

    private static SettingsRecognizer Recognizer(LocalEngine engine, FakeContinuous c, FakeRecognizer whisper)
    {
        var s = AppSettings.Default with { Recognition = AppSettings.Default.Recognition with { LocalEngine = engine } };
        var net = new NetworkContext(() => ProxyConfig.Environment, ProxyEnvironment.Empty);
        return new SettingsRecognizer(() => s, new DpapiSecretProtector(), net, whisper, null, c);
    }

    [Fact]
    public void Nemotron_ready_or_preparing_is_used_and_whisper_is_not_checked()
    {
        var whisper = new FakeRecognizer { NotReady = "なし" };
        var c = new FakeContinuous { Status = new(ContinuousState.Preparing) };
        var ready = Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Nemotron, c, whisper).Prepare());
        Assert.Same(c, ready.Continuous);
        Assert.Null(ready.Fallback);
    }

    [Fact]
    public void Unusable_nemotron_falls_back_for_this_run_only_and_never_to_cloud()
    {
        var whisper = new FakeRecognizer();
        var c = new FakeContinuous { Status = new(ContinuousState.Unusable, "モデルが未取得です", RecoveryCodes.NemotronModelMissing) };
        var ready = Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Nemotron, c, whisper).Prepare());
        Assert.Null(ready.Continuous);
        Assert.Equal(RecognitionEngine.Local, ready.Engine);
        Assert.Equal(RecoveryCodes.NemotronModelMissing, ready.Fallback!.Code);
        whisper.NotReady = "Whisper なし";
        Assert.IsType<RecognitionSetup.Unconfigured>(Recognizer(LocalEngine.Nemotron, c, whisper).Prepare());
    }

    [Fact]
    public void Whisper_default_and_batch_paths_never_use_nemotron()
    {
        var whisper = new FakeRecognizer();
        var c = new FakeContinuous();
        Assert.Null(Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Whisper, c, whisper).Prepare()).Continuous);
        Assert.Null(Assert.IsType<RecognitionSetup.Ready>(Recognizer(LocalEngine.Nemotron, c, whisper).PrepareBatch()).Continuous);
    }

    [Fact]
    public void Local_engine_round_trips_in_config_json_and_is_omitted_by_default()
    {
        var s = AppSettings.Default with { Recognition = AppSettings.Default.Recognition with { LocalEngine = LocalEngine.Nemotron } };
        var json = System.Text.Encoding.UTF8.GetString(SettingsJson.Serialize(s));
        Assert.Contains("\"local_engine\": \"nemotron\"", json.Replace("\":\"", "\": \""));
        Assert.DoesNotContain("local_engine", System.Text.Encoding.UTF8.GetString(SettingsJson.Serialize(AppSettings.Default)));
    }
}
