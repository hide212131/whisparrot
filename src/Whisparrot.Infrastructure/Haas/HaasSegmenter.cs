namespace Whisparrot.Infrastructure.Haas;

/// <summary>音声区間。<see cref="StartSample"/> は録音先頭からの絶対位置。<see cref="Forced"/> は連続 30 秒の上限で切った区間。</summary>
public sealed record HaasSegment(long StartSample, float[] Samples, bool Forced)
{
    public long EndSample => StartSample + Samples.Length;
}

/// <summary>
/// 親側の区間分割（設計 §4）。16 kHz mono float PCM を連続して受け、30 ms フレームの標準偏差が <see cref="Threshold"/>（0.012、約 −38 dBFS）以上のフレームを音声とする。
/// 音声フレームを累計 120 ms 検出した区間を採用し、先頭の音声フレームの前に最大 210 ms を付ける。採用後に閾値未満が 600 ms 続いたら閉じる
/// （その 600 ms を含む）。無音から始まって 120 ms に満たない音は区間にしない。冒頭・区間間の無音は保持せず、全体が無音なら区間 0 件。
/// 連続発話が 30 秒に達したら、上流 <c>segments()</c> の考え方で、区間先頭から 22〜29 秒の 40 ms 窓のうち平均二乗エネルギーが最小の窓の中心で切る
/// （切断以降の PCM は次の区間へ繰り越し、同じサンプルを二重に出さない）。<see cref="Finish"/> は残った有効な区間を一度だけ閉じる。
/// 暫定文は出さない。スレッドセーフではない（単一の送り手が使う）。
/// </summary>
public sealed class HaasSegmenter
{
    public const int SampleRate = 16_000;
    public const int FrameSamples = 480;                    // 30 ms
    public const double Threshold = 0.012;
    public const int MinVoicedFrames = 4;                   // 累計 120 ms
    public const int PreRollSamples = 210 * SampleRate / 1000; // 3,360
    public const int CloseSilenceFrames = 20;               // 600 ms
    public const int MaxSegmentSamples = 30 * SampleRate;   // 480,000
    public const int SplitMinSamples = 22 * SampleRate;
    public const int SplitWindowSamples = 640;              // 40 ms

    private enum Phase { Idle, Candidate, Open }

    private float[] _buf = new float[SampleRate * 4];
    private int _len;
    private long _bufStart;       // _buf[0] の絶対位置
    private long _procEnd;        // フレーム判定を済ませた位置（480 の倍数）
    private Phase _phase;
    private long _candStart;
    private int _voiced;
    private int _silence;
    private long _segStart;
    private long _lastEnd;        // 直前に出した区間の終端（次の区間の先頭の下限）
    private bool _finished;

    /// <summary>これまでに受け取ったサンプル数（録音先頭からの絶対位置）。</summary>
    public long Position => _bufStart + _len;

    /// <summary>保持している PCM（採用待ちの先頭余白・候補・開いた区間）のサンプル数。親側の保持上限の計算に使う。</summary>
    public int RetainedSamples => _len;

    /// <summary>区間が開いている（発話中、または採用後の無音待ち）。</summary>
    public bool InSegment => _phase == Phase.Open;

    /// <summary>PCM を足し、閉じた区間を返す（録音順）。</summary>
    public IReadOnlyList<HaasSegment> Push(ReadOnlySpan<float> pcm)
    {
        if (_finished) throw new InvalidOperationException("Finish 済みです");
        var output = new List<HaasSegment>();
        Append(pcm);
        while (Position - _procEnd >= FrameSamples)
        {
            var frameStart = _procEnd;
            var voiced = IsVoiced(frameStart);
            _procEnd += FrameSamples;
            Step(voiced, frameStart, output);
        }
        Trim();
        return output;
    }

    /// <summary>録音の末尾。開いている区間があれば（端数のサンプルを含めて）一度だけ閉じる。</summary>
    public IReadOnlyList<HaasSegment> Finish()
    {
        var output = new List<HaasSegment>();
        if (_finished) return output;
        _finished = true;
        if (_phase == Phase.Open && Position > _segStart) Emit(_segStart, Position, forced: false, output);
        _phase = Phase.Idle;
        _len = 0;
        _bufStart = Position;
        return output;
    }

    private void Step(bool voiced, long frameStart, List<HaasSegment> output)
    {
        var frameEnd = frameStart + FrameSamples;
        switch (_phase)
        {
            case Phase.Idle:
                if (voiced) { _phase = Phase.Candidate; _candStart = frameStart; _voiced = 1; _silence = 0; }
                break;
            case Phase.Candidate:
                if (voiced)
                {
                    _voiced++;
                    _silence = 0;
                    if (_voiced >= MinVoicedFrames)
                    {
                        _phase = Phase.Open;
                        _segStart = Math.Max(Math.Max(_candStart - PreRollSamples, _lastEnd), _bufStart);
                    }
                }
                else if (++_silence >= CloseSilenceFrames) _phase = Phase.Idle; // 120 ms に満たないまま 600 ms 無音: 雑音として捨てる
                break;
            case Phase.Open:
                if (voiced) _silence = 0;
                else if (++_silence >= CloseSilenceFrames)
                {
                    Emit(_segStart, frameEnd, forced: false, output);
                    _phase = Phase.Idle;
                    return;
                }
                break;
        }
        if (_phase == Phase.Open && frameEnd - _segStart >= MaxSegmentSamples) CutLong(frameEnd, output);
    }

    /// <summary>30 秒に達した連続発話を、22〜29 秒の最小エネルギー窓の中心で切る。</summary>
    private void CutLong(long frameEnd, List<HaasSegment> output)
    {
        var length = (int)(frameEnd - _segStart);
        var stop = Math.Min(MaxSegmentSamples, length - SampleRate);
        var end = stop - stop % SplitWindowSamples;
        var best = double.MaxValue;
        var bestIndex = 0;
        var offset = (int)(_segStart - _bufStart);
        for (int i = 0, s = SplitMinSamples; s < end; i++, s += SplitWindowSamples)
        {
            if (s + SplitWindowSamples > length) break;
            double e = 0;
            for (var k = 0; k < SplitWindowSamples; k++) { double v = _buf[offset + s + k]; e += v * v; }
            e /= SplitWindowSamples;
            if (e < best) { best = e; bestIndex = i; }
        }
        var cut = SplitMinSamples + bestIndex * SplitWindowSamples + SplitWindowSamples / 2;
        Emit(_segStart, _segStart + cut, forced: true, output);
        _segStart += cut; // 以降は次の区間へ繰り越す（開いたまま）
    }

    private void Emit(long start, long end, bool forced, List<HaasSegment> output)
    {
        var samples = new float[end - start];
        Array.Copy(_buf, (int)(start - _bufStart), samples, 0, samples.Length);
        output.Add(new HaasSegment(start, samples, forced));
        _lastEnd = end;
    }

    private bool IsVoiced(long frameStart)
    {
        var o = (int)(frameStart - _bufStart);
        double sum = 0;
        for (var i = 0; i < FrameSamples; i++) sum += _buf[o + i];
        var mean = sum / FrameSamples;
        double acc = 0;
        for (var i = 0; i < FrameSamples; i++) { var d = _buf[o + i] - mean; acc += d * d; }
        return Math.Sqrt(acc / FrameSamples) >= Threshold;
    }

    private void Append(ReadOnlySpan<float> pcm)
    {
        if (_len + pcm.Length > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _len + pcm.Length));
        for (var i = 0; i < pcm.Length; i++)
        {
            var v = pcm[i];
            _buf[_len + i] = float.IsFinite(v) ? v : 0f; // ワーカーは非有限値を拒否する。録音側は出さないが防御する
        }
        _len += pcm.Length;
    }

    /// <summary>これ以降に使わない先頭を捨てる（アイドル中は 210 ms の余白だけ、候補は先頭の余白から、開いた区間は区間先頭から）。</summary>
    private void Trim()
    {
        var keepFrom = _phase switch
        {
            Phase.Open => _segStart,
            Phase.Candidate => Math.Max(_candStart - PreRollSamples, _lastEnd),
            _ => _procEnd - PreRollSamples,
        };
        keepFrom = Math.Max(keepFrom, _bufStart);
        var drop = (int)(keepFrom - _bufStart);
        if (drop < SampleRate) return; // まとめて捨てる（コピーの頻度を抑える）
        Array.Copy(_buf, drop, _buf, 0, _len - drop);
        _len -= drop;
        _bufStart += drop;
    }
}
