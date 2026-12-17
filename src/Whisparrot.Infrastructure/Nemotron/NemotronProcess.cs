using System.Diagnostics;
using Whisparrot.Infrastructure.Recognition;

namespace Whisparrot.Infrastructure.Nemotron;

/// <summary>起動した ASR ワーカーの最小ハンドル。テストでは in-memory の fake に差し替える。</summary>
internal interface INemotronProcess : IDisposable
{
    Stream Stdin { get; }
    Stream Stdout { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    /// <summary>stderr の末尾（件数・長さ制限つき）。診断用。音声や認識本文は子が出さない。</summary>
    IReadOnlyList<string> StderrTail { get; }
    void Kill();
}

internal interface INemotronLauncher
{
    INemotronProcess Launch(string exePath);
}

/// <summary>シェルを介さず絶対パスで起動し、標準入出力パイプで通信する。Job Object に入れて親の終了時に回収する。</summary>
internal sealed class NemotronProcessLauncher : INemotronLauncher
{
    public INemotronProcess Launch(string exePath)
    {
        if (!Path.IsPathRooted(exePath)) throw new ArgumentException("ワーカーは絶対パスで指定します", nameof(exePath));
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
        };
        var p = Process.Start(psi) ?? throw new InvalidOperationException("ASR ワーカーを起動できません");
        JobObject.Assign(p);
        return new RealProcess(p);
    }

    /// <summary>起動済みプロセスの <see cref="INemotronProcess"/> 実装（Haas ワーカーのホストも共用する）。</summary>
    internal sealed class RealProcess : INemotronProcess
    {
        private const int MaxLines = 20, MaxLineLength = 400;
        private readonly Process _p;
        private readonly Queue<string> _tail = new();

        public RealProcess(Process p)
        {
            _p = p;
            // stderr は読み捨てつつ末尾だけ残す（パイプを詰まらせない）。
            p.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                var line = e.Data.Length > MaxLineLength ? e.Data[..MaxLineLength] : e.Data;
                lock (_tail)
                {
                    _tail.Enqueue(line);
                    while (_tail.Count > MaxLines) _tail.Dequeue();
                }
            };
            p.BeginErrorReadLine();
        }

        public Stream Stdin => _p.StandardInput.BaseStream;
        public Stream Stdout => _p.StandardOutput.BaseStream;
        public bool HasExited => _p.HasExited;
        public int? ExitCode => _p.HasExited ? _p.ExitCode : null;

        public IReadOnlyList<string> StderrTail
        {
            get { lock (_tail) return _tail.ToArray(); }
        }

        public void Kill()
        {
            try { _p.Kill(entireProcessTree: true); } catch { }
        }

        public void Dispose() => _p.Dispose();
    }
}
