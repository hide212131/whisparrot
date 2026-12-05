using System.Buffers.Binary;
using Whisparrot.Infrastructure.Nemotron;

namespace Whisparrot.Tests.Nemotron;

public sealed class NemotronProtocolTests
{
    [Fact]
    public async Task Frame_roundtrip_keeps_type_generation_recording_and_payload()
    {
        var ms = new MemoryStream();
        await NemotronProtocol.WriteAsync(ms, NemotronFrameType.Audio, 7, 99, new byte[] { 1, 2, 3 }, default);
        Assert.Equal(NemotronProtocol.HeaderSize + 3, ms.Length);
        ms.Position = 0;
        var f = await NemotronProtocol.ReadAsync(ms, default);
        Assert.Equal(NemotronFrameType.Audio, f.Type);
        Assert.Equal(7u, f.Generation);
        Assert.Equal(99ul, f.RecordingId);
        Assert.Equal(new byte[] { 1, 2, 3 }, f.Payload);
    }

    [Fact]
    public async Task Json_frames_use_camel_case()
    {
        var ms = new MemoryStream();
        await NemotronProtocol.WriteJsonAsync(ms, NemotronFrameType.Ack, 1, 1, new NemotronAck(5120, 4000, 1), default);
        var text = System.Text.Encoding.UTF8.GetString(ms.ToArray(), NemotronProtocol.HeaderSize, (int)ms.Length - NemotronProtocol.HeaderSize);
        Assert.Contains("\"endSample\":5120", text);
        Assert.Contains("\"stepUs\":4000", text);
    }

    [Theory]
    [InlineData(NemotronProtocol.MaxPayload + 1)]
    [InlineData(uint.MaxValue)]
    public async Task Oversized_length_is_rejected(uint len)
    {
        var buf = new byte[NemotronProtocol.HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, len);
        buf[4] = (byte)NemotronFrameType.Audio;
        buf[5] = NemotronProtocol.Version;
        await Assert.ThrowsAsync<InvalidDataException>(() => NemotronProtocol.ReadAsync(new MemoryStream(buf), default));
    }

    [Fact]
    public async Task Unknown_type_and_wrong_version_are_rejected()
    {
        var buf = new byte[NemotronProtocol.HeaderSize];
        buf[4] = 200; buf[5] = NemotronProtocol.Version;
        await Assert.ThrowsAsync<InvalidDataException>(() => NemotronProtocol.ReadAsync(new MemoryStream(buf), default));
        buf[4] = (byte)NemotronFrameType.Hello; buf[5] = 9;
        await Assert.ThrowsAsync<InvalidDataException>(() => NemotronProtocol.ReadAsync(new MemoryStream(buf), default));
    }

    [Fact]
    public async Task Truncated_frame_is_end_of_stream()
    {
        var ms = new MemoryStream();
        await NemotronProtocol.WriteAsync(ms, NemotronFrameType.Audio, 1, 1, new byte[100], default);
        var cut = ms.ToArray()[..^10];
        await Assert.ThrowsAsync<EndOfStreamException>(() => NemotronProtocol.ReadAsync(new MemoryStream(cut), default));
    }

    [Fact]
    public void Audio_roundtrip_keeps_start_and_every_sample()
    {
        float[] pcm = [0f, 0.5f, -0.25f, 1f];
        var (start, samples) = NemotronProtocol.ParseAudio(NemotronProtocol.BuildAudio(10240, pcm));
        Assert.Equal(10240, start);
        Assert.Equal(pcm, samples);
    }

    [Fact]
    public void Audio_limits_are_enforced_on_both_sides()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NemotronProtocol.BuildAudio(0, new float[NemotronProtocol.MaxAudioSamples + 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => NemotronProtocol.BuildAudio(0, ReadOnlySpan<float>.Empty));
        Assert.Throws<InvalidDataException>(() => NemotronProtocol.ParseAudio(new byte[8 + 5]));
        Assert.Throws<InvalidDataException>(() => NemotronProtocol.ParseAudio(new byte[8 + (NemotronProtocol.MaxAudioSamples + 1) * 4]));
        Assert.Throws<InvalidDataException>(() => NemotronProtocol.ParseAudio(new byte[8]));
    }

    [Fact]
    public void Malformed_json_is_invalid_data()
    {
        Assert.Throws<InvalidDataException>(() => NemotronProtocol.ParseJson<NemotronAck>("{"u8.ToArray()));
        Assert.Throws<InvalidDataException>(() => NemotronProtocol.ParseJson<NemotronAck>("null"u8.ToArray()));
    }
}

public sealed class CerTests
{
    [Fact]
    public void Identical_text_is_zero_and_normalization_matches_the_bench_script()
    {
        Assert.Equal(0, Cer.Compute("Ｗｈｉｓｐａｒｒｏｔ です", "whisparrot です", false));
        Assert.Equal(0, Cer.Compute("a, b。c", "ABC", true));
        Assert.NotEqual(0, Cer.Compute("a, b。c", "ABC", false));
    }

    [Fact]
    public void Counts_substitution_insertion_deletion_over_reference_length()
    {
        Assert.Equal(1.0 / 4, Cer.Compute("あいうえ", "あいうお", false), 6);
        Assert.Equal(1.0 / 4, Cer.Compute("あいうえ", "あいう", false), 6);
        Assert.Equal(1.0 / 4, Cer.Compute("あいうえ", "あいうえお", false), 6);
        Assert.Equal(2.0, Cer.Compute("あ", "いう", false)); // 置換 1 + 挿入 1（1 を超えうる）
    }

    [Fact]
    public void Empty_reference_is_defined()
    {
        Assert.Equal(0, Cer.Compute("", "", false));
        Assert.Equal(1, Cer.Compute("", "x", false));
    }

    [Fact]
    public void Surrogate_pairs_count_as_one_character()
    {
        Assert.Equal(1, Cer.Distance("a𠮷b", "axb"));
    }
}

public sealed class NemotronModelTests
{
    [Fact]
    public async Task Verify_reports_missing_and_size_mismatch_without_hashing()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, NemotronModel.FileName);
            Assert.Equal(NemotronModelStatus.Missing, await NemotronModel.VerifyAsync(path));
            await File.WriteAllBytesAsync(path, new byte[1024]);
            Assert.Equal(NemotronModelStatus.SizeMismatch, await NemotronModel.VerifyAsync(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Pinned_values_match_the_design()
    {
        Assert.Equal(742_090_464, NemotronModel.Size);
        Assert.Equal("3fc991d3badad7277c11030a7519832cddaf2057aafed6d4b25147e953a070b1", NemotronModel.Sha256);
        Assert.Equal("nemotron-3.5-asr-streaming-0.6b.q8_0.gguf", NemotronModel.FileName);
    }
}
