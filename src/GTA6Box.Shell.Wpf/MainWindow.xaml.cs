using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Interop;
using GTA6Box.Shell.Wpf.Pages;

namespace GTA6Box.Shell.Wpf;

/// <summary>
/// 壳窗口（第一张卡）。
/// 圆角实现选择：AllowsTransparency=True + Border 裁剪 —— Win10 1909 上这是唯一能拿到真圆角的做法；
/// trade-off 是透明窗口会关掉 WPF 的部分硬件合成路径。定稿评审通过后，正式版应改为
/// Win11 走 DWM 圆角、Win10 走不透明方角（视觉差 10px），把 GPU 路径还回来。
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>rail 导航项。只保留真正上界面的字段：图标 / 无障碍名 / 页面标题 / 一句话说明。</summary>
    private sealed record NavItem(string Glyph, string Label, string Title, string Sub);

    private static readonly NavItem[] Items =
    {
        new("\uE80F", "启动", "启动台", "启动游戏 · 保持最新版本 · 出问题能退回上一版"),
        new("\uE8B7", "资源", "资源", "游戏数据、运行库与渠道导航"),
        new("\uE9D9", "性能", "性能", "按显存给档位与保底参数"),
        new("\uE7FC", "输入", "输入", "键鼠与手柄映射"),
        new("\uE90F", "诊断", "诊断", "环境自检与闪退归类"),
        new("\uE77B", "我的", "我的", "版本、缓存与设置"),
    };

    private const int UpdateIndex = -1;   // 更新页无 rail 入口，从启动台的链接进入

    private readonly NavItem _updatePage =
        new("\uE895", "更新", "更新", "版本下发、排队与断点续传");

    private readonly List<Button> _navButtons = new();
    /// <summary>按 rail index 缓存页面实例：切页不销毁页面，性能页草稿等内存状态不会丢。</summary>
    private readonly Dictionary<int, UserControl> _pages = new();
    private readonly string _root;
    private int _current = 0;

    // ── 热插拔：插上/拔掉手柄要自己刷新，不用等用户手动重新自检 ──
    private HwndSource? _hwnd;
    private System.Windows.Threading.DispatcherTimer? _devDebounce;
    private int _padRefreshCount;
    private int _padRetry;
    private int _padRetryCount;

    /// <summary>门禁：设备变化触发的刷新次数（插拔只算一次，防抖后）。</summary>
    public int PadRefreshCount => _padRefreshCount;

    /// <summary>门禁：驱动没就绪时的补探次数（首探 + 400ms + 1.5s，最多 2 次补探）。</summary>
    public int PadRetryCount => _padRetryCount;

    /// <summary>门禁：安装根（页面私有字段拿不到时用它做快照）。</summary>
    public string RootForTest => _root;

    /// <summary>门禁：模拟一条设备变更消息（真机由系统发，门禁造不出硬件事件）。</summary>
    public void SimulateDeviceChangeForTest(int evt) => SchedulePadRefresh();

    /// <summary>
    /// 授权状态条：S0/S2/S3 出现、S1 隐藏。文案与按钮一律取自 Authorization，
    /// 状态条自己不判状态（四处同源，不许各算一遍）。
    /// </summary>
    private void RefreshAuthBar()
    {
        var state = Authorization.Current;
        if (FindName("AuthBar") is not Border bar) return;
        bar.Visibility = state == AuthState.Active ? Visibility.Collapsed : Visibility.Visible;
        if (state == AuthState.Active) return;

        if (FindName("AuthBarText") is TextBlock t) t.Text = Authorization.BannerText;
        try
        {
            bar.BorderBrush = (Brush)FindResource(state == AuthState.Disabled ? "B.Block" : "B.Warn");
            // 主题里没有 B.WarnSoft / B.BlockSoft（只有 B.Warn / B.Block）：写错资源名会在运行期抛
            // ResourceReferenceKeyNotFoundException —— 门禁崩溃兜底一挂上就把它抓出来了。
            bar.Background = (Brush)FindResource(state == AuthState.Disabled ? "B.Block" : "B.Warn");
        }
        catch { }
        if (FindName("TxtAuthAction") is TextBlock txt)
        {
            txt.Text = state switch
            {
                AuthState.Disabled => "重新激活",
                AuthState.Unknown => "重试",
                _ => "去激活",
            };
            // 按钮内容是个 TextBlock，UIA 名字必须跟着文案一起变：
            // 只设 AutomationId 不设 Name 时它是"无名按钮"（门禁扫到 7 条 FAIL，读屏也读不出来）。
            if (FindName("BtnAuthAction") is Button act)
                System.Windows.Automation.AutomationProperties.SetName(act, txt.Text);
        }
        // 停用/未知态才给「复制本机设备号」，未激活时用不上
        if (FindName("BtnAuthCopy") is Button copy)
            copy.Visibility = state is AuthState.Disabled or AuthState.Unknown ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnAuthBarAction(object sender, RoutedEventArgs e)
    {
        if (Authorization.Current == AuthState.Unknown)
        {
            await Authorization.CheckAsync(_root, force: true);
            RefreshAuthBar();
            ShellStatus.Note("已重新确认授权状态：" + Authorization.BannerText);
            return;
        }
        var dlg = new Pages.ActivationWindow(_root, this);
        dlg.Closed += async (_, _) =>
        {
            if (!dlg.Succeeded) return;
            await Authorization.CheckAsync(_root, force: true);
            RefreshAuthBar();
            ShellStatus.Note("激活成功 · 现在可以启动游戏了");
        };
        dlg.Show();
    }

    private void OnAuthCopyDevice(object sender, RoutedEventArgs e)
    {
        try
        {
            var id = GTA6Box.Client.Core.DeviceIdentity.Load(System.IO.Path.Combine(_root, "data", "device.json"));
            Clipboard.SetText(id.DeviceId);
            ShellStatus.Note("已复制本机设备号，把设备号发给管理员");
        }
        catch { ShellStatus.Note("复制失败，可以在「我的」页查看设备号"); }
    }

    /// <summary>供 --selftest 断言用。</summary>
    public int CurrentIndex => _current;
    public Border? RootSurface => WinRoot;
    public string PageHostType => (PageHost.Content as FrameworkElement)?.GetType().Name ?? "";
    /// <summary>自测用：当前页标题，配合 PageHostType 判断"到底切没切页"。</summary>
    public string PageTitleForTest => PageTitle.Text;

    public MainWindow(string root, double width, double height)
    {
        InitializeComponent();
        _root = root;
        Width = width;
        Height = height;

        // 顶栏版本号与「我的 → 关于」同源，见 AppVersion
        
        TxtRoot.ToolTip = root;   // 完整路径只进 tooltip，不上面
        TxtVer.Text = Pages.AppVersion.Display;   // 版本号唯一来源：csproj 的 Version

        // 手柄热插拔：插上/拔掉后自动刷新（走同一个体检执行器，两页跟着更新）
        SourceInitialized += (_, _) => HookDeviceChange();
        Closed += (_, _) => _devDebounce?.Stop();

        // 授权状态条：与 Authorization 同一份状态，四处（主按钮/状态条/我的块/浮层）同步刷
        Authorization.Changed += _ => Dispatcher.BeginInvoke(new Action(RefreshAuthBar));

        // 启动时清覆盖文件里的脏键（帧率下线前写进去的 env_LARP_FRAME_RATE 会被 play.ps1 原样注入给引擎）
        try
        {
            Pages.OverrideCleanup.Run(_root);   // 清理自带 logs\overrides-cleanup.log
            // 确保 DirectStorage 资产缓存的上限存在（引擎默认 256GB，会把用户磁盘吃光）。
            // 已有值一律不覆盖；只写一条 env_ 键，不碰任何缓存文件。
            Pages.CacheCap.Ensure(_root);        // 自带 logs\cache-cap.log（ASCII）
        }
        catch { }

        // 同套机制：settings.ini 里白名单外的值（display_mode 乱码）归一成合法值。
        // 只在界面挡住没用——引擎读到未知值是忽略，用户设的显示模式等于从来没生效。
        try
        {
            Pages.IniCleanup.Run(_root);        // 归一自带 logs\ini-cleanup.log（全 ASCII）
        }
        catch { }

        // 门禁模式（GTA6BOX_UITEST）一律不联网：授权、更新、版本检查全跳过。
        // 之前这条 Loaded 会去打真实 /api/entitlement，接口不通时门禁就挂在超时上，
        // 报告一行都写不出来；判据还没跑，构建就先被判死了。
        var _uiTestMode = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GTA6BOX_UITEST"));
        Loaded += async (_, _) =>
        {
            if (!_uiTestMode) await Authorization.CheckAsync(_root);
            RefreshAuthBar();
        };

        // 点击回执：底部运行轨道右端显示最近一次动作
        Pages.ShellStatus.Changed += a => { if (FindName("TxtAction") is TextBlock t) t.Text = "最近动作：" + a; };

        // ── 交互自测：GTA6BOX_UITEST=<文件> 时跑数据链路 + 逐按钮断言后退出（退出码=失败数）──
        // 必须等页面与按钮都进可视化树才跑，所以挂在 Loaded 上，不在构造期同步执行。
        var utFile = Environment.GetEnvironmentVariable("GTA6BOX_UITEST");
        // **两套自测不许同时跑**：`--selftest` 已经在 App 层跑一份（App.RunSelfTest），
        // 这时若 GTA6BOX_UITEST 也有值，这里会再跑一份，两套互相切页 → 导航断言乱跳
        // （实测 CurrentIndex 出现 0/5/1 三种值，还被当成"导航坏了"上报）。
        // 另外值必须是像个路径的字符串：有人把它设成 "1" 时，报告会被写到当前目录一个叫 `1` 的文件里。
        var selftestMode = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GTA6BOX_SELFTEST_MODE"));
        bool utIsPath = !string.IsNullOrWhiteSpace(utFile) &&
                        (utFile!.Contains('\\') || utFile.Contains('/') || utFile.Contains(".txt"));
        if (!string.IsNullOrWhiteSpace(utFile) && !selftestMode && !utIsPath)
        {
            App.Probe("[gate] utFile_not_path=" + utFile + " skip_ui_selftest");
            utFile = null;
        }
        if (selftestMode && !string.IsNullOrWhiteSpace(utFile))
        {
            App.Probe("[gate] selftest_mode=1 skip_ui_selftest");
            utFile = null;
        }
        if (!string.IsNullOrWhiteSpace(utFile))
        {
            BuildNav();
            BuildGlow();
            Select(0);
            Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                int fails = 1;
                try
                {
                    UpdateLayout();
                    fails = Pages.SelfTest.Run(utFile, this);
                    Pages.SelfTest.Drain(this);   // 关窗前把排队中的点击跑完
                }
                catch { }
                Application.Current.Shutdown(fails == 0 ? 0 : fails);
            }), System.Windows.Threading.DispatcherPriority.ContextIdle);
            return;
        }
        BuildNav();
        BuildGlow();
        Select(0);
        if (int.TryParse(Environment.GetEnvironmentVariable("GTA6BOX_UI_PAGE"), out var pg))
        {
            if (pg >= 0 && pg < Items.Length) Select(pg); else if (pg < 0) ShowUpdate();
        }

        // ── 进程内截图：GTA6BOX_SNAP=<目录> 时用 RenderTargetBitmap 出图后退出（AllowsTransparency 下 PrintWindow 抓不到）──
        var snapDir = Environment.GetEnvironmentVariable("GTA6BOX_SNAP");
        if (!string.IsNullOrWhiteSpace(snapDir))
        {
            Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateLayout();
                try
                {
                    double dpi = 96;
                    if (double.TryParse(Environment.GetEnvironmentVariable("GTA6BOX_SNAP_DPI"), out var dd) && dd > 0) dpi = dd;
                    int w = (int)Math.Round(ActualWidth), h = (int)Math.Round(ActualHeight);
                    var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Round(w * dpi / 96.0), (int)Math.Round(h * dpi / 96.0), dpi, dpi, System.Windows.Media.PixelFormats.Pbgra32);
                    rtb.Render(this);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                    System.IO.Directory.CreateDirectory(snapDir);
                    var path = System.IO.Path.Combine(snapDir, (dpi > 96 ? $"dpi-{(int)dpi}-{PageTitle.Text}.png" : $"wpf2-{w}x{h}-{PageTitle.Text}.png"));
                    using var fs = System.IO.File.Create(path);
                    enc.Save(fs);
                }
                catch { }
                Application.Current.Shutdown();
            }), System.Windows.Threading.DispatcherPriority.ContextIdle);
        }
        // ── 取证插桩：GTA6BOX_PROBE=<文件> 时算出 doc / clip 两个计数后退出 ──
        var probeFile = Environment.GetEnvironmentVariable("GTA6BOX_PROBE");
        if (!string.IsNullOrWhiteSpace(probeFile))
        {
            Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateLayout();
                var (doc, clip) = Measure();
                try
                {
                    System.IO.File.WriteAllText(probeFile,
                        $"page={PageTitle.Text} size={ActualWidth:F0}x{ActualHeight:F0} doc={doc} clip={clip} rows={CountVisibleRows()} expect={ExpectedRows()} tableH={Pages.PerformancePage.LastTableHeight:F0} rowH={Pages.PerformancePage.LastRowHeight:F0} detail={_clipInfo} assert={AssertBottomNoOverflow(this).detail} btn={AuditButtons().total}/{AuditButtons().invokable}/{AuditButtons().enabled}/unnamed{AuditButtons().unnamed} fake={FindFakeButtons().Count} linkPass={AssertBottomNoOverflow(this).pass} tabs={TabButtons.Children.OfType<Button>().Count(x => x.IsEnabled)}/{TabButtons.Children.OfType<Button>().Count(x => !x.IsEnabled)} igap={MeasureMaxGap().maxGap:F0}@{MeasureMaxGap().where} launchBtn={Pages.LaunchPage.Last?.LaunchButtonEnabled} launch={Pages.LaunchPage.Last?.CurrentLaunchState} compat=「{Pages.LaunchPage.Last?.CompatText}」 tabtag=「{TabStatus.Text}」 mineTag=「{Pages.MinePage.Last?.CompatText}」 buildTag=「{Pages.MinePage.Last?.BuildText}」 buildRow={Pages.MinePage.Last?.BuildRowVisible} tagSrc={Pages.RuntimeTag.Load(_root).Source} autocheck={Pages.LaunchPage.Last?.AutoCheckEvidence}");
                }
                catch { }
                Application.Current.Shutdown();
            }), System.Windows.Threading.DispatcherPriority.ContextIdle);
        }
        Loaded += (_, _) => LayoutGlow();
        SizeChanged += (_, _) => LayoutGlow();
    }

    // ── 导航 ────────────────────────────────────────────────────
    private void BuildNav()
    {
        for (int i = 0; i < Items.Length; i++)
        {
            var btn = MakeNavButton(Items[i], i);
            if (i == Items.Length - 1) NavBottom.Children.Add(btn);  // 「我的」用 spacer 推底
            else NavTop.Children.Add(btn);
            _navButtons.Add(btn);
        }
    }

    private Button MakeNavButton(NavItem item, int index)
    {
        var glyph = new TextBlock
        {
            Text = item.Glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 16,
            Foreground = (Brush)FindResource("B.Ink"),   // 图标不变灰（定稿口径）
        };

        var b = new Button
        {
            Style = (Style)FindResource("NavButton"),
            Content = glyph,
            ToolTip = item.Label,
        };
        // UIA 自测靠这两个属性定位（nav-0 … nav-5）
        System.Windows.Automation.AutomationProperties.SetAutomationId(b, "nav-" + index);
        System.Windows.Automation.AutomationProperties.SetName(b, item.Label);

        int idx = index;
        b.Click += (_, _) => Select(idx);
        b.MouseEnter += (_, _) => { if (idx != _current) b.Background = (Brush)FindResource("B.CardHover"); };
        b.MouseLeave += (_, _) => ApplyNavVisual();
        return b;
    }

    /// <summary>doc = 出现滚动条的容器数；clip = 子元素实际尺寸超出布局槽（被裁）的元素数。</summary>
    /// <summary>参数表可见行数：只统计表的行容器（Grid.Row 1..7）里高度>8 的子项。</summary>
    private int CountVisibleRows()
    {
        // 只有性能页有参数表判据；其它页的表格（如输入页键位表）不该被当成参数表统计
        if (PageTitle.Text != "性能") return 0;
        var table = FindTable();
        if (table is null) return 0;
        var seen = new System.Collections.Generic.HashSet<int>();
        foreach (var child in table.Children)
        {
            if (child is not FrameworkElement fe) continue;
            int r = System.Windows.Controls.Grid.GetRow(fe);
            if (r < 1) continue;
            if (fe.ActualHeight > 8) seen.Add(r);
        }
        return seen.Count;
    }

    /// <summary>
    /// 参数表的期望行数 = 表格实际的数据行数（Row 0 是表头）。
    /// 原来硬编码 7，删掉「帧率上限」整行后实际变 6，硬编码就会一直判 FAIL。
    /// </summary>
    private int ExpectedRows()
    {
        if (PageTitle.Text != "性能") return 0;
        var table = FindTable();
        return table is Grid g ? Math.Max(0, g.RowDefinitions.Count - 1) : 0;
    }

    private Panel? FindTable()
    {
        Panel? found = null;
        void Walk(DependencyObject d)
        {
            if (found is not null) return;
            if (d is Grid g && g.RowDefinitions.Count >= 7 && g.ColumnDefinitions.Count == 3) { found = g; return; }
            int c = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < c; i++) Walk(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
        }
        Walk(this);
        return found;
    }
    /// <summary>定向断言：点名到元素——左卡底部链接行（运行任务/着色器/自检）底边不得越过卡片内容区底边。</summary>
    public static (bool pass, string detail, double childBottom, double contentBottom) AssertBottomNoOverflow(DependencyObject root)
    {
        FrameworkElement? links = null;
        void Walk(DependencyObject d)
        {
            if (links is not null) return;
            if (d is TextBlock tb && tb.Text == "运行任务")
            {
                links = FindAncestor<StackPanel>(tb);
                return;
            }
            int c = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < c; i++) Walk(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
        }
        Walk(root);
        if (links is null) return (false, "没找到链接行", 0, 0);
        var card = FindAncestor<Border>(links);
        if (card is null) return (false, "没找到卡片", 0, 0);
        var win = Window.GetWindow(card)!;
        double childBottom = links.TranslatePoint(new Point(0, links.ActualHeight), win).Y;
        double contentBottom = card.TranslatePoint(new Point(0, card.ActualHeight - card.Padding.Bottom), win).Y;
        bool pass = childBottom <= contentBottom + 1;
        return (pass, $"linksBottom={childBottom:F0} cardContentBottom={contentBottom:F0}", childBottom, contentBottom);
    }

    private static T? FindAncestor<T>(DependencyObject d) where T : DependencyObject
    {
        var cur = d;
        while (cur is not null)
        {
            if (cur is T t) return t;
            cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
        }
        return null;
    }
    /// <summary>一个按钮的盘点结果（UIA 口径：类型来自 ButtonBase，不是"看着像"）。Ref 是那次遍历拿到的实例。</summary>
    public sealed record BtnInfo(string Name, string Id, string Type, bool Enabled, bool Invokable,
        System.Windows.Controls.Primitives.ButtonBase Ref);

    /// <summary>逐按钮盘点：按可视化树顺序列出所有 ButtonBase 的 UIA 事实。</summary>
    public List<BtnInfo> AuditButtonList()
    {
        var list = new List<BtnInfo>();
        void Walk(DependencyObject d)
        {
            // 只统计真正参与 UIA 的按钮：折叠/隐藏的不在自动化树里，不该算进来
            if (d is System.Windows.Controls.Primitives.ButtonBase b
                && b.Visibility == Visibility.Visible && b.IsVisible)
            {
                string name = System.Windows.Automation.AutomationProperties.GetName(b) ?? "";
                string id = System.Windows.Automation.AutomationProperties.GetAutomationId(b) ?? "";
                bool invokable = false;
                try
                {
                    System.Windows.Automation.Peers.AutomationPeer peer =
                        System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(b);
                    peer ??= new System.Windows.Automation.Peers.ButtonAutomationPeer(
                        b as System.Windows.Controls.Button ?? new System.Windows.Controls.Button());
                    invokable = peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke) is not null;
                }
                catch { }
                list.Add(new BtnInfo(name, id, b.GetType().Name, b.IsEnabled, invokable, b));
            }
            int c = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < c; i++) Walk(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
        }
        Walk(this);
        return list;
    }

    private (int total, int invokable, int enabled, int unnamed) AuditButtons()
    {
        var l = AuditButtonList();
        return (l.Count, l.Count(b => b.Invokable), l.Count(b => b.Enabled), l.Count(b => string.IsNullOrEmpty(b.Name)));
    }

    /// <summary>假按钮：挂了手型光标却不是 ButtonBase 的元素（画出来的按钮）。必须为 0。</summary>
    public List<string> FindFakeButtons()
    {
        var hits = new List<string>();
        void Walk(DependencyObject d)
        {
            if (d is FrameworkElement fe
                && fe is not System.Windows.Controls.Primitives.ButtonBase
                && fe.IsHitTestVisible
                && fe.Visibility == Visibility.Visible
                && fe.Cursor == Cursors.Hand)
            {
                var txt = (fe as TextBlock)?.Text ?? (fe as ContentControl)?.Content?.ToString() ?? "";
                hits.Add(fe.GetType().Name + (txt.Length > 0 ? ":" + txt : "") + "@" + fe.Name);
            }
            int c = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < c; i++) Walk(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
        }
        Walk(this);
        return hits;
    }

    /// <summary>自测用：切页（-1 = 更新页）。</summary>
    public void SelectPageForTest(int index)
    {
        if (index < 0) ShowUpdate(); else Select(index);
        UpdateLayout();
    }

    /// <summary>页面内最长连续空白：可见叶子元素按纵向排开，量相邻两块之间的最大空隙（px）。</summary>
    public (double maxGap, string where) MeasureMaxGap()
    {
        var items = new List<(double top, double bottom, double left, double right, string name)>();
        if (PageHost.Content is not DependencyObject host) return (0, "");

        void Add(FrameworkElement fe, string label)
        {
            try
            {
                var top = fe.TranslatePoint(new Point(0, 0), this).Y;
                var left = fe.TranslatePoint(new Point(0, 0), this).X;
                items.Add((top, top + fe.ActualHeight, left, left + fe.ActualWidth, label));
            }
            catch { }
        }

        void Walk(DependencyObject d)
        {
            if (d is System.Windows.Controls.Primitives.ButtonBase b)
            {
                if (b.Visibility == Visibility.Visible && b.IsVisible) Add(b, "按钮");
                return;   // 按钮内部的文字不重复计入
            }
            if (d is TextBlock tb)
            {
                if (tb.Visibility == Visibility.Visible && tb.IsVisible && !string.IsNullOrWhiteSpace(tb.Text))
                    Add(tb, tb.Text.Length > 10 ? tb.Text.Substring(0, 10) : tb.Text);
                return;
            }
            int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n; i++) Walk(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
        }
        Walk(host);
        if (items.Count < 2) return (0, "");

        // 分栏量：整页混排会被另一栏的元素"填"掉空隙，看起来比实际更满。
        // 按元素中心在中线左右分两组，各量一次最大空隙，取更保守（更大）的那个。
        double mid = ActualWidth / 2;
        double max = 0; string where = "";
        foreach (var side in new[] { 0, 1 })
        {
            var group = items
                .Where(t => ((t.left + t.right) / 2 < mid) == (side == 0))
                .OrderBy(t => t.top).ToList();
            for (int i = 1; i < group.Count; i++)
            {
                double gap = group[i].top - group[i - 1].bottom;
                if (gap > max) { max = gap; where = group[i - 1].name + " → " + group[i].name; }
            }
        }

        // 卡内底部空白：卡片最后一个元素到底边的距离（ui 判的"右卡下半全空"就是这一类，
        // 元素与元素之间的间隙量不到它）
        void WalkCards(DependencyObject d)
        {
            if (d is Border bd && bd.ActualHeight > 40)
            {
                double lastBottom = double.MinValue; string lastLabel = "";
                string cardName = "";
                void Inner(DependencyObject x)
                {
                    // 不深入嵌套卡片：否则会把隔壁卡片的内容算进这张卡的底部空白
                    if (x is Border) return;
                    if (x is System.Windows.Controls.Primitives.ButtonBase bo)
                    {
                        if (bo.IsVisible)
                        {
                            var t = bo.TranslatePoint(new Point(0, 0), this).Y;
                            var bb = t + bo.ActualHeight;
                            if (bb > lastBottom) { lastBottom = bb; lastLabel = "按钮"; }
                        }
                        return;
                    }
                    if (x is TextBlock tb2 && !string.IsNullOrWhiteSpace(tb2.Text))
                    {
                        if (cardName.Length == 0) cardName = tb2.Text.Length > 8 ? tb2.Text.Substring(0, 8) : tb2.Text;
                        var t = tb2.TranslatePoint(new Point(0, 0), this).Y;
                        var bb = t + tb2.ActualHeight;
                        if (bb > lastBottom) { lastBottom = bb; lastLabel = tb2.Text.Length > 8 ? tb2.Text.Substring(0, 8) : tb2.Text; }
                        return;
                    }
                    int n2 = System.Windows.Media.VisualTreeHelper.GetChildrenCount(x);
                    for (int i = 0; i < n2; i++) Inner(System.Windows.Media.VisualTreeHelper.GetChild(x, i));
                }
                if (bd.Child is not null) Inner(bd.Child);
                if (lastBottom > double.MinValue)
                {
                    var contentBottom = bd.TranslatePoint(new Point(0, bd.ActualHeight - bd.Padding.Bottom), this).Y;
                    double gap = contentBottom - lastBottom;
                    if (gap > max) { max = gap; where = $"卡[{cardName}]底部空：{lastLabel} 之后"; }
                }
            }
            int n3 = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n3; i++) WalkCards(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
        }
        WalkCards(host);
        return (max, where);
    }

    private string _clipInfo = "";

    private (int doc, int clip) Measure()
    {
        int doc = 0, clip = 0, clip2 = 0, clip3 = 0;
        var all = new List<DependencyObject>();
        void Walk(DependencyObject d)
        {
            all.Add(d);
            int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n; i++) Walk(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
        }
        Walk(this);

        foreach (var d in all)
        {
            if (d is ScrollViewer sv &&
                (sv.ComputedVerticalScrollBarVisibility == Visibility.Visible || sv.ScrollableHeight > 0.5)) doc++;

            if (d is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0 && fe.IsHitTestVisible)
            {
                var slot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(fe);
                // 判据2：子元素底边越过父容器底边（画到卡片外/被卡底裁掉）
                if (fe.Parent is FrameworkElement pe && pe.ActualHeight > 0)
                {
                    try
                    {
                        var pBottom = pe.TranslatePoint(new Point(0, pe.ActualHeight), this).Y;
                        var cBottom = fe.TranslatePoint(new Point(0, fe.ActualHeight), this).Y;
                        if (cBottom > pBottom + 1) { clip2++; _clipInfo += "OUT:" + fe.GetType().Name + "@" + cBottom.ToString("F0") + ">" + pBottom.ToString("F0") + "; "; }
                    }
                    catch { }
                }
                // 判据3：底边越过父 Border 内容区（扣掉 Padding）
                if (fe.Parent is Border pb && pb.ActualHeight > 0)
                {
                    try
                    {
                        var limit = pb.TranslatePoint(new Point(0, pb.ActualHeight - pb.Padding.Bottom), this).Y;
                        var cBottom = fe.TranslatePoint(new Point(0, fe.ActualHeight), this).Y;
                        if (cBottom > limit + 1) { clip3++; }
                    }
                    catch { }
                }
                if (fe.ActualWidth > slot.Width + 1 || fe.ActualHeight > slot.Height + 1) { clip++; _clipInfo += fe.GetType().Name + ":" + fe.ActualWidth.ToString("F0") + "x" + fe.ActualHeight.ToString("F0") + ">slot " + slot.Width.ToString("F0") + "x" + slot.Height.ToString("F0") + "; "; }
            }
        }

        // 内容是否超出窗口客户区（最外层裁切判据）
        if (Content is FrameworkElement root && (root.ActualWidth > ActualWidth + 1 || root.ActualHeight > ActualHeight + 1)) clip++;
        return (doc, clip + clip2 + clip3);
    }
    private readonly List<Button> _tabButtons = new();
    private int _tabIndex;

    /// <summary>页签行：每个域各自的页签（定稿：顶栏下方一行，右端启动器状态）。页签是真 Button。</summary>
    private void BuildTabStrip(int index)
    {
        TabButtons.Children.Clear();
        _tabButtons.Clear();
        _tabIndex = 0;
        var tabs = SubPages(index);

        // 页签行常驻不隐藏（右端是唯一常驻显示运行环境包/兼容层版本的位置）；
        // 未开放的子页按产品裁定：置灰禁用、排在可用项之后、不可点不可 Tab 聚焦、名字带「（待开放）」
        for (int i = 0; i < tabs.Length; i++)
        {
            int k = i;
            var b = new Button
            {
                Style = (Style)FindResource("Btn.Tab"),
                Content = tabs[i].Name,
                IsEnabled = tabs[i].Enabled,
                Focusable = tabs[i].Enabled,
            };
            // 未实现的功能不占导航位（产品裁定），所以这里不会再出现禁用页签的标注后缀
            System.Windows.Automation.AutomationProperties.SetName(b, tabs[i].Name);
            System.Windows.Automation.AutomationProperties.SetAutomationId(b, "tab-" + i);
            if (tabs[i].Enabled) b.Click += (_, _) => SelectTab(k);
            _tabButtons.Add(b);
            TabButtons.Children.Add(b);
        }
        ApplyTabVisual();
        BuildEnvTag();
    }

    /// <summary>域内子页 + 是否已开放。未开放项只置灰不删除（功能上线时只把 Enabled 翻过来，布局不变）。</summary>
    private static (string Name, bool Enabled)[] SubPages(int index) => index switch
    {
        // 未做的功能不占导航位（产品裁定）：存档/跑分记录/玩家互助 收进「我的 → 即将上线」
        0 => new[] { ("启动台", true) },
        1 => new[] { ("资源", true) },
        2 => new[] { ("参数", true) },
        3 => new[] { ("键鼠与手柄", true) },
        4 => new[] { ("诊断", true) },
        _ => new[] { ("关于与更新", true) },
    };

    /// <summary>
    /// 页签行右端常驻状态：运行环境包 + 运行环境名与版本。
    /// 与左卡、我的页同源——都走 RuntimeTag（runtime.json），不各算一遍。
    /// </summary>
    private void BuildEnvTag()
    {
        string pack = "版本未知";
        try
        {
            var v = new GTA6Box.Core.AppPaths(_root).ReadCurrent();
            if (!string.IsNullOrWhiteSpace(v)) pack = v!;
        }
        catch { }
        var tag = Pages.RuntimeTag.Load(_root);
        if (FindName("TabStatus") is TextBlock st) st.Text = $"运行环境包 {pack}　·　运行环境 {tag.Display}";
    }

    private void SelectTab(int i)
    {
        if (i < 0 || i >= _tabButtons.Count) return;
        _tabIndex = i;
        ApplyTabVisual();
        Pages.ShellStatus.Note("切页签：" + System.Windows.Automation.AutomationProperties.GetName(_tabButtons[i]));
    }

    private void ApplyTabVisual()
    {
        for (int i = 0; i < _tabButtons.Count; i++)
        {
            bool on = i == _tabIndex;
            _tabButtons[i].Foreground = (Brush)FindResource(on ? "B.Pink" : "B.Ink3");
            _tabButtons[i].FontSize = (double)FindResource(on ? "FS.Body" : "FS.Small");
        }
    }
    private void ApplyNavVisual()
    {
        for (int i = 0; i < _navButtons.Count; i++)
        {
            var b = _navButtons[i];
            bool on = i == _current;
            b.Background = on ? (Brush)FindResource("G.Logo") : (Brush)FindResource("B.Card");
            b.BorderThickness = on ? new Thickness(0) : new Thickness(1);
            b.BorderBrush = (Brush)FindResource("B.Stroke");
        }
    }

    /// <summary>监听 WM_DEVICECHANGE：手柄插上/拔掉要自己刷新，不用等用户手动重新自检。</summary>
    private void HookDeviceChange()
    {
        try
        {
            _hwnd = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _hwnd?.AddHook(OnWndMessage);
        }
        catch { /* 没有 HWND 就不监听，功能降级但不崩 */ }
    }

    private IntPtr OnWndMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_DEVICECHANGE = 0x0219;
        const int DBT_DEVNODES_CHANGED = 0x0007;      // 主信号：设备树任何增删都发，最可靠
        const int DBT_DEVICEARRIVAL = 0x8000;         // 辅助：能早一点触发
        const int DBT_DEVICEREMOVECOMPLETE = 0x8004;  // 辅助：拔掉时清状态
        if (msg == WM_DEVICECHANGE)
        {
            var evt = wParam.ToInt32();
            // 不订阅 DBT_DEVICEQUERYREMOVE(0x8001)：处理慢会阻塞设备移除
            if (evt == DBT_DEVNODES_CHANGED || evt == DBT_DEVICEARRIVAL || evt == DBT_DEVICEREMOVECOMPLETE)
                SchedulePadRefresh();
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 一次插拔复合设备会连发 3–5 条消息，400ms 去抖合并成一轮刷新（规格 §5：300–500ms）。
    /// </summary>
    private void SchedulePadRefresh()
    {
        if (_devDebounce is null)
        {
            _devDebounce = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(400),
            };
            _devDebounce.Tick += PadDebounceTick;
        }
        _devDebounce.Stop();
        _devDebounce.Start();
    }

    private void PadDebounceTick(object? sender, EventArgs e)
    {
        _devDebounce!.Stop();
        _padRefreshCount++;      // 一轮插拔只算一次（连发 5 条也是 1 次）
        _padRetry = 0;
        RunPadProbeRound();
    }

    /// <summary>
    /// 消息常早于驱动就绪（刚插上 XInput 还返回「未连接」），所以补探：
    /// 首探 → 400ms → 1.5s，三次封顶（规格 §5 坑 2）。
    /// </summary>
    private void RunPadProbeRound()
    {
        Pages.ShellStatus.Note("设备有变化，正在刷新手柄状态…");
        var task = Pages.HealthRunner.RunAsync(_root, sync: false);
        _ = task.ContinueWith(t =>
        {
            bool found = t.IsCompletedSuccessfully && t.Result.Pad.Connected;
            if (found || _padRetry >= 2 || !IsLoaded) return;
            int delay = _padRetry == 0 ? 400 : 1500;
            _padRetry++;
            _padRetryCount++;
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delay) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (IsLoaded) RunPadProbeRound();
            };
            timer.Start();
        }, System.Threading.Tasks.TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Select(int index)
    {
        if (index == UpdateIndex) return;
        _current = index;
        ApplyNavVisual();

        var item = Items[index];
        BuildTabStrip(index);
        PageTitle.Text = item.Title;
        PageSub.Text = item.Sub;
        if (!_pages.TryGetValue(index, out var page))
        {
            page = Pages.PageFactory.Create(index, _root);
            _pages[index] = page;
            HookNav(page);
        }
        else
        {
            // 复用旧实例，但数据按最新快照重新 Apply；草稿/编辑状态留在页面自己的 ParamEditor 里。
            Pages.PageFactory.Refresh(index, page, _root);
        }
        PageHost.Content = page;
    }

    /// <summary>把页面里的「跳域」请求接回外壳——之前没人订阅，点了只会写回执不跳页。</summary>
    private void HookNav(UserControl page)
    {
        // NavTarget 的枚举顺序与 Items 索引对齐：Launch0 / Resource1 / Performance2 / Input3 / Diagnose4
        if (page is Pages.LaunchPage lp) lp.ActionRequestedNav += t => Select((int)t);
        if (page is Pages.InputPage ip) ip.ActionRequestedNav += t => Select((int)t);
        if (page is Pages.ResourcesPage rp) rp.ActionRequestedNav += t => Select((int)t);
    }

    private void ShowUpdate()
    {
        BuildTabStrip(5);
        PageTitle.Text = _updatePage.Title;
        PageSub.Text = _updatePage.Sub;
        PageHost.Content = Pages.PageFactory.CreateUpdate(_root);
    }

    // ── 背景三层径向流光 ────────────────────────────────────────
    private void BuildGlow()
    {
        AddGlow(0.18, 0.06, 760, 540, Color.FromArgb(87, 255, 45, 149));   // 粉
        AddGlow(0.86, 0.94, 700, 500, Color.FromArgb(82, 186, 58, 152));   // 洋红
        AddGlow(0.58, 0.46, 920, 620, Color.FromArgb(56, 134, 44, 178));   // 紫
    }

    private void AddGlow(double cx, double cy, double w, double h, Color c)
    {
        var brush = new RadialGradientBrush(new GradientStopCollection
        {
            new GradientStop(c, 0),
            new GradientStop(Color.FromArgb((byte)(c.A * 0.55), c.R, c.G, c.B), 0.45),
            new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1),
        })
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };

        var e = new Ellipse
        {
            Width = w,
            Height = h,
            Fill = brush,
            IsHitTestVisible = false,
            Tag = new Point(cx, cy),
        };
        GlowLayer.Children.Add(e);
    }

    private void LayoutGlow()
    {
        double W = GlowLayer.ActualWidth, H = GlowLayer.ActualHeight;
        if (W <= 0 || H <= 0) return;

        foreach (var child in GlowLayer.Children)
        {
            if (child is not Ellipse e || e.Tag is not Point p) continue;
            Canvas.SetLeft(e, W * p.X - e.Width / 2);
            Canvas.SetTop(e, H * p.Y - e.Height / 2);
        }

        GlowScale.CenterX = W / 2;
        GlowScale.CenterY = H / 2;

        if (SystemParameters.ClientAreaAnimation) StartDrift(W, H);
    }

    /// <summary>42s 一个完整来回（前 21s 去、后 21s 回），缩放 1→1.05 + 位移，缓入缓出。</summary>
    private void StartDrift(double W, double H)
    {
        var dur = TimeSpan.FromSeconds(21);
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseInOut };
        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };

        void AddAbs(DependencyObject target, DependencyProperty prop, double from, double to)
        {
            var a = new DoubleAnimation(from, to, dur) { EasingFunction = ease, AutoReverse = true };
            Storyboard.SetTarget(a, target);
            Storyboard.SetTargetProperty(a, new PropertyPath(prop));
            sb.Children.Add(a);
        }

        AddAbs(GlowScale, ScaleTransform.ScaleXProperty, 1, 1.05);
        AddAbs(GlowScale, ScaleTransform.ScaleYProperty, 1, 1.05);
        AddAbs(GlowShift, TranslateTransform.XProperty, 0, -0.018 * W);
        AddAbs(GlowShift, TranslateTransform.YProperty, 0, 0.014 * H);

        sb.Begin(this, true);
    }

    // ── 窗口行为 ────────────────────────────────────────────────
    /// <summary>
    /// 只有顶栏能拖窗。原实现挂在根 Border 上——任意一次左键按下都会调 DragMove，
    /// 而 DragMove 会进入模态拖动循环并捕获鼠标，rail 的 MouseLeftButtonUp 永远等不到，
    /// 表现就是"整窗点不动"。这是老板实测那个 bug 的根因。
    /// </summary>
    private void OnTitleBarDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        if (e.ClickCount == 2) return;                                  // 固定尺寸，双击不最大化
        if (e.OriginalSource is DependencyObject src &&
            FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(src) is not null) return;
        try { DragMove(); } catch (InvalidOperationException) { /* 松手过快会抛，忽略 */ }
    }


    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    /// <summary>托盘「检查更新」用：切到更新页（不另起网络逻辑）。</summary>
    public void ShowUpdatePage() => ShowUpdate();

    /// <summary>
    /// 关窗 = **收进托盘**，与旧壳（TrayContext 托盘常驻）保持一致。
    /// 不弹"草稿没写入"的三选：草稿本来就只在内存里，收进托盘不会丢，弹窗反而多一层概念。
    /// 真正结束进程只走托盘「退出」——否则关掉就再也打不开。
    /// 门禁与截图模式也走这条（它们各自有显式 Shutdown，不靠点 X 退出），
    /// 所以 `[UI] 关窗后能在托盘恢复主界面` 测的就是用户按的那条真路径。
    /// </summary>
    private void OnClose(object sender, RoutedEventArgs e) => HideToTray();

    /// <summary>收进托盘：隐藏窗口，后台与游戏进程继续跑。</summary>
    public void HideToTray()
    {
        Hide();
        Pages.ShellStatus.Note("已收进托盘 · 再点托盘图标就能打开");
    }
}
