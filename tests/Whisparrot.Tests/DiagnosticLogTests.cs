using System.Text.Json;
using Whisparrot.Core;
using Whisparrot.Infrastructure.Logging;

namespace Whisparrot.Tests;

/// <summary>ローカル診断（設計 §4）: JSON Lines・許可リスト・上限付きローテーション・書き込み失敗の継続・間引きの件数報告。</summary>
public sealed class DiagnosticLogTests : IDisposable
{
    private const string Sid = "0123456789abcdef0123456789abcdef";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "whisparrot-diag-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    private static DiagnosticEntry Entry(string reason = "target_missing", long ms = 10) =>
        new("standalone", Sid, ms, "deliver", "not_applied", reason, Seq: 1, Attempt: 2, Effect: "not_applied", Route: "paste-message", QueueDepth: 3);

    private string[] Lines(string component, int generation = 0)
    {
        var name = generation == 0 ? $"diag-{component}.jsonl" : $"diag-{component}.{generation}.jsonl";
        var path = Path.Combine(_dir, name);
        return File.Exists(path) ? File.ReadAllLines(path) : [];
    }

    [Fact]
    public async Task Writes_one_json_line_with_the_fixed_schema_fields()
    {
        using var log = new JsonlDiagnosticLog(_dir, "test", "t-schema");
        log.Write(Entry());
        await log.FlushAsync();

        var line = Assert.Single(Lines("t-schema"));
        using var doc = JsonDocument.Parse(line);
        var r = doc.RootElement;
        Assert.Equal(1, r.GetProperty("schema").GetInt32());
        Assert.Equal("standalone", r.GetProperty("component").GetString());
        Assert.Equal("test", r.GetProperty("build").GetString());
        Assert.Equal(Sid, r.GetProperty("session_id").GetString());
        Assert.Equal("deliver", r.GetProperty("stage").GetString());
        Assert.Equal("target_missing", r.GetProperty("reason").GetString());
        Assert.Equal(1, r.GetProperty("seq").GetInt32());
        Assert.Equal(2, r.GetProperty("attempt").GetInt32());
        Assert.Equal(3, r.GetProperty("queue_depth").GetInt32());
        Assert.StartsWith("20", r.GetProperty("utc").GetString());
    }

    [Fact]
    public async Task Only_allow_listed_fields_in_fixed_formats_are_written()
    {
        using var log = new JsonlDiagnosticLog(_dir, "test", "t-allow");
        // 自由文・本文らしい値・不正な ID を渡しても、固定形式の識別子しか通らない。
        log.Write(new DiagnosticEntry("standalone", "C:\\Users\\me\\secret.txt", 1, "deliver", "こんにちは 機密の本文", "例外: 本文は『こんにちは』", Route: "C:\\Windows\\notepad.exe"));
        await log.FlushAsync();

        var line = Assert.Single(Lines("t-allow"));
        Assert.DoesNotContain("こんにちは", line);
        Assert.DoesNotContain("secret", line);
        Assert.DoesNotContain("notepad", line);
        using var doc = JsonDocument.Parse(line);
        Assert.Equal("unknown_code", doc.RootElement.GetProperty("reason").GetString());
        Assert.Equal("", doc.RootElement.GetProperty("session_id").GetString());
        Assert.Equal("deliver", doc.RootElement.GetProperty("stage").GetString());
        Assert.Equal("unknown", doc.RootElement.GetProperty("outcome").GetString());
        Assert.False(doc.RootElement.TryGetProperty("route", out _));
    }

    [Fact]
    public async Task Rotates_at_the_size_limit_and_keeps_only_the_configured_generations()
    {
        using var log = new JsonlDiagnosticLog(_dir, "test", "t-rot", maxFileBytes: 400, generations: 3);
        for (var i = 0; i < 40; i++) log.Write(Entry(ms: i));
        await log.FlushAsync();

        Assert.True(File.Exists(Path.Combine(_dir, "diag-t-rot.jsonl")));
        Assert.True(File.Exists(Path.Combine(_dir, "diag-t-rot.1.jsonl")));
        Assert.True(File.Exists(Path.Combine(_dir, "diag-t-rot.2.jsonl")));
        Assert.False(File.Exists(Path.Combine(_dir, "diag-t-rot.3.jsonl")));
        foreach (var f in Directory.GetFiles(_dir, "diag-t-rot*")) Assert.True(new FileInfo(f).Length <= 400);
    }

    [Fact]
    public async Task Unwritable_target_does_not_throw_and_the_drop_count_is_reported_after_recovery()
    {
        var root = Path.Combine(Path.GetTempPath(), "whisparrot-diag-blocked-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(root, "x"); // ディレクトリを作れない場所（書き込み不可）
        try
        {
            using var log = new JsonlDiagnosticLog(Path.Combine(root, "d"), "test", "t-fail");
            log.Write(Entry());
            log.Write(Entry());
            await log.FlushAsync();
            Assert.Equal(2, log.PendingDropped); // 例外にせず数える

            File.Delete(root); // 復帰
            log.Write(Entry());
            await log.FlushAsync();

            var path = Path.Combine(root, "d", "diag-t-fail.jsonl");
            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            using var doc = JsonDocument.Parse(lines[1]);
            Assert.Equal("log", doc.RootElement.GetProperty("stage").GetString());
            Assert.Equal("dropped", doc.RootElement.GetProperty("outcome").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("queue_depth").GetInt32()); // 間引いた件数を復帰後に出す
            Assert.Equal(0, log.PendingDropped);
        }
        finally
        {
            if (File.Exists(root)) File.Delete(root);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Core_entry_type_has_no_field_that_could_carry_text()
    {
        var names = typeof(DiagnosticEntry).GetProperties().Select(p => p.Name).ToHashSet();
        foreach (var forbidden in new[] { "Text", "Body", "Context", "Message", "Path", "Title", "Exception", "Token" })
            Assert.DoesNotContain(forbidden, names);
    }
}
