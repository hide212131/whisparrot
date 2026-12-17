using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Whisparrot.App.Windows;
using Whisparrot.Core;
using Whisparrot.Core.Settings;
using static Whisparrot.App.Windows.NativeMethods;

namespace Whisparrot.App.Views;

/// <summary>
/// 最小ピル（設計 §6.1）。280x52 DIP・角丸 26。WS_EX_NOACTIVATE + MA_NOACTIVATE + SW_SHOWNOACTIVATE 相当で
/// フォーカスを奪わない。録音中は 5 本のレベルと 停止 / 取消、認識中・入力中は文言と 取消。
/// </summary>
internal sealed class PillWindow : Window
{
    private readonly Rectangle[] _bars = new Rectangle[5];
    private readonly TextBlock _label = new();
    private readonly StackPanel _levels = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _stop = MakeButton("■", "停止");
    private readonly Button _cancel = MakeButton("×", "取消");
    private readonly Button _results = MakeButton("入力結果", "入力結果を開く");
    private readonly System.Windows.Threading.DispatcherTimer _autoHide = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly float[] _history = new float[5];
    private CancelMode _cancelMode = CancelMode.Cancel;
    private SessionState _state = SessionState.Idle;
    private LiveRecognition _live = LiveRecognition.None;

    /// <summary>×の意味。回収表示中の×は本文を破棄せず（ピルを隠すだけ・再投入の確認待ちを取り消すだけ）、破棄は「入力結果」から明示する。</summary>
    private enum CancelMode { Cancel, HidePill, CancelReinject }

    public event Action? StopClicked;
    public event Action? CancelClicked;
    public event Action? ResultsClicked;
    public event Action? ReinjectCancelClicked;

    public PillWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Width = 280;
        Height = 52;
        Focusable = false;

        for (var i = 0; i < _bars.Length; i++)
        {
            _bars[i] = new Rectangle { Width = 5, Height = 6, Margin = new Thickness(2, 0, 2, 0), RadiusX = 2, RadiusY = 2, Fill = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
            _levels.Children.Add(_bars[i]);
        }
        _label.Foreground = Brushes.White;
        _label.TextTrimming = TextTrimming.CharacterEllipsis;
        _label.VerticalAlignment = VerticalAlignment.Center;
        _label.HorizontalAlignment = HorizontalAlignment.Center;

        var grid = new Grid { Margin = new Thickness(18, 0, 14, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mic = new Ellipse { Width = 14, Height = 14, Fill = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(mic, "マイク");
        Grid.SetColumn(mic, 0);
        var center = new Grid { Margin = new Thickness(12, 0, 12, 0) };
        center.Children.Add(_levels);
        center.Children.Add(_label);
        Grid.SetColumn(center, 1);
        _results.Width = double.NaN;
        _results.MinWidth = 28;
        _results.Padding = new Thickness(8, 0, 8, 0);
        _results.Visibility = Visibility.Collapsed;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_stop);
        buttons.Children.Add(_results);
        buttons.Children.Add(_cancel);
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(mic);
        grid.Children.Add(center);
        grid.Children.Add(buttons);

        Content = new Border { CornerRadius = new CornerRadius(26), Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B)), Child = grid };
        _stop.Click += (_, _) => StopClicked?.Invoke();
        _cancel.Click += (_, _) =>
        {
            switch (_cancelMode)
            {
                case CancelMode.HidePill: Hide(); break;
                case CancelMode.CancelReinject: ReinjectCancelClicked?.Invoke(); break;
                default: CancelClicked?.Invoke(); break;
            }
        };
        _results.Click += (_, _) => ResultsClicked?.Invoke();
        _autoHide.Tick += (_, _) => { _autoHide.Stop(); if (_cancelMode == CancelMode.HidePill) Hide(); };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
            HwndSource.FromHwnd(hwnd)?.AddHook(NoActivateHook);
        };
        ShowState(SessionState.Idle);
    }

    private static IntPtr NoActivateHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    private static Button MakeButton(string glyph, string name)
    {
        var b = new Button
        {
            Content = glyph,
            Width = 28,
            Height = 28,
            Margin = new Thickness(2, 0, 0, 0),
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
            BorderThickness = new Thickness(0),
            Focusable = false,
            ToolTip = name,
        };
        AutomationProperties.SetName(b, name);
        return b;
    }

    /// <summary>UI スレッドから呼ぶ。Idle で隠し、それ以外は表示する（フォーカスは奪わない）。</summary>
    public void ShowState(SessionState state, RecognitionEngine? engine = null, RecoveryView? recovery = null)
    {
        _state = state;
        _autoHide.Stop();
        _cancelMode = CancelMode.Cancel;
        _results.Visibility = Visibility.Collapsed;
        _label.ToolTip = null;
        _cancel.ToolTip = "取消";
        switch (state)
        {
            case SessionState.Recording:
                _levels.Visibility = Visibility.Visible;
                _label.Visibility = Visibility.Collapsed;
                _stop.IsEnabled = true;
                _cancel.IsEnabled = true;
                _stop.Visibility = Visibility.Visible;
                Array.Clear(_history);
                Redraw();
                ApplyRecordingLive();
                Present();
                break;
            case SessionState.Recognizing:
                SetLabel(engine == RecognitionEngine.Cloud ? "クラウド認識中" : _live.Note == RecognitionNote.WhisperFallback ? "Whisper で認識中" : "認識中", cancelEnabled: true);
                Present();
                break;
            case SessionState.Polishing:
                SetLabel("整文中", cancelEnabled: true);
                Present();
                break;
            case SessionState.Inserting:
            case SessionState.InsertingRaw:
                SetLabel("入力中", cancelEnabled: false);
                Present();
                break;
            case SessionState.Flushing:
                // ストリーミングの停止後。録音中は従来のマイクレベルだけで、残りの処理を知らせるのはここだけ（設計 §4.3）。
                SetLabel(LagNote(_live.Note) ? "残りを認識中" : "残りを入力中", cancelEnabled: true);
                Present();
                break;
            case SessionState.Failed:
                // 入力できなかった・確認できなかった本文は回収に残っている。短い理由と「入力結果」から操作する。
                var why = recovery?.Segments.FirstOrDefault(x => x.IsBlocking)?.Reason;
                SetLabel(why is null ? "入力できませんでした" : $"入力できませんでした（{RecoveryCodes.Describe(why)}）", cancelEnabled: true);
                if (recovery is not null) ShowResultsButton(CancelMode.HidePill);
                Present();
                break;
            default:
                ShowIdle(recovery);
                break;
        }
    }

    private static bool LagNote(RecognitionNote n) => n is RecognitionNote.Preparing or RecognitionNote.CatchingUp or RecognitionNote.Behind;

    /// <summary>
    /// 認識の状況（Nemotron の準備中・遅れ・フォールバック・暫定文）を示す。UI スレッドから呼ぶ。録音中・停止後の残り処理中だけ表示を変え、
    /// それ以外の状態では値を覚えるだけ（状態の切り替えで文言を決める）。
    /// </summary>
    public void ShowLive(LiveRecognition live)
    {
        _live = live;
        if (_state == SessionState.Recording) ApplyRecordingLive();
        else if (_state == SessionState.Flushing) SetLabel(LagNote(live.Note) ? "残りを認識中" : "残りを入力中", cancelEnabled: true);
    }

    /// <summary>録音中の中央表示。注記（準備中・追いつき中・遅れ）があれば文言、なければ暫定文の末尾、どちらもなければレベル（Whisper フォールバック中は小さく添える）。</summary>
    private void ApplyRecordingLive()
    {
        _levels.HorizontalAlignment = HorizontalAlignment.Stretch;
        _label.HorizontalAlignment = HorizontalAlignment.Center;
        var haas = _live.Engine == "haas";
        string? text = _live.Note switch
        {
            RecognitionNote.Preparing => haas ? "Haas の認識を準備中" : "認識を準備中",
            RecognitionNote.CatchingUp => "追いつき中",
            RecognitionNote.Behind => "認識が遅れています",
            _ => null,
        };
        if (text is null && _live.Partial is { Length: > 0 } partial)
            text = (partial.Length > 10 ? "…" + partial[^10..] : partial);
        if (text is not null)
        {
            _levels.Visibility = Visibility.Collapsed;
            _label.Visibility = Visibility.Visible;
            _label.Text = text;
            _label.ToolTip = _live.Note switch
            {
                RecognitionNote.Preparing => haas ? "Haas の認識を準備しています。録音は続き、準備でき次第、遅れた音声を先に認識します" : "認識を準備しています。録音は続き、準備でき次第、遅れた音声を先に認識します",
                RecognitionNote.CatchingUp => "遅れた音声を実時間より速く認識しています",
                RecognitionNote.Behind => "認識が実時間に間に合っていません。遅れが 32 秒に達すると録音を止めます",
                _ => null,
            };
            AutomationProperties.SetName(_label, text);
        }
        else if (_live.Note == RecognitionNote.WhisperFallback)
        {
            _levels.Visibility = Visibility.Visible;
            _levels.HorizontalAlignment = HorizontalAlignment.Left;
            _label.Visibility = Visibility.Visible;
            _label.HorizontalAlignment = HorizontalAlignment.Right;
            _label.Text = haas ? "今回は Whisper で認識" : "Whisper";
            _label.ToolTip = (haas ? "Haas" : "Nemotron") + " を使えないため、この回は Whisper で認識します";
            AutomationProperties.SetName(_label, "Whisper で認識");
        }
        else if (haas && _live.Note == RecognitionNote.None)
        {
            // Haas は暫定文を出さない。準備済みで録音中であることを小さく示す（レベル表示は残す）。
            _levels.Visibility = Visibility.Visible;
            _levels.HorizontalAlignment = HorizontalAlignment.Left;
            _label.Visibility = Visibility.Visible;
            _label.HorizontalAlignment = HorizontalAlignment.Right;
            _label.Text = "Haas で認識中";
            _label.ToolTip = "Haas で認識しています。話し終えると区間ごとに認識して入力します";
            AutomationProperties.SetName(_label, "Haas で認識中");
        }
        else
        {
            _levels.Visibility = Visibility.Visible;
            _label.Visibility = Visibility.Collapsed;
            _label.ToolTip = null;
        }
    }

    private void ShowIdle(RecoveryView? r)
    {
        if (r is null) { Hide(); return; }
        if (r.Reinject == ReinjectPhase.AwaitingTarget)
        {
            SetLabel($"入力先で {Whisparrot.App.Windows.HotkeyService.ReinjectKey.Display} を押す", cancelEnabled: true);
            _cancelMode = CancelMode.CancelReinject;
            Present();
        }
        else if (r.Reinject == ReinjectPhase.Sending)
        {
            SetLabel("再投入中", cancelEnabled: false);
            Present();
        }
        else if (r.Blocking)
        {
            var n = r.Segments.Count(x => x.IsBlocking);
            SetLabel($"未解決の入力結果 {n} 件", cancelEnabled: true);
            ShowResultsButton(CancelMode.HidePill);
            Present();
        }
        else if (r.OnlyPlainSent)
        {
            // 通常送出後の短い表示。反映の確認・コピーへ進める。放置すれば隠れるが、本文は次の録音の開始まで残る。
            SetLabel("入力操作を送りました", cancelEnabled: true);
            ShowResultsButton(CancelMode.HidePill);
            Present();
            _autoHide.Start();
        }
        else Hide(); // 整文だけが未反映など、止める必要のないものはトレイから回収する
    }

    private void ShowResultsButton(CancelMode cancelMode)
    {
        _results.Visibility = Visibility.Visible;
        _cancelMode = cancelMode;
        _cancel.ToolTip = cancelMode == CancelMode.HidePill ? "ピルを隠す（本文は残ります）" : "取消";
    }

    private void SetLabel(string text, bool cancelEnabled)
    {
        _levels.Visibility = Visibility.Collapsed;
        _label.Visibility = Visibility.Visible;
        _label.Text = text;
        _label.ToolTip = text;
        AutomationProperties.SetName(_label, text);
        _stop.Visibility = Visibility.Collapsed;
        _cancel.IsEnabled = cancelEnabled;
    }

    public void PushLevel(float level)
    {
        for (var i = 0; i < _history.Length - 1; i++) _history[i] = _history[i + 1];
        _history[^1] = level;
        Redraw();
    }

    private void Redraw()
    {
        for (var i = 0; i < _bars.Length; i++) _bars[i].Height = 6 + _history[i] * 24;
    }

    private void Present()
    {
        if (IsVisible) return; // 位置は表示開始時にだけ決める（録音中にフォーカスが移っても飛ばない）
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        // 録音開始時の前景ウィンドウのあるモニターの作業領域の下中央、24 DIP 上。
        var target = GetForegroundWindow();
        var monitor = MonitorFromWindow(target == IntPtr.Zero ? hwnd : target, 2 /* MONITOR_DEFAULTTOPRIMARY */);
        var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(monitor, ref info)) return;
        var dpi = GetDpiForWindow(hwnd);
        var scale = (dpi == 0 ? 96 : dpi) / 96.0;
        int w = (int)Math.Round(Width * scale), h = (int)Math.Round(Height * scale);
        var work = info.rcWork;
        var x = work.Left + ((work.Right - work.Left) - w) / 2;
        var y = work.Bottom - h - (int)Math.Round(24 * scale);
        Show(); // ShowActivated=false
        SetWindowPos(hwnd, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }
}
