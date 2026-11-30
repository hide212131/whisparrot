// Licensed under the MIT license: https://opensource.org/licenses/MIT

namespace Whisper.net;

/// <summary>
/// Wall-clock timings and decode observations of one <c>ProcessAsync</c> call.
/// </summary>
/// <param name="StateInit">Native inference state creation done for this call (zero when an owned state was reused).</param>
/// <param name="PreEncode">From the start of the full call to the first encoder-begin callback (log-mel and, if requested, language detection).</param>
/// <param name="Full">The whole <c>whisper_full_with_state</c> call (log-mel, encode and decode; excludes <paramref name="StateInit"/>).</param>
/// <param name="DecodeSteps">Number of logits-filter callbacks seen (one per decoded step per live decoder). Zero means nothing was observed.</param>
/// <param name="RandomSamplingPossible">
/// True when a decode pass was restarted within one encoder window (temperature fallback), which makes whisper.cpp sample with the
/// decoder-0 random generator. Only observed for processors built with <see cref="WhisperProcessorBuilder.WithReusableState"/>.
/// </param>
public readonly record struct WhisperProcessingTimings(TimeSpan StateInit, TimeSpan PreEncode, TimeSpan Full, int DecodeSteps = 0, bool RandomSamplingPossible = false);
