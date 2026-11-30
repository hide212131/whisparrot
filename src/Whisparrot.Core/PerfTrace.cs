using System.Diagnostics;
using System.Text;

namespace Whisparrot.Core;

/// <summary>
/// 実時間性能の計測記録（エンジンモードのローカル認識）。単調時計（<see cref="Stopwatch"/>）の時刻・所要時間・件数・サイズだけを JSON Lines で書く。
/// 音声・認識本文・トークン・パスは記録しない（呼び出し側が数値と固定名だけを渡す）。既定は無効で、環境変数 <c>WHISPARROT_PERF_TRACE</c> にファイルパスを指定したときだけ書く。
/// 子プロセスの内訳は子から親へ数値として返り、親が子の識別付きで記録する。
/// </summary>
public static class PerfTrace
{
    private static readonly object Lock = new();
    private static readonly StreamWriter? File = Open(Environment.GetEnvironmentVariable("WHISPARROT_PERF_TRACE"));
    private static readonly long Origin = Stopwatch.GetTimestamp();

    /// <summary>テストと診断が受け取る口。記録の有効・無効にかかわらず呼ばれる。</summary>
    public static Action<PerfEvent>? Sink { get; set; }

    public static bool Enabled => File is not null || Sink is not null;

    /// <summary>記録する。<paramref name="fields"/> の値は数値だけ（ミリ秒・件数・バイト数・0/1）。<paramref name="child"/> は子の識別（連番）。</summary>
    public static void Emit(string name, int? child = null, Dictionary<string, long>? fields = null)
    {
        var sink = Sink;
        if (File is null && sink is null) return;
        var ev = new PerfEvent(Stopwatch.GetElapsedTime(Origin).TotalMilliseconds, name, child, fields ?? []);
        sink?.Invoke(ev);
        if (File is null) return;
        var sb = new StringBuilder();
        sb.Append("{\"t_ms\":").Append(ev.TMs.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(",\"name\":\"").Append(name).Append('"');
        if (child is { } c) sb.Append(",\"child\":").Append(c);
        foreach (var (k, v) in ev.Fields) sb.Append(",\"").Append(k).Append("\":").Append(v);
        sb.Append('}');
        lock (Lock)
        {
            try { File.WriteLine(sb.ToString()); } catch { /* 計測の失敗で認識を止めない */ }
        }
    }

    private static StreamWriter? Open(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true }; }
        catch { return null; }
    }
}

/// <summary><paramref name="TMs"/> はプロセス内の単調時計での起点からのミリ秒。</summary>
public sealed record PerfEvent(double TMs, string Name, int? Child, IReadOnlyDictionary<string, long> Fields);
