namespace Whisparrot.Core;

/// <summary>制御チャネルの応答。</summary>
public enum HaneControlResult { Started, Stopped, Error }

/// <summary>前景ウインドウのプロセスの実行ファイル名（拡張子付き）。取れなければ null。</summary>
public interface IForegroundProbe
{
    string? GetForegroundExecutableName();
}

/// <summary>Hane の制御チャネル（名前付きパイプ）のクライアント。</summary>
public interface IHaneControlClient
{
    /// <summary>toggle を送る。接続失敗・期限切れ・応答が解釈できないときは null（呼び出し側は単体へフォールバックする）。</summary>
    Task<HaneControlResult?> ToggleAsync(TimeSpan timeout, CancellationToken ct = default);
}

/// <summary>
/// ホットキー操作の振り分け。前景が Hane のときだけ制御チャネルへ toggle を伝え、応答があれば単体は録音を始めない。
/// それ以外（前景が他アプリ・接続できない・期限切れ・応答不明）は従来どおり単体の音声入力を始める。
/// </summary>
public sealed class HotkeyRouter(IForegroundProbe probe, IHaneControlClient control, Action standaloneToggle)
{
    public const string HaneExecutableName = "hane.exe";

    public static readonly TimeSpan ControlTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>ホットキー操作の入口。呼び出しスレッドを塞がない。</summary>
    public Task HandleAsync() => Task.Run(RouteAsync);

    public async Task RouteAsync()
    {
        HaneControlResult? result = null;
        try
        {
            var exe = probe.GetForegroundExecutableName();
            if (string.Equals(exe, HaneExecutableName, StringComparison.OrdinalIgnoreCase))
                result = await control.ToggleAsync(ControlTimeout).ConfigureAwait(false);
        }
        catch
        {
            result = null; // 判定や通信の失敗で従来動作を壊さない
        }
        if (result is null) standaloneToggle();
    }
}
