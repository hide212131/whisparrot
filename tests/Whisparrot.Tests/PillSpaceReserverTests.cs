using Whisparrot.App.Windows;
using static Whisparrot.App.Windows.NativeMethods;

namespace Whisparrot.Tests;

/// <summary>ピルの下端予約（AppBar）の登録・解除の対応と、配置・帯の高さの計算。実際の作業領域への効果は Windows 実機でのみ確認できる。</summary>
public sealed class PillSpaceReserverTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pill-reserve-" + Guid.NewGuid().ToString("N"));
    private string Marker => Path.Combine(_dir, "pill-reserve.active");
    private static readonly RECT Monitor = new() { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
    private static readonly IntPtr Hwnd = new(42);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class FakeApi : IAppBarApi
    {
        public readonly List<string> Calls = new();
        public bool RegisterResult = true;
        public bool Register(IntPtr hwnd, uint callbackMessage) { Calls.Add("new"); return RegisterResult; }
        public bool SetBottom(IntPtr hwnd, RECT monitor, int thickness, out RECT approved)
        {
            Calls.Add($"set:{thickness}");
            approved = new RECT { Left = monitor.Left, Right = monitor.Right, Top = monitor.Bottom - thickness, Bottom = monitor.Bottom };
            return true;
        }
        public void Remove(IntPtr hwnd) => Calls.Add("remove");
    }

    [Fact]
    public void Reserve_ThenRelease_RegistersAndRemovesOnce_AndTracksMarker()
    {
        var api = new FakeApi();
        var r = new PillSpaceReserver(api, Marker);
        Assert.True(r.Reserve(Hwnd, Monitor, 76));
        Assert.True(r.IsReserved);
        Assert.True(File.Exists(Marker));
        r.Release();
        r.Release(); // 二重解除は何もしない
        Assert.False(r.IsReserved);
        Assert.False(File.Exists(Marker));
        Assert.Equal(new[] { "new", "set:76", "remove" }, api.Calls);
    }

    [Fact]
    public void Reserve_WhileReserved_ReleasesFirst_SoRegistrationsNeverStack()
    {
        var api = new FakeApi();
        var r = new PillSpaceReserver(api, Marker);
        r.Reserve(Hwnd, Monitor, 76);
        r.Reserve(Hwnd, Monitor, 100);
        r.Release();
        Assert.Equal(new[] { "new", "set:76", "remove", "new", "set:100", "remove" }, api.Calls);
    }

    [Fact]
    public void Reserve_WhenRegistrationFails_LeavesNothingBehind()
    {
        var api = new FakeApi { RegisterResult = false };
        var r = new PillSpaceReserver(api, Marker);
        Assert.False(r.Reserve(Hwnd, Monitor, 76));
        Assert.False(r.IsReserved);
        Assert.False(File.Exists(Marker));
        r.Release();
        Assert.DoesNotContain("remove", api.Calls);
    }

    [Fact]
    public void Reserve_WithNoThickness_DoesNothing()
    {
        var api = new FakeApi();
        var r = new PillSpaceReserver(api, Marker);
        Assert.False(r.Reserve(Hwnd, Monitor, 0));
        Assert.Empty(api.Calls);
    }

    [Fact]
    public void Refresh_ReappliesSameThickness_OnlyWhileReserved()
    {
        var api = new FakeApi();
        var r = new PillSpaceReserver(api, Marker);
        r.Refresh();
        Assert.Empty(api.Calls);
        r.Reserve(Hwnd, Monitor, 76);
        r.Refresh();
        Assert.Equal(new[] { "new", "set:76", "set:76" }, api.Calls);
    }

    [Fact]
    public void SweepStale_WithMarker_CyclesAnEmptyBandAndClearsMarker()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Marker, "123");
        var api = new FakeApi();
        var r = new PillSpaceReserver(api, Marker);
        Assert.True(r.SweepStale(Hwnd, Monitor));
        Assert.Equal(new[] { "new", "set:0", "remove" }, api.Calls);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void SweepStale_WithoutMarker_DoesNothing()
    {
        var api = new FakeApi();
        Assert.False(new PillSpaceReserver(api, Marker).SweepStale(Hwnd, Monitor));
        Assert.Empty(api.Calls);
    }

    [Theory]
    [InlineData(1.0, 1920, 1040, 280, 52, 820, 964, 76)]   // 100%: 余白 24 + 高さ 52
    [InlineData(1.5, 3840, 2120, 420, 78, 1710, 2006, 114)] // 150%: 余白 36 + 高さ 78
    [InlineData(2.0, 2560, 1400, 560, 104, 1000, 1248, 152)]
    public void Placement_CentersAtBottom_AndBandMatchesWindowPlusMargin(double scale, int right, int workBottom, int w, int h, int x, int y, int thickness)
    {
        var work = new RECT { Left = 0, Top = 0, Right = right, Bottom = workBottom };
        Assert.Equal((x, y), PillPlacement.Position(work, w, h, scale));
        Assert.Equal(thickness, PillPlacement.Thickness(workBottom, y));
    }

    [Fact]
    public void Placement_OnSecondaryMonitorWithOffset_StaysInsideThatWorkArea()
    {
        var work = new RECT { Left = 1920, Top = -200, Right = 3840, Bottom = 840 };
        var (x, y) = PillPlacement.Position(work, 280, 52, 1.0);
        Assert.Equal(1920 + 820, x);
        Assert.Equal(840 - 52 - 24, y);
    }
}
