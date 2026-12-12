using System.Windows;
using System.Windows.Controls;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 断点判定：按**窗口**宽度算，不按页面自身宽度。
/// 页面比窗口窄（rail 57 + 左右边距 36），拿页面宽度当断点会导致 1280 档永远命中窄屏分支。
/// </summary>
public static class Breakpoint
{
    public const double NarrowWidth = 1279;

    public static bool IsNarrow(FrameworkElement page)
    {
        var win = Window.GetWindow(page);
        double w = win?.ActualWidth ?? 0;
        if (w <= 0) w = page.ActualWidth;
        return w < NarrowWidth;
    }
}
