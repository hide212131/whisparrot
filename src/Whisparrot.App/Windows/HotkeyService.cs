using System.Windows.Interop;
using Whisparrot.Core;

namespace Whisparrot.App.Windows;

/// <summary>
/// メッセージ専用ウィンドウ + <c>RegisterHotKey</c>（設計 §5）。候補を順に試し、登録に成功した最初のものを採用する。
/// 全候補が失敗しても例外にしない（トレイから開始/停止できる）。Win キーを奪う低レベルフックは使わない。
/// </summary>
internal sealed class HotkeyService : IDisposable
{
    private const int HotkeyIdA = 0x7701;
    private const int HotkeyIdB = 0x7702;
    private const int HotkeyIdReinject = 0x7703;

    /// <summary>再投入の確認キー（入力先にフォーカスを合わせて押す）。設定には保存しない固定値で、確認待ちの間だけ登録する。</summary>
    public static readonly Hotkey ReinjectKey = new(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x0D /* VK_RETURN */, "Ctrl+Alt+Enter");

    private bool _reinjectRegistered;
    private int _activeId = HotkeyIdA;
    private HwndSource? _source;
    private IntPtr _hwnd;

    public event Action? Pressed;

    /// <summary>再投入の確認キーが押された。</summary>
    public event Action? ReinjectConfirmPressed;

    /// <summary>採用したキー。全滅なら null。</summary>
    public Hotkey? Adopted { get; private set; }

    /// <summary>候補ごとの結果（キー表示, 成功か, Win32 エラー）。採用キーとともに記録・表示に使う。</summary>
    public List<(string Display, bool Ok, int Error)> Attempts { get; } = [];

    private void EnsureWindow()
    {
        if (_source is not null) return;
        _source = new HwndSource(new HwndSourceParameters("whisparrot-hotkey") { ParentWindow = NativeMethods.HWND_MESSAGE, Width = 0, Height = 0 });
        _source.AddHook(WndProc);
        _hwnd = _source.Handle;
    }

    /// <summary>
    /// 設定画面での変更用。新しいキーの登録に成功してから旧登録を解除する（失敗時は旧キーのまま）。
    /// 登録検査（設計 §6.2）を兼ねる。
    /// </summary>
    public bool TryReplace(Hotkey next, out int win32Error)
    {
        win32Error = 0;
        EnsureWindow();
        if (Adopted is not null && Whisparrot.Core.Settings.HotkeyFormat.SameKey(Adopted, next)) return true;
        var newId = _activeId == HotkeyIdA ? HotkeyIdB : HotkeyIdA;
        if (!NativeMethods.RegisterHotKey(_hwnd, newId, (uint)next.Modifiers | NativeMethods.MOD_NOREPEAT, next.VirtualKey))
        {
            win32Error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            return false;
        }
        if (Adopted is not null) NativeMethods.UnregisterHotKey(_hwnd, _activeId);
        _activeId = newId;
        Adopted = next;
        return true;
    }

    public Hotkey? Register(IEnumerable<Hotkey> candidates)
    {
        EnsureWindow();
        Adopted = HotkeyNegotiator.Negotiate(candidates, c =>
        {
            var ok = NativeMethods.RegisterHotKey(_hwnd, _activeId, (uint)c.Modifiers | NativeMethods.MOD_NOREPEAT, c.VirtualKey);
            Attempts.Add((c.Display, ok, ok ? 0 : System.Runtime.InteropServices.Marshal.GetLastWin32Error()));
            return ok;
        });
        return Adopted;
    }

    /// <summary>再投入の確認キーを登録する（確認待ちの間だけ）。登録できなければ false（呼び出し側は再投入を始めない）。</summary>
    public bool TryRegisterReinjectConfirm(out int win32Error)
    {
        win32Error = 0;
        EnsureWindow();
        if (_reinjectRegistered) return true;
        if (!NativeMethods.RegisterHotKey(_hwnd, HotkeyIdReinject, (uint)ReinjectKey.Modifiers | NativeMethods.MOD_NOREPEAT, ReinjectKey.VirtualKey))
        {
            win32Error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            return false;
        }
        _reinjectRegistered = true;
        return true;
    }

    public void UnregisterReinjectConfirm()
    {
        if (!_reinjectRegistered) return;
        NativeMethods.UnregisterHotKey(_hwnd, HotkeyIdReinject);
        _reinjectRegistered = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotkeyIdReinject)
        {
            handled = true;
            ReinjectConfirmPressed?.Invoke();
            return IntPtr.Zero;
        }
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() is HotkeyIdA or HotkeyIdB)
        {
            handled = true;
            Pressed?.Invoke();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterReinjectConfirm();
        if (Adopted is not null) NativeMethods.UnregisterHotKey(_hwnd, _activeId);
        Adopted = null;
        _source?.Dispose();
        _source = null;
    }
}
