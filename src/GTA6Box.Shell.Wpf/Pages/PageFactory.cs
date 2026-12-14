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
        apply(page, UiSnapshot.Load(root));
        // TreeBinder 是按视觉树找定稿字面量再替换的，构造期模板还没展开、树是空的 → 命中 0 条，
        // 界面就会停在 XAML 模板值上（诊断页那六行「✗ 游戏目录　阻断」一直不动就是这个原因）。
        // 用同一份快照在 Loaded 后再绑一次：不加一次加载、也不改页面逻辑。
        // 页面会被 MainWindow 按 index 缓存复用，每次重新挂回视觉树都必须读**当时**的快照，
        // 不能闭包捕获首次构造时的旧快照（否则切回来会把旧值盖到刚 Apply 的新值上）。
        page.Loaded += (_, _) => apply(page, UiSnapshot.Load(root));
        return page;
    }

    /// <summary>缓存页重新进入时用最新快照刷新（启动台由自己的体检/时间戳逻辑在 Loaded 里刷新）。</summary>
    public static void Refresh(int index, UserControl page, string root = "")
    {
        if (page is LaunchPage) return;
        var snap = UiSnapshot.Load(root);
        switch (index)
        {
            case Resources when page is ResourcesPage rp: rp.Apply(snap); break;
            case Performance when page is PerformancePage pp: pp.Apply(snap); break;
            case Input when page is InputPage ip: ip.Apply(snap); break;
            case Diagnostics when page is DiagnosticsPage dp: dp.Apply(snap); break;
            case Mine when page is MinePage mp: mp.Apply(snap); break;
        }
    }

    private static UserControl MakeLaunch(string root)
    {
        var page = new LaunchPage { Root = root };   // 主按钮真启动要用安装根
        return page;   // 自检由页面自己跑（正常运行时先进「检测中」，取证模式同步出结果）
    }
}
