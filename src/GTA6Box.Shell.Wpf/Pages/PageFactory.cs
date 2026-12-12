using System.Windows;
using System.Windows.Controls;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>五页工厂：rail 索引 → 页面实例。索引与 MainWindow.NavItem 顺序一致。</summary>
public static class PageFactory
{
    public const int Launch = 0, Resources = 1, Performance = 2, Input = 3, Diagnostics = 4, Mine = 5;

    public static UserControl Create(int index, string root = "") => index switch
    {
        Launch => MakeLaunch(root),
        Resources => Make(new ResourcesPage { Root = root }, root, (p, s) => p.Apply(s)),
        Performance => Make(new PerformancePage { Root = root }, root, (p, s) => p.Apply(s)),
        Input => Make(new InputPage { Root = root }, root, (p, s) => p.Apply(s)),
        Diagnostics => Make(new DiagnosticsPage { Root = root }, root, (p, s) => p.Apply(s)),
        _ => Make(new MinePage { Root = root }, root, (p, s) => p.Apply(s)),
    };

    public static UserControl CreateUpdate(string root = "")
    {
        var p = new UpdatePage { Root = root };
        p.Apply(UiSnapshot.Load(root));
        return p;
    }

    private static UserControl Make<T>(T page, string root, System.Action<T, UiSnapshot> apply) where T : UserControl
    {
        var snap = UiSnapshot.Load(root);
        apply(page, snap);
        // TreeBinder 是按视觉树找定稿字面量再替换的，构造期模板还没展开、树是空的 → 命中 0 条，
        // 界面就会停在 XAML 模板值上（诊断页那六行「✗ 游戏目录　阻断」一直不动就是这个原因）。
        // 用同一份快照在 Loaded 后再绑一次：不加一次加载、也不改页面逻辑。
        page.Loaded += (_, _) => apply(page, snap);
        return page;
    }

    private static UserControl MakeLaunch(string root)
    {
        var page = new LaunchPage { Root = root };   // 主按钮真启动要用安装根
        return page;   // 自检由页面自己跑（正常运行时先进「检测中」，取证模式同步出结果）
    }
}
