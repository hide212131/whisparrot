using System.Buffers.Binary;
using System.Text.Json;

namespace Whisparrot.Infrastructure.Nemotron;

internal enum NemotronFrameType : byte
{
    Hello = 1,    // 親→子 {protocol}、子→親 {protocol, worker}
    Init = 2,     // 親→子: モデルの絶対パス・言語・右コンテキスト・EOU
    Ready = 3,    // 子→親: モデルを開いてウォームアップした後
    Begin = 4,    // 親→子: 新しいネイティブストリーム（録音 ID はヘッダ）
    Begun = 5,    // 子→親
    Audio = 6,    // 親→子: [u64 開始サンプル][float32 LE PCM]
    Ack = 7,      // 子→親: 受け入れ済み位置と step の所要
    Partial = 8,  // 子→親: 現在の発話の全文スナップショット
    Final = 9,    // 子→親: 発話確定
    Finish = 10,  // 親→子: 録音終端（flush）
    Ended = 11,   // 子→親: ストリーム回収済み
    Abort = 12,   // 親→子: 取消
    Error = 13,   // 子→親
}

internal sealed record NemotronFrame(NemotronFrameType Type, uint Generation, ulong RecordingId, byte[] Payload);

internal sealed record NemotronHello(int Protocol, string? Worker = null);

/// <param name="Endpointing">発話終端検出（上流ベンチは false、製品は true・800 ms 初期値）。</param>
internal sealed record NemotronInit(string ModelPath, string Language = "ja-JP", int RightContext = 3, bool Endpointing = false, int StopHistoryMs = 800, int WarmupMs = 4000);

/// <summary>ミリ秒・数値のみ（音声・本文は含めない）。</summary>
internal sealed record NemotronReady(long LoadMs, long WarmupMs, long WarmupFirstStepMs, long TotalMs, string? Nemo = null);

/// <param name="ForceEndpointMs">最初の非空 partial から未確定のまま続いたら強制終端するまでの音声時間（0 = しない）。</param>
internal sealed record NemotronBegin(long ForceEndpointMs = 0, int StopHistoryMs = 0);

internal sealed record NemotronBegun(long CreateUs);

internal sealed record NemotronAck(long EndSample, long StepUs, long Results);

internal sealed record NemotronPartial(long Utterance, long Processed, string Text);

internal sealed record NemotronFinal(long Utterance, long Processed, bool Forced, string Text);

internal sealed record NemotronEnded(long Samples, long Utterances, bool Aborted);

internal sealed record NemotronWorkerError(string Code, string Message, bool Fatal);

/// <summary>
/// 親子のフレーム: [u32 LE ペイロード長][u8 型][u8 版][u16 0][u32 世代][u64 録音 ID][ペイロード]。制御と結果は UTF-8 JSON（camelCase）。
/// 長さ・型・版が不正なら <see cref="InvalidDataException"/>。
/// </summary>
internal static class NemotronProtocol
{
    public const int Version = 1;
    public const int HeaderSize = 20;
    public const int MaxPayload = 128 * 1024;
    public const int MaxAudioSamples = 5120;
    public const int MaxTextBytes = 32 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static async Task WriteAsync(Stream s, NemotronFrameType type, uint generation, ulong recordingId, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MaxPayload) throw new InvalidDataException("フレームが大きすぎます");
        var buf = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)payload.Length);
        buf[4] = (byte)type;
        buf[5] = Version;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), generation);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(12), recordingId);
        payload.Span.CopyTo(buf.AsSpan(HeaderSize));
        await s.WriteAsync(buf, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    public static Task WriteJsonAsync<T>(Stream s, NemotronFrameType type, uint generation, ulong recordingId, T value, CancellationToken ct) =>
        WriteAsync(s, type, generation, recordingId, JsonSerializer.SerializeToUtf8Bytes(value, Json), ct);

    public static async Task<NemotronFrame> ReadAsync(Stream s, CancellationToken ct)
    {
        var head = new byte[HeaderSize];
        await ReadExactAsync(s, head, ct).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadUInt32LittleEndian(head);
        var type = (NemotronFrameType)head[4];
        if (len > MaxPayload) throw new InvalidDataException($"フレーム長が不正です ({len})");
        if (head[5] != Version) throw new InvalidDataException($"プロトコル版が不正です ({head[5]})");
        if (!Enum.IsDefined(type)) throw new InvalidDataException($"フレーム種別が不正です ({head[4]})");
        var payload = new byte[len];
        await ReadExactAsync(s, payload, ct).ConfigureAwait(false);
        return new NemotronFrame(type, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8)), BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(12)), payload);
    }

    public static T ParseJson<T>(byte[] payload)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(payload, Json) ?? throw new InvalidDataException("JSON が空です");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("JSON が不正です: " + ex.Message);
        }
    }

    /// <summary>音声フレームの本文: [u64 LE 開始サンプル][float32 LE]。</summary>
    public static byte[] BuildAudio(long startSample, ReadOnlySpan<float> samples)
    {
        if (samples.Length is 0 or > MaxAudioSamples) throw new ArgumentOutOfRangeException(nameof(samples), "1〜5120 サンプルのみ");
        if (startSample < 0) throw new ArgumentOutOfRangeException(nameof(startSample));
        var buf = new byte[8 + samples.Length * sizeof(float)];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, (ulong)startSample);
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples).CopyTo(buf.AsSpan(8));
        return buf;
    }

    public static (long StartSample, float[] Samples) ParseAudio(byte[] payload)
    {
        if (payload.Length < 8 + sizeof(float) || (payload.Length - 8) % sizeof(float) != 0) throw new InvalidDataException("音声フレームの長さが不正です");
        var n = (payload.Length - 8) / sizeof(float);
        if (n > MaxAudioSamples) throw new InvalidDataException("音声フレームが大きすぎます");
        var start = BinaryPrimitives.ReadUInt64LittleEndian(payload);
        if (start > long.MaxValue) throw new InvalidDataException("開始位置が不正です");
        var samples = new float[n];
        Buffer.BlockCopy(payload, 8, samples, 0, n * sizeof(float));
        return ((long)start, samples);
    }

    private static async Task ReadExactAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        var read = 0;
        while (read < buf.Length)
        {
            var n = await s.ReadAsync(buf.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("相手が接続を閉じました");
            read += n;
        }
    }
}
