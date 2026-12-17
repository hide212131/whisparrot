using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Whisparrot.Infrastructure.Haas;

namespace Whisparrot.App.Views;

/// <summary>
/// Haas ランタイム（アプリに同梱した資産）の第三者ライセンス表示。資産の <c>licenses/</c> 一式を、展開の有無によらず読める形で出す。
/// 内容はマニフェストと照合してから表示する。PDF・RTF（Arm の EULA、Microsoft の条項）は検証済みの内容を書き出して既定のビューアで開く。
/// ArmPL EULA §2.1(a): ARM64 版の利用は同梱の Arm EULA に従う旨も、ここに示す。
/// </summary>
internal sealed class ThirdPartyNoticesWindow : Window
{
    internal const string ArmPlStatement =
        "このランタイム（ARM64 版）には、PyTorch に含まれる Arm Performance Libraries（armpl_lp64.dll）が入っています。"
        + "その利用は、同梱の Arm Performance Libraries EULA に従います。このランタイムを利用することで、利用者は同 EULA の条件に拘束されます"
        + "（再配布は実質的な追加機能を持つソフトウェアの一部としてオブジェクトコードのみ。改変・リバースエンジニアリングの禁止、Arm の名称・商標の使用制限など）。"
        + "EULA 全文は一覧の armpl-… にあります。";

    private readonly HaasNotices _notices;
    private readonly ListBox _list = new() { Width = 280, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBox _body = new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, AcceptsReturn = true, FontFamily = new System.Windows.Media.FontFamily("Consolas, MS Gothic"),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
    private readonly Button _openExternal = new() { Content = "外部のビューアで開く(_O)", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 6, 0, 0), IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left };
    private IReadOnlyList<HaasNoticeDocument> _docs = [];

    public ThirdPartyNoticesWindow(HaasNotices notices)
    {
        _notices = notices;
        Title = "第三者ライセンス（Haas ランタイム）";
        Width = 960; Height = 640; MinWidth = 640; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var root = new DockPanel { Margin = new Thickness(12) };
        var statementText = new StringBuilder("Haas ランタイムに同梱した部品のライセンス全文と出自の一覧です（アプリに含まれる資産の licenses フォルダ）。表示前に内容をマニフェストと照合します。");
        var top = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        top.Children.Add(new TextBlock { Text = statementText.ToString(), TextWrapping = TextWrapping.Wrap });
        var armpl = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), FontWeight = FontWeights.SemiBold, Visibility = Visibility.Collapsed };
        top.Children.Add(armpl);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        var bottom = new StackPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        bottom.Children.Add(_openExternal);
        root.Children.Add(bottom);

        _list.SetValue(DockPanel.DockProperty, Dock.Left);
        root.Children.Add(_list);
        root.Children.Add(_body);
        Content = root;

        try
        {
            _docs = _notices.List();
            foreach (var d in _docs) _list.Items.Add(d.IsText ? d.Display : d.Display + "  [外部で開く]");
            if (_docs.Any(d => d.Component.StartsWith("armpl-", StringComparison.Ordinal)))
            {
                armpl.Text = ArmPlStatement;
                armpl.Visibility = Visibility.Visible;
            }
            if (_docs.Count == 0) _body.Text = "ライセンス文書が見つかりません。";
        }
        catch (Exception ex)
        {
            _body.Text = ex is HaasRuntimeException hr ? $"ライセンス文書を読めません（{hr.Code}）。" : "ライセンス文書を読めません。";
        }

        _list.SelectionChanged += (_, _) => ShowSelected();
        _openExternal.Click += (_, _) => OpenExternal();
        // 既定の選択: 構成部品の出自一覧（無ければ先頭）。
        var index = _docs.ToList().FindIndex(d => d.Path.EndsWith("THIRD-PARTY-INDEX.md", StringComparison.Ordinal));
        if (_docs.Count > 0) _list.SelectedIndex = Math.Max(index, 0);
    }

    private HaasNoticeDocument? Selected => _list.SelectedIndex is >= 0 and var i && i < _docs.Count ? _docs[i] : null;

    private void ShowSelected()
    {
        _openExternal.IsEnabled = false;
        if (Selected is not { } d) return;
        try
        {
            if (!d.IsText)
            {
                _body.Text = "この文書は PDF / RTF です。「外部のビューアで開く」で読めます（内容を検証してから一時フォルダへ書き出して開きます）。";
                _openExternal.IsEnabled = true;
                return;
            }
            _body.Text = Encoding.UTF8.GetString(_notices.Read(d.Path));
            _body.ScrollToHome();
        }
        catch (Exception ex)
        {
            _body.Text = ex is HaasRuntimeException hr ? $"読み出しに失敗しました（{hr.Code}）。" : "読み出しに失敗しました。";
        }
    }

    private void OpenExternal()
    {
        if (Selected is not { } d) return;
        try
        {
            // 展開キャッシュとは別の、版に依らない通知専用の置き場（内容はマニフェストで検証済み）。
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "whisparrot", "notices");
            var path = _notices.Export(d.Path, dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _body.Text = ex is HaasRuntimeException hr ? $"書き出しに失敗しました（{hr.Code}）。" : "書き出しまたは起動に失敗しました。";
        }
    }
}
