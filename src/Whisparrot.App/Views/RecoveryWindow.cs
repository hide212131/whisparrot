using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Whisparrot.Core;

namespace Whisparrot.App.Views;

/// <summary>
/// 「入力結果」（回収の展開表示）。選択できる本文・区間の状態・「コピー」「再投入」「反映を確認」「破棄」を出す。
/// フォーカスを受けられる通常のウィンドウ（本文の選択とキーボード操作のため）。閉じても回収データは破棄しない。
/// コピー・再投入は未投入分が既定で、送出済み・未確認分は重複し得ることを承知のうえで明示して選ぶ。
/// </summary>
internal sealed class RecoveryWindow : Window
{
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly ListBox _segments = new() { Height = 110, Margin = new Thickness(0, 0, 0, 8) };
    private readonly CheckBox _includeSent = new() { Content = "送出済み・未確認の区間も含める（入力先に重複する可能性があります）", Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBox _body = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 120 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Button _copy = new() { Content = "コピー(_C)" };
    private readonly Button _reinject = new() { Content = "再投入(_R)" };
    private readonly Button _confirm = new() { Content = "反映を確認(_A)" };
    private readonly Button _discard = new() { Content = "破棄(_D)" };
    private RecoveryView? _view;

    public event Action<long, bool>? CopyRequested;
    public event Action<long, bool>? ReinjectRequested;
    public event Action<long>? ConfirmAppliedRequested;
    public event Action<long>? DiscardRequested;

    public RecoveryWindow()
    {
        Title = "入力結果 - whisparrot";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var b in new[] { _copy, _reinject, _confirm, _discard })
        {
            b.Margin = new Thickness(4, 0, 0, 0);
            b.Padding = new Thickness(10, 3, 10, 3);
            buttons.Children.Add(b);
        }
        AutomationProperties.SetName(_body, "回収した本文");
        AutomationProperties.SetName(_segments, "区間の状態");
        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(_summary);
        root.Children.Add(_segments);
        root.Children.Add(_includeSent);
        root.Children.Add(_body);
        root.Children.Add(buttons);
        root.Children.Add(_status);
        Content = root;

        _includeSent.Click += (_, _) => RefreshBody();
        _copy.Click += (_, _) => { if (_view is { } v) CopyRequested?.Invoke(v.RecordingId, _includeSent.IsChecked == true); };
        _reinject.Click += (_, _) => { if (_view is { } v) ReinjectRequested?.Invoke(v.RecordingId, _includeSent.IsChecked == true); };
        _confirm.Click += (_, _) => { if (_view is { } v) ConfirmAppliedRequested?.Invoke(v.RecordingId); };
        _discard.Click += (_, _) =>
        {
            if (_view is not { } v) return;
            var answer = System.Windows.MessageBox.Show(this, "この入力結果の本文を破棄します。破棄すると回収できません。よろしいですか？", "whisparrot",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer == MessageBoxResult.Yes) DiscardRequested?.Invoke(v.RecordingId);
        };
        // 閉じる操作（×・Esc）は表示を閉じるだけで、本文は破棄しない。
        Closing += (_, e) =>
        {
            if (System.Windows.Application.Current?.Dispatcher.HasShutdownStarted == true) return; // 終了は止めない
            e.Cancel = true;
            Hide();
        };
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { Hide(); e.Handled = true; } };
    }

    /// <summary>UI スレッドから呼ぶ。回収データが無くなったら閉じる。</summary>
    public void Update(RecoveryView? view)
    {
        _view = view;
        if (view is null) { Hide(); return; }
        var unsent = view.Unsent.Count;
        var unconfirmed = view.SentUnconfirmed.Count;
        _summary.Text = $"未投入 {unsent} 区間・送出済み（未確認）{unconfirmed} 区間"
            + (view.UnrecognizedCount > 0 ? $"・認識できなかった区間 {view.UnrecognizedCount} 件（本文に含まれません）" : "")
            + (view.OtherGroups > 0 ? $"　ほかに {view.OtherGroups} 件の入力結果があります" : "");
        _segments.Items.Clear();
        foreach (var s in view.Segments)
            _segments.Items.Add($"区間 {s.Seq}: {Describe(s)}");
        _includeSent.IsEnabled = view.SentUnconfirmed.Count > 0;
        if (!_includeSent.IsEnabled) _includeSent.IsChecked = false;
        RefreshBody();
        var awaiting = view.Reinject == ReinjectPhase.AwaitingTarget;
        var sending = view.Reinject == ReinjectPhase.Sending;
        _copy.IsEnabled = !sending && !view.CopyBlocked;
        _reinject.IsEnabled = !awaiting && !sending;
        _confirm.IsEnabled = !sending && view.SentUnconfirmed.Count > 0;
        _discard.IsEnabled = !sending;
        _status.Text = sending ? "再投入中です。完了後にコピーできます"
            : awaiting ? $"入力先にフォーカスを合わせて {Whisparrot.App.Windows.HotkeyService.ReinjectKey.Display} で確定してください（10 秒で失効します。本文は残ります）"
            : "コピーしても、破棄するまで本文は保持されます";
    }

    private void RefreshBody()
    {
        if (_view is null) return;
        _body.Text = _includeSent.IsChecked == true ? _view.CopyText(true) : _view.DefaultCopyText;
    }

    private static string Describe(RecoverySegment s)
    {
        var state = s.Effect switch
        {
            DeliveryEffect.NotApplied => "未投入",
            DeliveryEffect.Applied => "反映確認済み",
            _ => s.IsPlainSent ? "入力操作を送りました（反映は未確認）" : "送出済み・反映を確認できません",
        };
        var reason = RecoveryCodes.Describe(s.Reason);
        return reason.Length == 0 ? state : $"{state}（{reason}）";
    }

    /// <summary>UI スレッドから呼ぶ。開く（フォーカスを受ける）。</summary>
    public void Open()
    {
        if (!IsVisible) Show();
        Activate();
    }
}
