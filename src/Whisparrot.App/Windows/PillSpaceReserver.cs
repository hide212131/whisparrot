using System.IO;
using System.Runtime.InteropServices;

namespace Whisparrot.App.Windows;

/// <summary>ピルの配置と、画面下端に予約する帯の高さ。DPI は表示先モニターのものを渡す。</summary>
internal static class PillPlacement
{
    public const int Margin = 24; // 作業領域の下端からの余白（DIP）

    /// <summary>作業領域の下中央、<see cref="Margin"/> DIP 上。</summary>
    public static (int X, int Y) Position(NativeMethods.RECT work, int width, int height, double scale) =>
        (work.Left + ((work.Right - work.Left) - width) / 2, work.Bottom - height - (int)Math.Round(Margin * scale));

    /// <summary>予約する帯の高さ（px）: ピルの上端から作業領域の下端まで（下の余白込み）。</summary>
    public static int Thickness(int workBottom, int pillTop) => Math.Max(0, workBottom - pillTop);
}

/// <summary>AppBar（SHAppBarMessage）の呼び出し口。テストでは差し替える。</summary>
internal interface IAppBarApi
{
    bool Register(IntPtr hwnd, uint callbackMessage);
    /// <summary>下端の帯を問い合わせて確定し、システムが認めた矩形を返す。</summary>
    bool SetBottom(IntPtr hwnd, NativeMethods.RECT monitor, int thickness, out NativeMethods.RECT approved);
    void Remove(IntPtr hwnd);
}

internal sealed class ShellAppBarApi : IAppBarApi
{
    private const uint ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3, ABE_BOTTOM = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage, uEdge;
        public NativeMethods.RECT rc;
        public IntPtr lParam;
    }

    [DllImport("shell32.dll")]
    private static extern UIntPtr SHAppBarMessage(uint message, ref APPBARDATA data);

    private static APPBARDATA Data(IntPtr hwnd) => new() { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = hwnd, uEdge = ABE_BOTTOM };

    public bool Register(IntPtr hwnd, uint callbackMessage)
    {
        var d = Data(hwnd);
        d.uCallbackMessage = callbackMessage;
        return SHAppBarMessage(ABM_NEW, ref d) != UIntPtr.Zero;
    }

    public bool SetBottom(IntPtr hwnd, NativeMethods.RECT monitor, int thickness, out NativeMethods.RECT approved)
    {
        var d = Data(hwnd);
        d.rc = new NativeMethods.RECT { Left = monitor.Left, Right = monitor.Right, Top = monitor.Bottom - thickness, Bottom = monitor.Bottom };
        SHAppBarMessage(ABM_QUERYPOS, ref d); // タスクバー等ほかの AppBar を避けた矩形に調整される
        d.rc.Top = d.rc.Bottom - thickness;
        SHAppBarMessage(ABM_SETPOS, ref d);
        approved = d.rc;
        return true;
    }

    public void Remove(IntPtr hwnd)
    {
        var d = Data(hwnd);
        SHAppBarMessage(ABM_REMOVE, ref d);
    }
}

/// <summary>
/// ピルの表示中だけ、そのモニターの下端に帯を予約する（最大化したウィンドウがピルの下へ入り込まないようにする）。
/// <see cref="Reserve"/> と <see cref="Release"/> は表示・非表示と対で呼ぶ。登録中は目印ファイルを置き、
/// 異常終了で予約が残った場合は次回起動時に <see cref="SweepStale"/> が解除を促す。
/// </summary>
internal sealed class PillSpaceReserver
{
    private readonly IAppBarApi _api;
    private readonly string? _markerPath;
    private IntPtr _hwnd;
    private NativeMethods.RECT _monitor;
    private int _thickness;

    public PillSpaceReserver(IAppBarApi api, string? markerPath = null, uint callbackMessage = 0)
    {
        _api = api;
        _markerPath = markerPath;
        CallbackMessage = callbackMessage;
    }

    public uint CallbackMessage { get; }
    public bool IsReserved { get; private set; }

    /// <summary>モニター全体の矩形の下端へ <paramref name="thickness"/> px の帯を予約する。登録済みなら先に解除する。</summary>
    public bool Reserve(IntPtr hwnd, NativeMethods.RECT monitor, int thickness)
    {
        Release();
        if (thickness <= 0) return false;
        WriteMarker();
        if (!_api.Register(hwnd, CallbackMessage)) { DeleteMarker(); return false; }
        _hwnd = hwnd;
        _monitor = monitor;
        _thickness = thickness;
        IsReserved = true;
        _api.SetBottom(hwnd, monitor, thickness, out _);
        return true;
    }

    /// <summary>タスクバーの移動などで位置が変わったときに、同じ高さで取り直す。</summary>
    public void Refresh()
    {
        if (IsReserved) _api.SetBottom(_hwnd, _monitor, _thickness, out _);
    }

    public void Release()
    {
        if (!IsReserved) return;
        IsReserved = false;
        try { _api.Remove(_hwnd); }
        finally { DeleteMarker(); }
    }

    /// <summary>前回が予約中のまま終了していたら、空の帯を登録→解除して、残った予約を作業領域から外させる。</summary>
    public bool SweepStale(IntPtr hwnd, NativeMethods.RECT monitor)
    {
        if (_markerPath is null || !File.Exists(_markerPath)) return false;
        if (_api.Register(hwnd, CallbackMessage))
        {
            _api.SetBottom(hwnd, monitor, 0, out _);
            _api.Remove(hwnd);
        }
        DeleteMarker();
        return true;
    }

    private void WriteMarker()
    {
        if (_markerPath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_markerPath)!);
            File.WriteAllText(_markerPath, Environment.ProcessId.ToString());
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void DeleteMarker()
    {
        if (_markerPath is null) return;
        try { File.Delete(_markerPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
