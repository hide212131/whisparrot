using System.Runtime.InteropServices;
using System.Text;
using Whisparrot.Core;

namespace Whisparrot.App.Windows;

/// <summary>前景ウインドウの所有プロセスの実行ファイル名を返す（GetForegroundWindow → PID → QueryFullProcessImageName）。</summary>
internal sealed class ForegroundProbe : IForegroundProbe
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder name, ref int size);

    public string? GetForegroundExecutableName()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return null;
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref size) ? System.IO.Path.GetFileName(sb.ToString(0, size)) : null;
        }
        finally { CloseHandle(h); }
    }
}
