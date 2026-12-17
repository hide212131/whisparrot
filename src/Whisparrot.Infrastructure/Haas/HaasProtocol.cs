using System.Buffers.Binary;
using System.Text.Json;

namespace Whisparrot.Infrastructure.Haas;

internal enum HaasFrameType : byte
{
    Hello = 1,    // 親→子 {protocol}、子→親 {protocol, worker}
    Init = 2,     // 親→子: モデルの絶対パス・精度・スレッド数
    Ready = 3,    // 子→親: import・ロード・ウォームアップの後
    Begin = 4,    // 親→子: 区間の宣言 {samples}（区間番号・録音 ID はヘッダ）
    Audio = 5,    // 親→子: [u64 区間内の開始サンプル][float32 LE PCM]
    Decode = 6,   // 親→子: 区間末尾。一括デコードの開始
    Result = 7,   // 子→親: {text, decodeUs, samples, ...}
    Error = 8,    // 子→親: {code, fatal}
    Abort = 9,    // 親→子: 宣言済みの区間を捨てる
}

/// <param name="Segment">区間番号（1 録音の上限 512 に収まる u16）。</param>
internal sealed record HaasFrame(HaasFrameType Type, ushort Segment, uint Generation, ulong RecordingId, byte[] Payload);

internal sealed record HaasHello(int Protocol, string? Worker = null);

/// <param name="Precision">"fp32"（初版）または "bf16"。</param>
internal sealed record HaasInit(string ModelPath, string Precision, int Threads);

/// <summary>ミリ秒・バイト数のみ（音声・本文は含めない）。</summary>
internal sealed record HaasReady(long ImportMs = 0, long LoadMs = 0, long WarmupMs = 0, long TotalInitMs = 0, long PeakWs = 0, long PeakCommit = 0, int Threads = 0, string? Dtype = null);

internal sealed record HaasBegin(int Samples);

internal sealed record HaasResult(string Text, long DecodeUs, int Samples, long PeakWs = 0, long PeakCommit = 0);

internal sealed record HaasWorkerError(string Code, bool Fatal);

/// <summary>
/// 親子のフレーム（フェーズ 0 ワーカーの仕様そのまま）:
/// [u32 LE ペイロード長][u8 型][u8 版][u16 LE 区間番号][u32 LE 世代][u64 LE 録音 ID][ペイロード]。制御と結果は UTF-8 JSON（camelCase）。
/// </summary>
internal static class HaasProtocol
{
    public const int Version = 1;
    public const int HeaderSize = 20;
    public const int MaxPayload = 128 * 1024;
    public const int MaxAudioFrameBytes = 64 * 1024;
    /// <summary>1 音声フレームのサンプル数（8 バイトの開始位置を含めて 64 KiB 以下）。</summary>
    public const int AudioFrameSamples = 16_000;
    public const int MaxSegmentSamples = 480_000;
    public const int MaxTextBytes = 32 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static async Task WriteAsync(Stream s, HaasFrameType type, ushort segment, uint generation, ulong recordingId, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MaxPayload) throw new InvalidDataException("フレームが大きすぎます");
        var buf = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)payload.Length);
        buf[4] = (byte)type;
        buf[5] = Version;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6), segment);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), generation);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(12), recordingId);
        payload.Span.CopyTo(buf.AsSpan(HeaderSize));
        await s.WriteAsync(buf, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    public static Task WriteJsonAsync<T>(Stream s, HaasFrameType type, ushort segment, uint generation, ulong recordingId, T value, CancellationToken ct) =>
        WriteAsync(s, type, segment, generation, recordingId, JsonSerializer.SerializeToUtf8Bytes(value, Json), ct);

    public static async Task<HaasFrame> ReadAsync(Stream s, CancellationToken ct)
    {
        var head = new byte[HeaderSize];
        await ReadExactAsync(s, head, ct).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadUInt32LittleEndian(head);
        var type = (HaasFrameType)head[4];
        if (len > MaxPayload) throw new InvalidDataException($"フレーム長が不正です ({len})");
        if (head[5] != Version) throw new InvalidDataException($"プロトコル版が不正です ({head[5]})");
        if (!Enum.IsDefined(type)) throw new InvalidDataException($"フレーム種別が不正です ({head[4]})");
        var payload = new byte[len];
        await ReadExactAsync(s, payload, ct).ConfigureAwait(false);
        return new HaasFrame(type, BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(6)), BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8)),
            BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(12)), payload);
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

    /// <summary>音声フレームの本文: [u64 LE 区間内の開始サンプル][float32 LE]。</summary>
    public static byte[] BuildAudio(long startSample, ReadOnlySpan<float> samples)
    {
        if (samples.Length is 0 or > AudioFrameSamples) throw new ArgumentOutOfRangeException(nameof(samples), $"1〜{AudioFrameSamples} サンプルのみ");
        if (startSample < 0) throw new ArgumentOutOfRangeException(nameof(startSample));
        var buf = new byte[8 + samples.Length * sizeof(float)];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, (ulong)startSample);
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples).CopyTo(buf.AsSpan(8));
        return buf;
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
