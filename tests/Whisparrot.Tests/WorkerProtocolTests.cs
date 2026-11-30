using System.Buffers.Binary;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Tests;

public sealed class WorkerProtocolTests
{
    [Fact]
    public async Task Frame_roundtrip()
    {
        var ms = new MemoryStream();
        await WorkerProtocol.WriteAsync(ms, FrameType.Hello, new byte[] { 1, 2, 3 }, default);
        ms.Position = 0;
        var (type, payload) = await WorkerProtocol.ReadAsync(ms, default);
        Assert.Equal(FrameType.Hello, type);
        Assert.Equal(new byte[] { 1, 2, 3 }, payload);
    }

    [Fact]
    public async Task Request_roundtrip_keeps_every_sample()
    {
        float[] samples = [0f, 0.5f, -0.25f, 1f];
        var (header, parsed) = WorkerProtocol.ParseRequest(WorkerProtocol.BuildRequest(new RequestHeader("ja", 4, samples.Length), samples));
        Assert.Equal("ja", header.Language);
        Assert.Equal(samples, parsed);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Oversized_or_negative_length_is_rejected()
    {
        foreach (var len in new[] { WorkerProtocol.MaxPayload + 1, -1, int.MaxValue })
        {
            var buf = new byte[5];
            BinaryPrimitives.WriteInt32LittleEndian(buf, len);
            buf[4] = (byte)FrameType.Request;
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerProtocol.ReadAsync(new MemoryStream(buf), default));
        }
    }

    [Fact]
    public async Task Unknown_frame_type_is_rejected()
    {
        var buf = new byte[] { 0, 0, 0, 0, 99 };
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerProtocol.ReadAsync(new MemoryStream(buf), default));
    }

    [Fact]
    public async Task Truncated_stream_is_reported_as_end_of_stream()
    {
        var buf = new byte[] { 10, 0, 0, 0, (byte)FrameType.Request, 1, 2 };
        await Assert.ThrowsAsync<EndOfStreamException>(() => WorkerProtocol.ReadAsync(new MemoryStream(buf), default));
    }

    [Fact]
    public void Request_with_mismatched_pcm_length_is_rejected()
    {
        var good = WorkerProtocol.BuildRequest(new RequestHeader("ja", 1, 4), new float[4]);
        Assert.Throws<InvalidDataException>(() => WorkerProtocol.ParseRequest(good[..^4]));
        Assert.Throws<InvalidDataException>(() => WorkerProtocol.ParseRequest([1, 2]));
    }
}

/// <summary>区間専用の子のプロトコル拡張（要求番号・準備の内訳・復元不能の印）。従来の子とは、欠けた項目を既定値として読めることで互換を保つ。</summary>
public sealed class WorkerProtocolSegmentTests
{
    [Fact]
    public void Request_id_survives_the_request_roundtrip_and_defaults_to_zero()
    {
        float[] samples = [0.25f, -0.5f];
        var (header, parsed) = WorkerProtocol.ParseRequest(WorkerProtocol.BuildRequest(new RequestHeader("ja", 4, samples.Length, 7), samples));
        Assert.Equal(7, header.RequestId);
        Assert.Equal(samples, parsed);
        Assert.Equal(0, new RequestHeader("ja", 4, 0).RequestId);
    }

    [Fact]
    public void Frames_without_the_new_fields_are_read_with_defaults()
    {
        var ready = WorkerProtocol.ParseJson<ReadyInfo>("""{"Backend":"cpu","Library":"cpu","Detail":""}"""u8.ToArray());
        Assert.Null(ready.Timings);
        var result = WorkerProtocol.ParseJson<ResultInfo>("""{"Text":"あ","Backend":"cpu"}"""u8.ToArray());
        Assert.Equal((0, null), (result.RequestId, result.Timings));
        var error = WorkerProtocol.ParseJson<ErrorInfo>("""{"Message":"x"}"""u8.ToArray());
        Assert.False(error.Fatal);
        Assert.Equal(0, error.RequestId);
    }

    [Fact]
    public void Preparation_timings_and_the_fatal_mark_roundtrip_as_numbers_only()
    {
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ReadyInfo("cpu", "cpu", "", new() { ["factory_ms"] = 160, ["state_init_ms"] = 15 }));
        var ready = WorkerProtocol.ParseJson<ReadyInfo>(bytes);
        Assert.Equal(160, ready.Timings!["factory_ms"]);
        var err = WorkerProtocol.ParseJson<ErrorInfo>(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ErrorInfo("復元不能", true, 3)));
        Assert.True(err.Fatal);
        Assert.Equal(3, err.RequestId);
    }

    [Fact]
    public void Segment_worker_arguments_are_parsed_and_batch_arguments_stay_batch()
    {
        var batch = WorkerArgs.Parse(["--pipe", "p", "--nonce", "00", "--backend", "cpu", "--model", "m"]);
        Assert.Null(batch.Segment);
        var seg = WorkerArgs.Parse(["--pipe", "p", "--nonce", "00", "--backend", "cpu", "--model", "m", "--mode", "segment", "--language", "ja", "--threads", "6"]);
        Assert.Equal(new SegmentWorkerConfig("ja", 6), seg.Segment);
        Assert.Throws<ArgumentException>(() => WorkerArgs.Parse(["--pipe", "p", "--nonce", "00", "--model", "m", "--mode", "segment", "--language", "ja", "--threads", "0"]));
        Assert.Throws<ArgumentException>(() => WorkerArgs.Parse(["--pipe", "p", "--nonce", "00", "--model", "m", "--mode", "segment", "--threads", "2"]));
    }
}
