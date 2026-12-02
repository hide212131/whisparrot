using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Whisparrot.Core;

namespace Whisparrot.Infrastructure.Hane;

/// <summary>
/// Hane の制御チャネル。名前付きパイプ <c>hane-voice-control</c>、1 接続で 1 要求・1 応答、改行区切りの JSON（UTF-8）。
/// 要求 <c>{"command":"toggle"}</c>、応答 <c>{"result":"started|stopped|error"}</c>。
/// </summary>
internal sealed class HaneControlClient(string pipeName = HaneControlClient.DefaultPipeName) : IHaneControlClient
{
    public const string DefaultPipeName = "hane-voice-control";

    public async Task<HaneControlResult?> ToggleAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                System.Security.Principal.TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
            var request = Encoding.UTF8.GetBytes("{\"command\":\"toggle\"}\n");
            await pipe.WriteAsync(request, cts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(cts.Token).ConfigureAwait(false);
            var line = await ReadLineAsync(pipe, cts.Token).ConfigureAwait(false);
            return ParseResponse(line);
        }
        catch
        {
            return null; // 接続失敗・期限切れ・I/O 失敗は呼び出し側でフォールバック
        }
    }

    internal static HaneControlResult? ParseResponse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject o || o["result"] is not JsonValue v || !v.TryGetValue<string>(out var s)) return null;
            return s switch
            {
                "started" => HaneControlResult.Started,
                "stopped" => HaneControlResult.Stopped,
                "error" => HaneControlResult.Error,
                _ => null,
            };
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static async Task<string?> ReadLineAsync(Stream s, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var buf = new byte[256];
        while (bytes.Count < 4096)
        {
            var n = await s.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) break;
            var nl = Array.IndexOf(buf, (byte)'\n', 0, n);
            if (nl >= 0) { bytes.AddRange(buf.AsSpan(0, nl).ToArray()); return Encoding.UTF8.GetString(bytes.ToArray()); }
            bytes.AddRange(buf.AsSpan(0, n).ToArray());
        }
        return bytes.Count == 0 ? null : Encoding.UTF8.GetString(bytes.ToArray());
    }
}
