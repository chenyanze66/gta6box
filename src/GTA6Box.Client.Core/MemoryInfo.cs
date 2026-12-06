using System.Runtime.InteropServices;

namespace GTA6Box.Client.Core;

/// <summary>内存与分页文件（提交上限）信息，用来判断会不会 OOM 闪退。</summary>
public static class MemoryInfo
{
    [StructLayout(LayoutKind.Sequential)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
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
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    private static MEMORYSTATUSEX? Read()
    {
        try
        {
            var m = new MEMORYSTATUSEX();
            return GlobalMemoryStatusEx(m) ? m : null;
        }
        catch { return null; }
    }

    public static long TotalPhysical => (long)(Read()?.ullTotalPhys ?? 0);
    public static long AvailablePhysical => (long)(Read()?.ullAvailPhys ?? 0);

    /// <summary>提交上限 = 物理内存 + 分页文件。</summary>
    public static long CommitLimit => (long)(Read()?.ullTotalPageFile ?? 0);

    public static long CommitUsed
    {
        get
        {
            var m = Read();
            if (m is null) return 0;
            return (long)(m.ullTotalPageFile - m.ullAvailPageFile);
        }
    }

    public static long CommitFree => (long)(Read()?.ullAvailPageFile ?? 0);
}
