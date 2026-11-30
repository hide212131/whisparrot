using Whisper.net;

namespace Whisparrot.Infrastructure.Recognition;

/// <summary>1 回の認識の結果。<paramref name="Timings"/> はミリ秒の内訳（音声・本文は含まない）。</summary>
internal sealed record SegmentRun(string Text, TimeSpan StateInit, TimeSpan PreEncode, TimeSpan Full, int DecodeSteps = 0, bool RandomSamplingPossible = false);

/// <summary>ネイティブ推論状態を持つ認識器の最小面。本物は <see cref="WhisperSegmentProcessor"/>、テストは偽物に差し替えて状態の作成・解放の回数を数える。</summary>
internal interface ISegmentProcessor : IDisposable
{
    /// <summary>推論状態を作る。作れなければ例外。作成時間を返す。</summary>
    TimeSpan InitState();

    /// <summary>推論状態を解放して作り直す（初回相当）。作り直せなければ例外で、状態は持たない。</summary>
    TimeSpan ResetState();

    Task<SegmentRun> RunAsync(float[] samples);
}

/// <summary>状態を復元できず、この子を再利用できない。親は子を回収して作り直す。</summary>
internal sealed class SegmentFatalException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// エンジンのローカル区間認識（子側）。Processor とネイティブ推論状態をセッション内で保持し、区間ごとの作り直しをしない。
/// 区間間の独立（設計 3）: whisper.cpp が要求境界で自ら初期化するもの（結果・デコーダー 1 以降の seed・KV・no_context のプロンプト履歴・言語指定時の言語 ID）は
/// そのまま使い、初期化されない decoder 0 の乱数だけを扱う。乱数を消費し得る要求（温度フォールバックで t&gt;0 のサンプリングをした要求。
/// 固定版 Whisper.net が、同じ窓の中でデコードが再開されたことで観測する）と、デコードを観測できなかった要求の後は、
/// 次の要求の前に状態を作り直す（native 側に seed の API がないため）。
/// 復元できないエラーでは状態を再利用しない（<see cref="SegmentFatalException"/>）。
/// </summary>
internal sealed class SegmentEngine(ISegmentProcessor processor) : IDisposable
{
    /// <summary>これより短い音声は whisper.cpp がデコードせずに返す（0.1 秒）。</summary>
    private const int MinDecodableSamples = 1600;

    private bool _needsReset;
    private bool _broken;
    private TimeSpan _lastSettle;

    public int StateInits { get; private set; }
    public int StateResets { get; private set; }
    public bool ResetPending => _needsReset;

    /// <summary>推論状態を作る（Ready を返す前に呼ぶ）。失敗は例外で、Ready を返さない。</summary>
    public TimeSpan Prepare()
    {
        var t = processor.InitState();
        StateInits++;
        return t;
    }

    public async Task<SegmentRun> RecognizeAsync(float[] samples)
    {
        if (_broken) throw new SegmentFatalException("推論状態を復元できません");
        if (_needsReset) await ResetAsync("before").ConfigureAwait(false); // 直前の掃除が済んでいなければここで済ませる
        try
        {
            var run = await processor.RunAsync(samples).ConfigureAwait(false);
            // 温度フォールバックの発生、またはデコードを観測できなかったときは安全側（作り直す）。
            if (run.RandomSamplingPossible || (samples.Length >= MinDecodableSamples && run.DecodeSteps == 0)) _needsReset = true;
            return run;
        }
        catch (SegmentFatalException)
        {
            _broken = true;
            throw;
        }
        catch (Exception ex)
        {
            // ネイティブのエラー: 状態が壊れているかもしれない。作り直せれば次の要求を受け、作り直せなければ復元不能。
            _needsReset = true;
            try { await ResetAsync("after-error").ConfigureAwait(false); }
            catch (Exception reset)
            {
                _broken = true;
                throw new SegmentFatalException("推論状態を復元できません", reset);
            }
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    /// <summary>応答を送った後の空き時間に、必要なら状態を作り直す。失敗したら以後の要求は復元不能。</summary>
    public async Task SettleAsync()
    {
        if (!_needsReset || _broken) return;
        try { await ResetAsync("settle").ConfigureAwait(false); }
        catch { _broken = true; }
    }

    /// <summary>直近の掃除（状態の作り直し）の所要時間。次の応答の内訳に載せる。</summary>
    public TimeSpan TakeLastSettle()
    {
        var t = _lastSettle;
        _lastSettle = TimeSpan.Zero;
        return t;
    }

    private Task ResetAsync(string _)
    {
        _lastSettle = processor.ResetState();
        StateResets++;
        _needsReset = false;
        return Task.CompletedTask;
    }

    public void Dispose() => processor.Dispose();
}

/// <summary>
/// 固定版 Whisper.net（<c>third_party/Whisper.net</c>）の opt-in 変更を使う本物の認識器。
/// 言語・スレッド数・<c>no_context=true</c> を Processor の構築時に固定し、推論状態を Processor に所有させる。
/// </summary>
internal sealed class WhisperSegmentProcessor : ISegmentProcessor
{
    private readonly WhisperProcessor _processor;

    public WhisperSegmentProcessor(WhisperFactory factory, string language, int threads, int audioContext = 0)
    {
        var builder = factory.CreateBuilder()
            .WithLanguage(language)
            .WithThreads(threads)
            .WithNoContext()
            .WithReusableState();
        if (audioContext is > 0 and < SegmentAudioContext.ModelMax) builder.WithAudioContextSize(audioContext); // 短区間だけ。エンコーダーの入力を実長に合わせる（上限は既定と同じ）
        _processor = builder.Build();
    }

    public TimeSpan InitState() => _processor.InitializeState();

    public TimeSpan ResetState() => _processor.ResetState();

    public async Task<SegmentRun> RunAsync(float[] samples)
    {
        var text = new System.Text.StringBuilder();
        await foreach (var seg in _processor.ProcessAsync(samples)) text.Append(seg.Text);
        var t = _processor.LastTimings;
        return new SegmentRun(text.ToString().Trim(), t.StateInit, t.PreEncode, t.Full, t.DecodeSteps, t.RandomSamplingPossible);
    }

    public void Dispose() => _processor.Dispose();
}
