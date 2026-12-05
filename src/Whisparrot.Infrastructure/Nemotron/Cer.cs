using System.Text;
using System.Text.RegularExpressions;

namespace Whisparrot.Infrastructure.Nemotron;

/// <summary>
/// 文字誤り率。既存ベンチ（tools/cer.py）と同じ手順: NFKC・小文字化のうえ、空白除去（既定）または記号も除去し、レーベンシュタイン距離 ÷ 原稿の長さ。
/// </summary>
public static partial class Cer
{
    [GeneratedRegex(@"[^\p{L}\p{N}]")]
    private static partial Regex NonWord();

    [GeneratedRegex(@"\s")]
    private static partial Regex Space();

    public static string Normalize(string s, bool stripPunctuation) =>
        (stripPunctuation ? NonWord() : Space()).Replace(s.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), "");

    public static double Compute(string reference, string hypothesis, bool stripPunctuation)
    {
        var a = Normalize(reference, stripPunctuation);
        var b = Normalize(hypothesis, stripPunctuation);
        if (a.Length == 0) return b.Length == 0 ? 0 : 1;
        return (double)Distance(a, b) / ToCodePoints(a).Length;
    }

    public static int Distance(string a, string b)
    {
        // サロゲートペアは 1 文字として数える（Python の str と同じ）。
        var x = ToCodePoints(a);
        var y = ToCodePoints(b);
        var prev = new int[y.Length + 1];
        var cur = new int[y.Length + 1];
        for (var j = 0; j <= y.Length; j++) prev[j] = j;
        for (var i = 1; i <= x.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= y.Length; j++)
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (x[i - 1] == y[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[y.Length];
    }

    private static int[] ToCodePoints(string s)
    {
        var l = new List<int>(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { l.Add(char.ConvertToUtf32(s[i], s[i + 1])); i++; }
            else l.Add(s[i]);
        }
        return [.. l];
    }
}
