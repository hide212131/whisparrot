using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Whisparrot.Infrastructure.Recognition;

/// <summary>
/// KILL_ON_JOB_CLOSE の Job Object。親が（異常終了を含めて）消えたとき、認識子を孤児として残さない。
/// </summary>
internal static class JobObject
{
    private static readonly Lazy<IntPtr> Handle = new(Create);

    public static void Assign(Process p)
    {
        if (Handle.Value == IntPtr.Zero) return;
        AssignProcessToJobObject(Handle.Value, p.Handle);
    }

    /// <summary>
    /// 専用の Job Object（KILL_ON_JOB_CLOSE ＋ プロセスごとのコミット上限）に入れる。上限を超えるメモリ確保は OS が失敗させる（ワーカーは例外または異常終了し、親はワーカー障害として扱う）。
    /// 専用ハンドルは子の終了で閉じる（親が消えれば OS が閉じて子孫を回収する）。上限を設定できなかった場合は false（呼び出し側は共有の Job Object へ入れる）。
    /// </summary>
    public static bool AssignWithCommitLimit(Process p, long commitLimitBytes)
    {
        if (commitLimitBytes <= 0) return false;
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return false;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_PROCESS_MEMORY;
        info.ProcessMemoryLimit = (UIntPtr)(ulong)commitLimitBytes;
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size) || !AssignProcessToJobObject(job, p.Handle))
            {
                CloseHandle(job);
                return false;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
        try
        {
            var closed = 0;
            void CloseOnce() { if (Interlocked.Exchange(ref closed, 1) == 0) CloseHandle(job); }
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) => CloseOnce();
            if (p.HasExited) CloseOnce(); // Exited の登録前に終わっていた場合も閉じる
        }
        catch { /* 閉じ漏れてもプロセス終了で OS が回収する */ }
        return true;
    }

    private static IntPtr Create()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size)) return IntPtr.Zero;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
        return job; // プロセス寿命の間ハンドルを保持する（閉じるのはプロセス終了時）
    }

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x100;
    private const int JobObjectExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attrs, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint size);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
