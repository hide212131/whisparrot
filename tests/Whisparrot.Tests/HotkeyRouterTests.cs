using System.IO.Pipes;
using System.Text;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Hane;

namespace Whisparrot.Tests;

public sealed class HotkeyRouterTests
{
    private sealed class Probe(string? exe) : IForegroundProbe
    {
        public string? GetForegroundExecutableName() => exe;
    }

    private sealed class Control(HaneControlResult? result, bool throws = false) : IHaneControlClient
    {
        public int Calls;
        public TimeSpan? Timeout;
        public Task<HaneControlResult?> ToggleAsync(TimeSpan timeout, CancellationToken ct = default)
        {
            Calls++;
            Timeout = timeout;
            if (throws) throw new IOException("boom");
            return Task.FromResult(result);
        }
    }

    private static async Task<(int Standalone, Control Control)> Run(string? exe, HaneControlResult? result, bool throws = false)
    {
        var control = new Control(result, throws);
        var standalone = 0;
        await new HotkeyRouter(new Probe(exe), control, () => standalone++).RouteAsync();
        return (standalone, control);
    }

    [Theory]
    [InlineData(HaneControlResult.Started)]
    [InlineData(HaneControlResult.Stopped)]
    [InlineData(HaneControlResult.Error)]
    public async Task Hane_foreground_with_a_response_does_not_start_standalone(HaneControlResult result)
    {
        var (standalone, control) = await Run("hane.exe", result);
        Assert.Equal(0, standalone);
        Assert.Equal(1, control.Calls);
        Assert.Equal(HotkeyRouter.ControlTimeout, control.Timeout);
    }

    [Fact]
    public async Task Executable_name_match_ignores_case()
    {
        var (standalone, _) = await Run("Hane.EXE", HaneControlResult.Started);
        Assert.Equal(0, standalone);
    }

    [Fact]
    public async Task Hane_foreground_without_a_response_falls_back_to_standalone()
    {
        var (standalone, control) = await Run("hane.exe", null);
        Assert.Equal(1, standalone);
        Assert.Equal(1, control.Calls);
    }

    [Fact]
    public async Task Control_exception_falls_back_to_standalone()
    {
        var (standalone, _) = await Run("hane.exe", null, throws: true);
        Assert.Equal(1, standalone);
    }

    [Theory]
    [InlineData("notepad.exe")]
    [InlineData("hane-helper.exe")]
    [InlineData(null)]
    public async Task Other_foreground_uses_standalone_without_touching_the_channel(string? exe)
    {
        var (standalone, control) = await Run(exe, HaneControlResult.Started);
        Assert.Equal(1, standalone);
        Assert.Equal(0, control.Calls);
    }

    [Theory]
    [InlineData("{\"result\":\"started\"}", HaneControlResult.Started)]
    [InlineData("{\"result\":\"stopped\"}", HaneControlResult.Stopped)]
    [InlineData("{\"result\":\"error\"}", HaneControlResult.Error)]
    [InlineData("{\"result\":\"other\"}", null)]
    [InlineData("not json", null)]
    [InlineData("{\"x\":1}", null)]
    [InlineData("", null)]
    public void Response_parsing(string line, HaneControlResult? expected)
        => Assert.Equal(expected, HaneControlClient.ParseResponse(line));

    [Fact]
    public async Task Pipe_client_round_trips_one_request_and_one_response()
    {
        var name = "hane-voice-control-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serving = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            var buf = new byte[256];
            var n = await server.ReadAsync(buf);
            var request = Encoding.UTF8.GetString(buf, 0, n);
            await server.WriteAsync(Encoding.UTF8.GetBytes("{\"result\":\"started\"}\n"));
            await server.FlushAsync();
            return request;
        });
        var result = await new HaneControlClient(name).ToggleAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(HaneControlResult.Started, result);
        Assert.Equal("{\"command\":\"toggle\"}\n", await serving);
    }

    [Fact]
    public async Task Pipe_client_returns_null_when_nothing_is_listening()
    {
        var result = await new HaneControlClient("hane-voice-control-absent-" + Guid.NewGuid().ToString("N")).ToggleAsync(TimeSpan.FromMilliseconds(300));
        Assert.Null(result);
    }
}
