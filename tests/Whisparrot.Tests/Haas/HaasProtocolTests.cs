using System.Buffers.Binary;
using Whisparrot.Infrastructure.Haas;

namespace Whisparrot.Tests.Haas;

/// <summary>フェーズ 0 ワーカーのフレーム仕様（20 バイトヘッダ: len・型・版・区間・世代・録音 ID）の検証。</summary>
public sealed class HaasProtocolTests
{
    [Fact]
    public async Task Header_layout_matches_the_worker_spec()
    {
        var ms = new MemoryStream();
        await HaasProtocol.WriteAsync(ms, HaasFrameType.Audio, 513, 7, 0x0102030405060708UL, new byte[] { 9, 8, 7 }, default);
        var b = ms.ToArray();
        Assert.Equal(20 + 3, b.Length);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(b));
        Assert.Equal((byte)HaasFrameType.Audio, b[4]);
        Assert.Equal(1, b[5]);                                              // IPC 版
        Assert.Equal(513, BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6)));  // 区間番号
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(8)));   // 世代
        Assert.Equal(0x0102030405060708UL, BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(12))); // 録音 ID
        Assert.Equal(new byte[] { 9, 8, 7 }, b[20..]);
    }

    [Fact]
    public async Task A_frame_round_trips()
    {
        var ms = new MemoryStream();
        await HaasProtocol.WriteJsonAsync(ms, HaasFrameType.Begin, 4, 2, 11, new HaasBegin(1234), default);
        ms.Position = 0;
        var f = await HaasProtocol.ReadAsync(ms, default);
        Assert.Equal((HaasFrameType.Begin, (ushort)4, 2u, 11UL), (f.Type, f.Segment, f.Generation, f.RecordingId));
        Assert.Equal(1234, HaasProtocol.ParseJson<HaasBegin>(f.Payload).Samples);
    }

    [Theory]
    [InlineData(0)]    // 型が 0
    [InlineData(10)]   // 定義外の型
    public async Task An_unknown_frame_type_is_rejected(byte type)
    {
        var head = new byte[20];
        head[4] = type; head[5] = 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => HaasProtocol.ReadAsync(new MemoryStream(head), default));
    }

    [Fact]
    public async Task A_wrong_version_or_oversized_length_is_rejected()
    {
        var wrongVersion = new byte[20]; wrongVersion[4] = 7; wrongVersion[5] = 2;
        await Assert.ThrowsAsync<InvalidDataException>(() => HaasProtocol.ReadAsync(new MemoryStream(wrongVersion), default));
        var big = new byte[20]; big[4] = 7; big[5] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(big, HaasProtocol.MaxPayload + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => HaasProtocol.ReadAsync(new MemoryStream(big), default));
    }

    [Fact]
    public async Task A_truncated_frame_is_an_end_of_stream()
    {
        var ms = new MemoryStream();
        await HaasProtocol.WriteAsync(ms, HaasFrameType.Result, 1, 1, 1, new byte[100], default);
        var cut = ms.ToArray()[..60];
        await Assert.ThrowsAsync<EndOfStreamException>(() => HaasProtocol.ReadAsync(new MemoryStream(cut), default));
    }

    [Fact]
    public async Task Writing_more_than_the_payload_limit_fails()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => HaasProtocol.WriteAsync(new MemoryStream(), HaasFrameType.Audio, 1, 1, 1, new byte[HaasProtocol.MaxPayload + 1], default));
    }

    [Fact]
    public void An_audio_frame_stays_within_64_KiB_and_checks_its_bounds()
    {
        var full = HaasProtocol.BuildAudio(32_000, new float[HaasProtocol.AudioFrameSamples]);
        Assert.True(full.Length <= HaasProtocol.MaxAudioFrameBytes);
        Assert.Equal(32_000UL, BinaryPrimitives.ReadUInt64LittleEndian(full));
        Assert.Throws<ArgumentOutOfRangeException>(() => HaasProtocol.BuildAudio(0, new float[HaasProtocol.AudioFrameSamples + 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => HaasProtocol.BuildAudio(0, ReadOnlySpan<float>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => HaasProtocol.BuildAudio(-1, new float[10]));
    }
}
