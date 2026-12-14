using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

public partial class ResourcesPage : UserControl
{
    /// <summary>跳域请求（快捷键方案 → 输入页）。</summary>
    public event Action<NavTarget>? ActionRequestedNav;

    /// <summary>安装根（由 PageFactory 注入），重新扫描要用它跑真体检。</summary>
    public string Root { get; set; } = "";

    public ResourcesPage()
    {
        InitializeComponent();
        // 插拔手柄等设备变化会让外壳重跑体检：本页也订阅，不然停在资源页时看到的还是旧结论
        Loaded += (_, _) => HealthRunner.Completed += OnHealthDone;
        Unloaded += (_, _) => HealthRunner.Completed -= OnHealthDone;
    }

    private void OnHealthDone(UiSnapshot snap, DateTime at)
    {
        if (!IsLoaded) return;
        Apply(snap);
    }

    public void Apply(UiSnapshot s)
    {
        TreeBinder.Replace(this, @"D:\…\data", s.GameDir);
        TreeBinder.Replace(this, "NTFS · 剩余 301 GB", s.DriveInfo);
        TreeBinder.Replace(this, "已识别游戏主程序与数据目录", s.DirState);
        TreeBinder.Replace(this, "还没校验 · 点「重新校验」开始逐文件比对", s.CheckLine);
        TreeBinder.Replace(this, "3 个渠道　　打开 ›", s.ChannelBody);
        TreeBinder.Replace(this, "2 个渠道　　打开 ›", s.ChannelPatch);
        TreeBinder.Replace(this, "必装 1 个渠道　　打开 ›", s.ChannelRuntime);
        ApplyHealth(s);
    }

    /// <summary>体检六行：右侧动作是真 Button；状态词（通过）不是按钮，同位置换成文本。</summary>
    private void ApplyHealth(UiSnapshot s)
    {
        int pass = 0, sug = 0, blk = 0;
        for (int i = 0; i < s.Health.Count && i < 6; i++)
        {
            var h = s.Health[i];
            var key = h.Block ? "B.Block" : h.Warn ? "B.Warn" : "B.Cyan";
            if (h.Block) blk++; else if (h.Warn) sug++; else pass++;
            if (h.Title.StartsWith("显卡驱动")) _gpuTitle = h.Title;
            if (h.Title.StartsWith("分页文件")) _pageTitle = h.Title;

            // 图标与项名也必须跟着数据走：这两列原来写死在 XAML 里，
            // 只有右列在更新，于是出现「✗ 游戏目录　通过」「! 未检测到手柄　通过」这种自相矛盾的行。
            if (FindName("Sym" + i) is TextBlock sym)
            {
                sym.Text = h.Block ? "✗" : h.Warn ? "!" : "✓";
                sym.Foreground = (System.Windows.Media.Brush)FindResource(key);
            }
            if (FindName("Ttl" + i) is TextBlock ttl) ttl.Text = h.Title;

            var right = h.Right == "切换兼容层" ? "查看版本" : h.Right;
            bool isAction = !string.IsNullOrEmpty(right) && right != "通过";
            if (FindName("Act" + i) is Button b)
            {
                if (b.Content is TextBlock inner)
                {
                    inner.Text = right;
                    inner.Foreground = (System.Windows.Media.Brush)FindResource(key);
                }
                else b.Content = right;
                System.Windows.Automation.AutomationProperties.SetName(b, right);
                b.Visibility = isAction ? Visibility.Visible : Visibility.Collapsed;
            }
            if (FindName("Tx" + i) is TextBlock tx)
            {
                tx.Text = right;
                tx.Foreground = (System.Windows.Media.Brush)FindResource(key);
                tx.Visibility = isAction ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        // 汇总条由六行状态统计得出，「启动被阻断」只在真有阻断项时出现
        if (FindName("SumText") is TextBlock sum)
            sum.Text = blk > 0
                ? $"{pass} 项通过 · {sug} 项建议处理 · {blk} 项阻断"
                : $"{pass} 项通过 · {sug} 项建议处理";
        if (FindName("SumRight") is TextBlock sumRight)
        {
            sumRight.Text = blk > 0 ? "启动被阻断" : "不影响启动";
            sumRight.Foreground = (System.Windows.Media.Brush)FindResource(blk > 0 ? "B.Block" : "B.Ink2");
        }
    }

    /// <summary>换目录：目录选择暂不可用，先给回执（不伪造已选目录）。</summary>
    private void OnPickDir(object sender, RoutedEventArgs e)
    {
        HealthActions.PickDir(Window.GetWindow(this), Root, _ => Apply(UiSnapshot.Load(Root)));
    }

    /// <summary>重新扫描：真跑一次本机体检并刷新进度文案，不画假进度。</summary>
    /// <summary>重新扫描：跑一次 manifest 逐文件核对（路径/大小/sha256 抽样），结果写进进度行并可看清单。</summary>
    private void OnRescanFiles(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var r = ManifestCheck.Run(Root);
        string line = r.HasManifest ? r.Message : r.Message;
        TreeBinder.Replace(this, "还没校验 · 点「重新校验」开始逐文件比对", line);
        TreeBinder.Replace(this, "校验进度还没有清单，先点「重新校验」", line);
        TreeBinder.Replace(this, "还没校验 · 点「重新校验」开始逐文件比对", line);
        ApplyHealth(UiSnapshot.Load(Root));
        _lastManifest = r;

        var rows = new System.Collections.Generic.List<(string, string)>
        {
            ("清单文件", r.HasManifest ? "已读取" : "没有"),
            ("文件总数", r.Total.ToString()),
            ("核对通过", r.Ok + " 个"),
            ("不一致", r.Bad + " 个"),
            ("耗时", r.Cost.TotalMilliseconds.ToString("F0") + " ms"),
        };
        var head = ManifestCheck.Head(r);
        ShellDialog.Show(owner, r.Pass ? "逐文件核对通过" : "逐文件核对有差异",
            rows,
            (r.Bad == 0 ? "全部与清单一致。" : head + (r.Bad > 3 ? " 等 " + r.Bad + " 个" : ""))
            + (r.Bad == 0 ? "" : "。不一致不影响启动，但可能缺资源；可以重装这一版补齐。"),
            new (string, Action?, bool)[] { ("我知道了", null, false) });
        ShellStatus.Note("重新扫描：" + r.Message);
    }

    private ManifestCheck.Result? _lastManifest;
    private void OnMissing(object sender, RoutedEventArgs e) => ShellStatus.Note("查看缺失清单：本机还没有校验结果");

    /// <summary>组件与运行库：三行（VC++ / DirectX / WebView2），每行给一个可点的官方下载入口。</summary>
    private void OnComponents(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var list = DiagChecks.Components();
        var rows = list.Select(c => (c.Name, c.Version.Length > 0 ? c.Version + "（" + c.State + "）" : c.State)).ToList();
        if (rows.Count == 0) rows.Add(("组件", "未能读取组件版本，可点「重新检测」再试"));

        var actions = new System.Collections.Generic.List<(string, Action?, bool)>();
        foreach (var c in list.Where(x => !x.Ok).Take(3))
        {
            var url = c.Url;
            actions.Add(("去装 " + c.Name, () =>
            {
                if (!ShellDialog.OpenExternal(url)) ShellStatus.Note("打不开浏览器：可以手动访问 " + url);
            }, actions.Count == 0));
        }
        actions.Add(("我知道了", null, actions.Count == 0));

        ShellDialog.Show(owner, "组件与运行库", rows,
            list.All(c => c.Ok)
                ? "三项都齐了，可以直接启动。"
                : "缺的那项点下面按钮去官网装，装完回这里再点「重新扫描」。",
            actions);
        ShellStatus.Note("组件与运行库：" + string.Join(" / ", list.Select(c => c.State)));
    }

    /// <summary>打开渠道：浮层说明 + 「打开渠道页」；浏览器只在用户点那个按钮时才拉起来。</summary>
    private void OnOpenChannel(object sender, RoutedEventArgs e)
    {
        var id = System.Windows.Automation.AutomationProperties.GetAutomationId(sender as DependencyObject) ?? "";
        var (name, count) = id switch
        {
            "btn-patch" => ("主程序与补丁", "2 个渠道"),
            "btn-runtime" => ("运行库整合", "必装 1 个渠道"),
            _ => ("游戏本体", "3 个渠道"),
        };
        var owner = Window.GetWindow(this);
        var server = AppConfig.Load(Root).Server;
        ShellDialog.Show(owner, "下载渠道 · " + name,
            new (string, string)[] { ("渠道来源", "由服务端下发"), ("当前", count) },
            "本机不托管本体与补丁；渠道列表以服务端最新下发为准，点下面按钮到页面查看。",
            new (string, Action?, bool)[]
            {
                ("打开渠道页", () =>
                {
                    if (!ShellDialog.OpenExternal(server))
                        HealthActions.Blocked(owner, "打开渠道页", "打不开浏览器", "可以手动访问 " + server);
                }, true),
                ("我知道了", null, false),
            });
        ShellStatus.Note("打开渠道：" + name);
    }

    /// <summary>体检行动作：与启动台同一套实现，每个都要有可感知结果。</summary>
    private void OnHealthAction(object sender, RoutedEventArgs e)
    {
        var name = System.Windows.Automation.AutomationProperties.GetName(sender as DependencyObject) ?? "";
        var owner = Window.GetWindow(this);
        switch (name)
        {
            // 运行环境不完整（D-03）：一键优化在启动台，这里切过去并把话说清楚，不做空动作
            case "一键优化":
                ShellStatus.Note("一键优化：已切到启动台，点那里的大按钮开始");
                ActionRequestedNav?.Invoke(NavTarget.Launch);
                break;
            case "换目录": OnPickDir(sender, e); break;
            case "查看版本": HealthActions.ShowVersion(owner, Root); break;
            case "建议更新": HealthActions.ShowDriverUpdate(owner, _gpuTitle); break;
            case "去设置": HealthActions.ShowPagefile(owner, _pageTitle); break;
            case "快捷键方案":
                ShellStatus.Note("快捷键方案：已跳到输入页");
                ActionRequestedNav?.Invoke(NavTarget.Input);
                break;
            default: ShellStatus.Note(name); break;
        }
    }

    private string _gpuTitle = "";
    private string _pageTitle = "";
}
