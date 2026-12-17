using System.Runtime.InteropServices;

namespace Whisparrot.Infrastructure.Haas;

/// <summary>起動前に見るシステムの空き。<paramref name="AvailablePhysical"/> は利用可能な物理メモリ、<paramref name="AvailableCommit"/> はコミット（物理＋ページファイル）の残り。</summary>
internal readonly record struct HaasMemorySnapshot(long AvailablePhysical, long AvailableCommit);

/// <summary>
/// ワーカーを起動する前の利用可能メモリの確認（設計 §8）。実測のピーク（ワーキングセット約 2.7 GiB、コミット約 4.4 GiB）と OS 用の余裕を確保できないときは、
/// 起動せず <c>haas_memory_insufficient</c> で使用不能として扱う（その回は設定済み Whisper へ。次の録音で空きが戻っていれば使える）。
/// </summary>
internal static class HaasMemory
{
    /// <summary>必要な空き物理メモリ（実測ピークのワーキングセット 2.7 GiB と OS 用の余裕から 2 GiB）。</summary>
    public const long RequiredPhysical = 2L << 30;

    /// <summary>必要なコミットの残り（実測ピークのコミット 4.4 GiB に余裕を足して 5 GiB）。</summary>
    public const long RequiredCommit = 5L << 30;

    /// <summary>足りているとき true。<paramref name="snapshot"/> が取れない（Windows 以外・API の失敗）ときは確認を省く。</summary>
    public static bool IsSufficient(HaasMemorySnapshot? snapshot) =>
        snapshot is not { } s || (s.AvailablePhysical >= RequiredPhysical && s.AvailableCommit >= RequiredCommit);

    /// <summary>現在の空き。取得できなければ null。</summary>
    public static HaasMemorySnapshot? Query()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref m)) return null;
            return new HaasMemorySnapshot((long)Math.Min(m.ullAvailPhys, long.MaxValue), (long)Math.Min(m.ullAvailPageFile, long.MaxValue));
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);
}
