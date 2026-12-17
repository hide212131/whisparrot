using System.Diagnostics;
using Whisparrot.Infrastructure.Nemotron;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Infrastructure.Haas;

/// <summary>Haas ワーカー（検証済みランタイムの python.exe ＋アダプター）の起動。テストでは fake に差し替える。</summary>
internal interface IHaasLauncher
{
    /// <param name="runtimeRoot">検証済みランタイムのルート（python.exe・app\haas_worker.py がある）。</param>
    INemotronProcess Launch(HaasRuntimeInfo runtime);
}

/// <summary>
/// シェルを介さず絶対パスで起動する（設計 §3）。<c>-I -B</c>（利用者の Python 設定・user site・バイトコード書き込みを無効）、
/// 環境変数は最小限だけを渡し（認証情報・プロキシ資格情報・利用者の PATH／PYTHON* は渡さない）、ウィンドウなし。
/// 標準入出力の匿名パイプだけで通信し、Job Object（親が消えたら回収）に入れる。
/// </summary>
internal sealed class HaasProcessLauncher : IHaasLauncher
{
    private static readonly string[] PassthroughEnv = ["SystemRoot", "windir", "TEMP", "TMP", "PATHEXT", "COMSPEC"];

    /// <summary>ワーカー 1 個のコミット上限（設計 §8: 親子合算で 6 GiB 以下の予算。実測ピークは約 4.4 GiB）。到達はワーカー障害として扱う。</summary>
    public const long CommitLimitBytes = 6L << 30;

    /// <summary>診断・試験用の上書き（MiB）。正の整数のときだけ使う。</summary>
    internal static long ResolveCommitLimit(string? env) =>
        long.TryParse(env, out var mb) && mb is >= 256 and <= 1 << 20 ? mb << 20 : CommitLimitBytes;

    public INemotronProcess Launch(HaasRuntimeInfo runtime)
    {
        if (!Path.IsPathRooted(runtime.PythonExe) || !Path.IsPathRooted(runtime.WorkerScript)) throw new ArgumentException("ワーカーは絶対パスで指定します");
        var psi = new ProcessStartInfo(runtime.PythonExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = runtime.Root,
        };
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add("-B");
        psi.ArgumentList.Add(runtime.WorkerScript);
        psi.Environment.Clear();
        psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        psi.Environment["PYTHONNOUSERSITE"] = "1";
        psi.Environment["PYTHONUTF8"] = "1";
        foreach (var k in PassthroughEnv)
            if (Environment.GetEnvironmentVariable(k) is { } v) psi.Environment[k] = v;
        var p = Process.Start(psi) ?? throw new InvalidOperationException("Haas ワーカーを起動できません");
        // 専用の Job Object（親が消えたら回収 ＋ コミット上限）。設定できなければ従来の共有 Job Object（回収のみ）へ。
        if (!JobObject.AssignWithCommitLimit(p, ResolveCommitLimit(Environment.GetEnvironmentVariable("WHISPARROT_HAAS_COMMIT_MB")))) JobObject.Assign(p);
        return new NemotronProcessLauncher.RealProcess(p);
    }
}
