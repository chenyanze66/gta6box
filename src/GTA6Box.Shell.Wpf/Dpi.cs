using System;
using System.Runtime.InteropServices;

namespace GTA6Box.Shell.Wpf;

/// <summary>进程级 DPI 感知：PER_MONITOR_AWARE_V2。必须在任何窗口创建前调用，否则 150% 下整窗位图拉伸、1px 线必发虚。</summary>
public static class Dpi
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr ctx);

    private static readonly IntPtr PER_MONITOR_AWARE_V2 = new(-4);

    public static bool EnablePerMonitor()
    {
        try { return SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2); }
        catch { return false; }
    }

    /// <summary>0=Unaware 1=System 2=PerMonitor；期望 2。</summary>
    public static int Current()
    {
        try { return GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext()); }
        catch { return -1; }
    }
}
