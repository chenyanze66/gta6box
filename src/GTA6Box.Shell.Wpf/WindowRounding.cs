using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace GTA6Box.Shell.Wpf;

/// <summary>
/// 真圆角：不再用 AllowsTransparency（那是让窗口变成 layered window，DWM 会在窗口矩形外
/// 补一圈方形描边与阴影，看起来就是"最外侧直角"，同时丢掉硬件合成）。
/// 现在窗口不透明，圆角由系统层裁：
///   · Win11（build ≥ 22000）→ DwmSetWindowAttribute(DWMWA_WINDOW_CORNER_PREFERENCE = ROUND)，带抗锯齿、跟随系统；
///   · Win10 1909 → SetWindowRgn 一个圆角矩形窗口区域，物理像素、无 AA；
///   两条路都在窗口尺寸/DPI 变化时重算，避免拉伸后圆角变方。
/// </summary>
internal static class WindowRounding
{
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int w, int h);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr hRgn, bool redraw);

    private static bool IsWin11 => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>把圆角应用到窗口；可反复调用（尺寸变化后重调）。</summary>
    public static void Apply(Window window, double cornerDip = 10)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (IsWin11)
        {
            int round = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            int dark = 1;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            return;
        }

        // Win10：用窗口区域裁圆角（DIP → 物理像素）
        var src = PresentationSource.FromVisual(window);
        double sx = 1, sy = 1;
        if (src?.CompositionTarget is { } ct)
        {
            var m = ct.TransformToDevice;
            sx = m.M11; sy = m.M22;
        }

        int w = (int)Math.Round(window.ActualWidth * sx);
        int h = (int)Math.Round(window.ActualHeight * sy);
        if (w <= 0 || h <= 0) return;

        int r = (int)Math.Round(cornerDip * 2 * sx);   // CreateRoundRectRgn 的宽/高是椭圆直径
        var rgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, r, r);
        if (rgn == IntPtr.Zero) return;
        // 成功后区域归系统所有，不能再 DeleteObject
        _ = SetWindowRgn(hwnd, rgn, true);
    }

    /// <summary>
    /// 置前并抢一次焦点。启动后被别的窗口盖住时，用户会以为程序没反应；
    /// Topmost 抖一下是失焦进程里 SetForegroundWindow 生效的常见做法。
    /// </summary>
    public static void BringToFront(Window window)
    {
        window.Activate();
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            bool prev = window.Topmost;
            window.Topmost = true;
            window.Topmost = prev;
            window.Focus();
            SetForegroundWindow(hwnd);
        }
        catch { /* 前台锁定时失败属于系统策略，不影响功能 */ }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
