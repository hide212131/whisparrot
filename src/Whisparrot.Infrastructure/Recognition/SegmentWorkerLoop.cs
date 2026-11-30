using System.Diagnostics;

namespace Whisparrot.Infrastructure.Recognition;

/// <summary>
/// エンジンのローカル区間認識の子の本体（パイプ上のプロトコル）。推論状態を初期化できてから Ready を返し（失敗したら Ready を返さず Fatal の Error で終わる）、
/// 以後は一要求一応答で処理する。準備済みの言語・スレッド数と違う要求は通さない。復元できないエラーは Fatal で返して終了する。
/// ネイティブに依存しないので、偽の認識器でテストできる。
/// </summary>
internal static class SegmentWorkerLoop
{
    /// <param name="buildReady">状態初期化の所要時間を受けて、Ready の内容（実効バックエンド・準備の内訳）を作る。</param>
    public static async Task<int> RunAsync(Stream pipe, SegmentEngine engine, SegmentWorkerConfig config, Func<TimeSpan, ReadyInfo> buildReady)
    {
        TimeSpan stateInit;
        try
        {
            stateInit = engine.Prepare();
        }
        catch (Exception ex)
        {
            await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Error, new ErrorInfo($"推論状態を初期化できません: {ex.Message}", Fatal: true), CancellationToken.None).ConfigureAwait(false);
            return 3;
        }

        var ready = buildReady(stateInit);
        await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Ready, ready, CancellationToken.None).ConfigureAwait(false);

        while (true)
        {
            (FrameType Type, byte[] Payload) frame;
            try
            {
                frame = await WorkerProtocol.ReadAsync(pipe, CancellationToken.None).ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                return 0; // 親が閉じた
            }
            if (frame.Type == FrameType.Shutdown) return 0;
            if (frame.Type != FrameType.Request) throw new InvalidDataException($"想定外のフレーム: {frame.Type}");

            var requestId = 0;
            try
            {
                var parse = Stopwatch.StartNew();
                var (header, samples) = WorkerProtocol.ParseRequest(frame.Payload);
                requestId = header.RequestId;
                var parseMs = parse.ElapsedMilliseconds;
                if (header.Language != config.Language || header.Threads != config.Threads)
                {
                    // 準備済み構成に一致しない要求は通さない（状態は壊れていないので子は続ける）。
                    await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Error, new ErrorInfo("準備済みの構成と一致しない要求です", RequestId: requestId), CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
                if (!SegmentAudioContext.Covers(config.AudioContext, samples.Length))
                {
                    // 短縮したコンテキストを超える音声は末尾が黙って切り捨てられるので、通さない（状態は壊れていないので子は続ける）。
                    await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Error, new ErrorInfo("音声が準備済みの音声コンテキストを超えています", RequestId: requestId), CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
                var run = await engine.RecognizeAsync(samples).ConfigureAwait(false);
                var t = new Dictionary<string, long>
                {
                    ["parse_copy_ms"] = parseMs,
                    ["state_init_ms"] = (long)run.StateInit.TotalMilliseconds,
                    ["pre_encode_ms"] = (long)run.PreEncode.TotalMilliseconds,
                    ["full_ms"] = (long)run.Full.TotalMilliseconds,
                    ["prev_settle_ms"] = (long)engine.TakeLastSettle().TotalMilliseconds,
                    ["state_inits"] = engine.StateInits,
                    ["state_resets"] = engine.StateResets,
                    ["samples"] = samples.Length,
                    ["audio_ctx"] = config.AudioContext,
                    ["decode_steps"] = run.DecodeSteps,
                    ["random_sampling_possible"] = run.RandomSamplingPossible ? 1 : 0,
                };
                await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Result, new ResultInfo(run.Text, ready.Backend, requestId, t), CancellationToken.None).ConfigureAwait(false);
                await engine.SettleAsync().ConfigureAwait(false); // 応答の後の空き時間に、必要なら状態を作り直す
            }
            catch (SegmentFatalException ex)
            {
                await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Error, new ErrorInfo($"認識に失敗しました: {ex.Message}", Fatal: true, RequestId: requestId), CancellationToken.None).ConfigureAwait(false);
                return 4;
            }
            catch (Exception ex) when (ex is not InvalidDataException)
            {
                await WorkerProtocol.WriteJsonAsync(pipe, FrameType.Error, new ErrorInfo($"認識に失敗しました: {ex.Message}", RequestId: requestId), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
