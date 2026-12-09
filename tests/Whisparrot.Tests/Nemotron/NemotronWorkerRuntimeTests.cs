using Whisparrot.Infrastructure.Nemotron;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Tests.Nemotron;

public sealed class NemotronWorkerRuntimeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "whisparrot-nemo-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class MemorySource(Dictionary<string, byte[]> files) : INativeResourceSource
    {
        public IReadOnlyList<string> Names => files.Keys.ToArray();
        public Stream Open(string name) => new MemoryStream(files[name]);
    }

    private static Dictionary<string, byte[]> Files() => new()
    {
        ["nemo/nemo-speech-worker.exe"] = [1, 2, 3, 4],
        ["nemo/nemo_speech_asr.dll"] = [5, 6, 7],
        ["nemo/licenses/LICENSE"] = [8, 9],
    };

    private NemotronWorkerRuntime Create(Dictionary<string, byte[]>? files = null, string version = "1.0.0", string rid = "win-arm64") =>
        new(new MemorySource(files ?? Files()), _root, version, rid);

    [Fact]
    public void Extracts_under_version_and_rid_and_returns_the_absolute_worker_path()
    {
        var path = Create(version: "0.4.2-preview.1", rid: "win-x64").EnsureExtracted();

        Assert.True(Path.IsPathRooted(path));
        Assert.Equal(WorkerFileName, Path.GetFileName(path));
        Assert.StartsWith(Path.Combine(_root, "0.4.2-preview.1", "win-x64", NemotronWorkerRuntime.DirPrefix), path);
        var dir = Path.GetDirectoryName(path)!;
        Assert.Equal(new byte[] { 5, 6, 7 }, File.ReadAllBytes(Path.Combine(dir, "nemo_speech_asr.dll")));
        Assert.Equal(new byte[] { 8, 9 }, File.ReadAllBytes(Path.Combine(dir, "licenses", "LICENSE")));
        Assert.True(File.Exists(Path.Combine(dir, NemotronWorkerRuntime.MarkerFileName)));
    }

    private const string WorkerFileName = NemotronWorkerRuntime.WorkerFileName;

    [Fact]
    public void A_complete_extraction_is_reused_without_rewriting()
    {
        var rt = Create();
        var path = rt.EnsureExtracted();
        var stamp = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);

        Assert.Equal(path, Create().EnsureExtracted());
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void A_tampered_file_is_repaired_even_with_the_same_size()
    {
        var path = Create().EnsureExtracted();
        var dll = Path.Combine(Path.GetDirectoryName(path)!, "nemo_speech_asr.dll");
        File.WriteAllBytes(dll, [9, 9, 9]);

        Assert.Equal(path, Create().EnsureExtracted());
        Assert.Equal(new byte[] { 5, 6, 7 }, File.ReadAllBytes(dll));
    }

    [Fact]
    public void A_directory_without_the_completion_marker_is_never_trusted()
    {
        var path = Create().EnsureExtracted();
        var dir = Path.GetDirectoryName(path)!;
        File.Delete(Path.Combine(dir, NemotronWorkerRuntime.MarkerFileName));
        File.Delete(Path.Combine(dir, "nemo_speech_asr.dll")); // 展開途中のように欠けた状態

        Assert.Equal(path, Create().EnsureExtracted());
        Assert.True(File.Exists(Path.Combine(dir, "nemo_speech_asr.dll")));
        Assert.True(File.Exists(Path.Combine(dir, NemotronWorkerRuntime.MarkerFileName)));
    }

    [Fact]
    public void Leftover_partial_temp_directories_are_not_used_and_do_not_block_extraction()
    {
        var rt = Create();
        var path = rt.EnsureExtracted();
        var final = Path.GetDirectoryName(path)!;
        Directory.Delete(final, true);
        var tmp = final + ".tmp-deadbeef"; // 前回の異常終了の残骸（exe だけ、マーカーなし）
        Directory.CreateDirectory(tmp);
        File.WriteAllBytes(Path.Combine(tmp, WorkerFileName), [1, 2, 3, 4]);

        var again = Create().EnsureExtracted();

        Assert.Equal(path, again);
        Assert.True(File.Exists(Path.Combine(final, NemotronWorkerRuntime.MarkerFileName)));
        Assert.True(Directory.Exists(tmp)); // 他プロセスの展開中かもしれないので新しい残骸は触らない
    }

    [Fact]
    public void Old_temp_directories_are_collected()
    {
        var rt = Create();
        var final = Path.GetDirectoryName(rt.EnsureExtracted())!;
        var tmp = final + ".tmp-old";
        Directory.CreateDirectory(tmp);
        File.WriteAllBytes(Path.Combine(tmp, "x"), [1]);
        Directory.SetLastWriteTimeUtc(tmp, DateTime.UtcNow.AddHours(-3));

        Create().EnsureExtracted();

        Assert.False(Directory.Exists(tmp));
    }

    [Fact]
    public async Task Concurrent_extractions_all_succeed_with_one_complete_directory()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => Create().EnsureExtracted())));

        Assert.Single(results.Distinct());
        var ridDir = Path.Combine(_root, "1.0.0", "win-arm64");
        Assert.Single(Directory.GetDirectories(ridDir));
        Assert.Empty(Directory.GetDirectories(ridDir, "*.tmp-*"));
        Assert.True(File.Exists(results[0]));
    }

    [Fact]
    public void Different_versions_use_separate_directories_and_the_unused_old_one_is_collected()
    {
        var oldPath = Create(version: "1.0.0").EnsureExtracted();
        var newPath = Create(version: "1.0.1").EnsureExtracted();

        Assert.NotEqual(Path.GetDirectoryName(oldPath), Path.GetDirectoryName(newPath));
        Assert.True(File.Exists(newPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(oldPath))); // 使用中でなければ回収
    }

    [Fact]
    public void An_old_version_whose_worker_is_running_is_left_intact()
    {
        if (!OperatingSystem.IsWindows()) return; // 実行中 exe を消せないのは Windows の挙動
        var oldPath = Create(version: "1.0.0").EnsureExtracted();
        using var locked = new FileStream(oldPath, FileMode.Open, FileAccess.Read, FileShare.Read); // 実行中を模す

        Create(version: "1.0.1").EnsureExtracted();

        var oldDir = Path.GetDirectoryName(oldPath)!;
        Assert.True(File.Exists(oldPath));
        Assert.True(File.Exists(Path.Combine(oldDir, "nemo_speech_asr.dll")));
        Assert.True(File.Exists(Path.Combine(oldDir, NemotronWorkerRuntime.MarkerFileName)));
    }

    [Fact]
    public void Changed_content_in_the_same_version_gets_its_own_directory()
    {
        var a = Create().EnsureExtracted();
        var files = Files();
        files["nemo/nemo_speech_asr.dll"] = [5, 6, 8];
        var b = Create(files).EnsureExtracted();

        Assert.NotEqual(Path.GetDirectoryName(a), Path.GetDirectoryName(b));
        Assert.Equal(new byte[] { 5, 6, 8 }, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(b)!, "nemo_speech_asr.dll")));
    }

    [Fact]
    public void Resolve_returns_null_when_nothing_is_embedded()
    {
        var rt = Create(new Dictionary<string, byte[]>());
        Assert.False(rt.IsEmbedded);
        Assert.Null(rt.Resolve());
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void Resolve_extracts_and_then_reextracts_if_the_directory_disappears()
    {
        var rt = Create();
        var path = rt.Resolve();
        Assert.NotNull(path);
        Directory.Delete(Path.GetDirectoryName(path)!, true);

        Assert.Equal(path, rt.Resolve());
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Resolve_returns_null_on_a_failure_and_reports_it()
    {
        var files = Files();
        files["nemo/../evil.dll"] = [1];
        var rt = Create(files);

        Assert.Null(rt.Resolve());
        Assert.NotNull(rt.LastError);
        Assert.False(Directory.Exists(Path.Combine(_root, "1.0.0")));
    }

    [Fact]
    public void Resource_names_that_escape_the_directory_are_rejected()
    {
        var files = Files();
        files["nemo/a/../../x.dll"] = [1];
        Assert.Throws<InvalidDataException>(() => Create(files).EnsureExtracted());
    }

    [Fact]
    public void Worker_resolution_order_is_env_then_adjacent_then_bundled()
    {
        Directory.CreateDirectory(_root);
        var env = Path.Combine(_root, "env-worker.exe");
        File.WriteAllBytes(env, [1]);
        var app = Path.Combine(_root, "app");
        var adjacent = Path.Combine(app, "nemo-speech-worker", "nemo-speech-worker.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(adjacent)!);
        File.WriteAllBytes(adjacent, [1]);
        Func<string?> bundled = () => "BUNDLED";

        Assert.Equal(env, NemotronEngine.ResolveWorkerPath(env, app, bundled));
        Assert.Equal(adjacent, NemotronEngine.ResolveWorkerPath(null, app, bundled));
        Assert.Equal(adjacent, NemotronEngine.ResolveWorkerPath("  ", app, bundled));
        File.Delete(adjacent);
        Assert.Equal("BUNDLED", NemotronEngine.ResolveWorkerPath(null, app, bundled));
        Assert.Null(NemotronEngine.ResolveWorkerPath(null, app, null));
    }

    [Fact]
    public void An_invalid_env_override_does_not_silently_fall_back()
    {
        Assert.Null(NemotronEngine.ResolveWorkerPath(Path.Combine(_root, "missing.exe"), _root, () => "BUNDLED"));
        Assert.Null(NemotronEngine.ResolveWorkerPath("relative.exe", _root, () => "BUNDLED"));
    }
}
