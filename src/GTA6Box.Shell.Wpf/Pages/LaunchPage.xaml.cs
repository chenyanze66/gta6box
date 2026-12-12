using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GTA6Box.Client.Core;
using GTA6Box.Runtime;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>就地动作的目标域（最小可用：只跳页，不做安装）。</summary>
public enum NavTarget { Launch, Resource, Performance, Input, Diagnose }

public partial class LaunchPage : UserControl
{
    /// <summary>体检项动作请求：由外壳接走并切域。</summary>
    public event Action<NavTarget>? ActionRequestedNav;

    /// <summary>安装根（由 PageFactory 注入），主按钮真启动与自检要用它建 RuntimeHost。</summary>
    public string Root { get; set; } = "";

    /// <summary>最近一个实例：取证模式（probe/snap/selftest）要等自动自检落地再测量。</summary>
    public static LaunchPage? Last { get; private set; }

    private readonly LaunchRunner _runner = new();
    private bool _blocked;

    private DateTime _enterTime, _doneTime;
    private bool _running;
    /// <summary>自动自检是否已经出结果（体检行不再是「检测中」）。</summary>
    public bool AutoCheckDone { get; private set; }
    /// <summary>供门禁断言：阻断态必须是 false。</summary>
    public bool LaunchButtonEnabled => FindName("BtnLaunch") is Button b && b.IsEnabled;
    /// <summary>启动状态（Idle/Starting/Running/Exited/Failed）。</summary>
    public LaunchState CurrentLaunchState => _runner.State;
    /// <summary>左卡「兼容层」显示串（门禁与页签右端、我的页比对同源）。</summary>
    public string CompatText => VtCompat.Text;
    /// <summary>取证用：进场时间 / 完成时间 / 耗时。</summary>
    public string AutoCheckEvidence =>
        $"enter={_enterTime:HH:mm:ss.fff} done={(_doneTime == default ? "—" : _doneTime.ToString("HH:mm:ss.fff"))} cost={(AutoCheckDone ? (_doneTime - _enterTime).TotalMilliseconds.ToString("F0") : "—")}ms";

    /// <summary>门禁：体检面板上**真正显示出来**的六行（符号 / 项名 / 右侧词），用来和别处对同源。</summary>
    public IReadOnlyList<(string Sym, string Title, string Right)> HealthRowsShown
    {
        get
        {
            var list = new List<(string, string, string)>();
            if (FindName("HealthPanel") is not Panel panel) return list;
            foreach (var row in panel.Children.OfType<Grid>())
            {
                if (row.Children.Count < 4) continue;
                var sym = (row.Children[0] as TextBlock)?.Text ?? "";
                var title = (row.Children[1] as TextBlock)?.Text ?? "";
                string right = "";
                if (row.Children[2] is Button ab && ab.Visibility == Visibility.Visible)
                    right = (ab.Content as TextBlock)?.Text ?? ab.Content?.ToString() ?? "";
                else if (row.Children[3] is TextBlock rt && rt.Visibility == Visibility.Visible)
                    right = rt.Text;
                list.Add((sym, title, right));
            }
            return list;
        }
    }

    /// <summary>取证模式：截图/自测/判据需要确定的结果，自检同步跑完再出画面。</summary>
    private static bool Deterministic =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GTA6BOX_PROBE")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GTA6BOX_SNAP")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GTA6BOX_UITEST"));

    public LaunchPage()
    {
        InitializeComponent();
        Last = this;
        _runner.Changed += () => Dispatcher.BeginInvoke(new Action(RefreshLaunchUi));
        SizeChanged += (_, _) => ApplyNarrow();
        Loaded += (_, _) => ApplyNarrow();

        // 体检结论两页共用：诊断页点「重新自检」时这里也要跟着刷新（时间戳同源）
        Loaded += (_, _) => HealthRunner.Completed += OnHealthDone;
        Unloaded += (_, _) => HealthRunner.Completed -= OnHealthDone;

        // 授权闸：执行器只认这一个布尔，弹窗归界面层
        _runner.Gate = () => Authorization.Current == AuthState.Active;
        _runner.GateMessage = "还没有激活，无法启动";
        Authorization.Changed += _ => Dispatcher.BeginInvoke(new Action(RefreshAuthUi));

        // 授权判定四个时机之一：进界面查一次
        Loaded += async (_, _) =>
        {
            await Authorization.CheckAsync(Root);
            RefreshAuthUi();
        };

        // 挂机 >30 分钟的复核：每 5 分钟看一次到点没有
        var authTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        authTimer.Tick += async (_, _) =>
        {
            if (!Authorization.DueForPeriodicCheck) return;
            await Authorization.CheckAsync(Root);
            RefreshAuthUi();
        };
        Loaded += (_, _) => authTimer.Start();
        Unloaded += (_, _) => authTimer.Stop();

        // 进来就自检：先给「检测中」，跑完再回填。
        // 必须在 Loaded 跑——Root 由对象初始化器在构造之后才赋值，构造期读不到安装根。
        ShowChecking();
        bool started = false;
        Loaded += (_, _) =>
        {
            if (started || AutoCheckDone) return;
            started = true;
            // 取证模式同步跑完再交给截图/断言；正常跑放后台，窗口先出来
            RunCheck(sync: Deterministic);
        };
    }

    /// <summary>≤1279 应急档：参数行 MinHeight 44→40、主按钮 50→44、卡底内边距再收 2、链接间距 4→2；1280 档一个像素不动。</summary>
    private void ApplyNarrow()
    {
        bool narrow = Breakpoint.IsNarrow(this);   // 按窗口宽度，不按页面宽度
        double rowMin = narrow ? 40 : 44;
        if (FindName("RowsGrid") is Panel rows)
            foreach (var ch in rows.Children.OfType<Grid>()) ch.MinHeight = rowMin;
        if (FindName("BtnLaunch") is FrameworkElement b) b.Height = narrow ? 44 : 50;
        // 右卡体检 6 行：1080 下 6×56=336 超出槽位 301 → 压到 46（6×46=276）
        if (FindName("HealthPanel") is Panel hp)
            foreach (var ch in hp.Children.OfType<Grid>()) ch.Height = narrow ? 46 : 56;
        if (FindName("LeftCard") is Border card)
            card.Padding = narrow ? new Thickness(18, 14, 18, 10) : new Thickness(18, 14, 18, 12);
        if (FindName("LinkRow") is FrameworkElement lr)
            lr.Margin = narrow ? new Thickness(0, 2, 0, 0) : new Thickness(0, 4, 0, 0);
    }

    // ── 自动自检 / 重新自检（单飞） ───────────────────────────────
    private void OnRecheck(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        RunCheck(sync: Deterministic);
    }

    /// <summary>
    /// 别的入口（诊断页「重新自检」）跑完时刷新本页：
    /// 自己发起的那次由 <see cref="RunCheck"/> 收尾（此刻 _running 仍为 true），这里跳过，避免同一轮刷两遍。
    /// </summary>
    private void OnHealthDone(UiSnapshot snap, DateTime at)
    {
        if (_running) return;
        if (!IsLoaded) return;
        Apply(snap);
        if (FindName("VtCheckedAt") is TextBlock t) t.Text = "上次自检 " + at.ToString("HH:mm");
        if (FindName("BtnRecheck") is Button rb) rb.IsEnabled = true;
        if (FindName("TxtRecheck") is TextBlock rt) rt.Text = "重新自检";
    }

    /// <summary>跑一次体检。sync=false 时在后台线程取值，期间按钮进「检测中…」并真禁用。</summary>
    private async void RunCheck(bool sync)
    {
        if (_running) return;
        _running = true;
        AutoCheckDone = false;
        _enterTime = DateTime.Now;
        _doneTime = default;
        ShowChecking();

        UiSnapshot snap = UiSnapshot.Empty;
        try
        {
            // 两个入口共用同一个执行器：诊断页若正在跑，这里直接复用那次结果，不会重复加载
            snap = await HealthRunner.RunAsync(Root, sync);
        }
        catch
        {
            snap = UiSnapshot.Empty;
        }

        _doneTime = DateTime.Now;
        AutoCheckDone = true;
        _running = false;

        if (!IsLoaded && !sync) return;   // 窗口已关，不再回填
        Apply(snap);

        var cost = (int)(_doneTime - _enterTime).TotalMilliseconds;
        if (FindName("VtCheckedAt") is TextBlock at) at.Text = "上次自检 " + _doneTime.ToString("HH:mm");
        if (FindName("BtnRecheck") is Button rb) rb.IsEnabled = true;
        if (FindName("TxtRecheck") is TextBlock rt) rt.Text = "重新自检";
        ShellStatus.Note($"自检完成 · {snap.Summary} · 用时 {cost}ms");
    }

    /// <summary>「检测中」态：六项符号与右词先给占位，动作按钮不露面（没有结果就不给假动作）。</summary>
    private void ShowChecking()
    {
        if (FindName("BtnRecheck") is Button rb) rb.IsEnabled = false;
        if (FindName("TxtRecheck") is TextBlock rt) rt.Text = "检测中…";
        if (FindName("VtSum") is TextBlock sum) sum.Text = "正在自检…";
        if (FindName("VtSumRight") is TextBlock sumR) sumR.Text = "";
        if (FindName("VtCheckedAt") is TextBlock at) at.Text = "上次自检 —";

        var panel = FindName("HealthPanel") as StackPanel;
        if (panel is null) return;
        var dim = (System.Windows.Media.Brush)FindResource("B.Ink3");
        foreach (var row in panel.Children.OfType<Grid>())
        {
            if (row.Children.Count < 4) continue;
            if (row.Children[0] is TextBlock sym) { sym.Text = "·"; sym.Foreground = dim; }
            if (row.Children[1] is TextBlock title) title.Text = "检测中";
            if (row.Children[2] is Button ab) ab.Visibility = Visibility.Collapsed;
            if (row.Children[3] is TextBlock tx) { tx.Text = "—"; tx.Foreground = dim; tx.Visibility = Visibility.Visible; }
        }
    }

    // ── 主按钮：真启动（阻断态由 IsEnabled=false 挡住，走不到这里） ──
    private async void OnLaunch(object sender, RoutedEventArgs e)
    {
        if (_runner.Busy) return;
        if (LaunchRunner.LarpRunning())
        {
            ShellStatus.Note("游戏已经在运行");
            return;
        }

        // 点启动前再查一次授权（产品 §六：这一下必须拿最新状态）
        await Authorization.CheckAsync(Root, force: true);
        RefreshAuthUi();
        if (Authorization.Current != AuthState.Active)
        {
            if (Authorization.Current == AuthState.None) ShowActivation();
            else ShellStatus.Note(Authorization.BannerText);
            return;
        }

        _runner.Start(Root, RuntimeSetup.GameDir(Root));
        RefreshLaunchUi();
        ShellStatus.Note(_runner.Message.Length > 0 ? _runner.Message : "启动游戏");
    }

    /// <summary>授权态落到界面：主按钮可用性（S2/S3 真禁用）、下方提示行、重新激活入口。</summary>
    private void RefreshAuthUi()
    {
        var state = Authorization.Current;
        if (FindName("BtnLaunch") is Button b)
            b.IsEnabled = !_blocked && !_runner.Busy && Authorization.LaunchClickable;
        if (FindName("AuthRow") is FrameworkElement row)
            row.Visibility = state == AuthState.Active ? Visibility.Collapsed : Visibility.Visible;
        if (FindName("AuthBanner") is TextBlock banner)
        {
            banner.Text = Authorization.BannerText;
            try
            {
                banner.Foreground = (System.Windows.Media.Brush)FindResource(state == AuthState.Disabled ? "B.Block" : "B.Warn");
            }
            catch { }
        }
        // 「重新激活」只在停用态给（未激活时点主按钮就是激活，不必再多一个入口）
        if (FindName("BtnReactivate") is Button rb)
            rb.Visibility = state == AuthState.Disabled ? Visibility.Visible : Visibility.Collapsed;
        if (FindName("BtnCopyDevice") is Button cb)
            cb.Visibility = state is AuthState.Disabled or AuthState.Unknown ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>打开激活浮层（与状态条、「我的」页共用同一个窗），成功后刷新三处。</summary>
    public void ShowActivation()
    {
        var owner = Window.GetWindow(this);
        var dlg = new ActivationWindow(Root, owner);
        dlg.Closed += async (_, _) =>
        {
            if (!dlg.Succeeded) return;
            await Authorization.CheckAsync(Root, force: true);
            RefreshAuthUi();
            RefreshLaunchUi();
            ShellStatus.Note("激活成功 · 现在可以启动游戏了");
        };
        dlg.Show();
    }

    private void OnReactivate(object sender, RoutedEventArgs e) => ShowActivation();

    private void OnCopyDevice(object sender, RoutedEventArgs e)
    {
        try
        {
            var id = DeviceIdentity.Load(Path.Combine(Root, "data", "device.json"));
            Clipboard.SetText(id.DeviceId);
            ShellStatus.Note("已复制本机设备号，把设备号发给管理员");
        }
        catch { ShellStatus.Note("复制失败，可以在「我的」页查看设备号"); }
    }

    /// <summary>状态机落到界面：按钮文案 / 可用性 / 红字 / 日志入口。</summary>
    private void RefreshLaunchUi()
    {
        var st = _runner.State;
        if (FindName("TxtLaunchCaption") is TextBlock cap)
            cap.Text = st switch
            {
                LaunchState.Starting => "启动中…",
                LaunchState.Running => "运行中",
                LaunchState.Exited or LaunchState.Failed => "重新启动",
                _ => "启动游戏",
            };
        if (FindName("BtnLaunch") is Button b) b.IsEnabled = !_blocked && !_runner.Busy;
        RefreshAuthUi();   // 阻断态与授权态叠加时以"两者都放行"为准（IsEnabled 在 RefreshAuthUi 里重算）
        if (FindName("BtnViewLog") is Button v)
            v.Visibility = _runner.LogPath is null ? Visibility.Collapsed : Visibility.Visible;

        if (FindName("TxtBlock") is not TextBlock blk) return;
        switch (st)
        {
            case LaunchState.Failed:
            case LaunchState.Exited:
                blk.Text = _runner.Message;
                blk.Foreground = (System.Windows.Media.Brush)FindResource(st == LaunchState.Failed ? "B.Block" : "B.Ink2");
                blk.Visibility = Visibility.Visible;
                break;
            case LaunchState.Running:
            case LaunchState.Starting:
                blk.Text = _runner.Message;
                blk.Foreground = (System.Windows.Media.Brush)FindResource("B.Cyan");
                blk.Visibility = Visibility.Visible;
                break;
            default:
                if (_blocked)
                {
                    blk.Foreground = (System.Windows.Media.Brush)FindResource("B.Block");
                    blk.Visibility = Visibility.Visible;
                }
                else blk.Visibility = Visibility.Collapsed;
                break;
        }
    }

    /// <summary>查看日志：用系统默认程序打开本次启动日志。</summary>
    private void OnViewLog(object sender, RoutedEventArgs e)
    {
        var p = _runner.LogPath;
        if (string.IsNullOrEmpty(p) || !System.IO.File.Exists(p))
        {
            ShellStatus.Note("查看日志：这次还没有产生日志");
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(p) { UseShellExecute = true });
            ShellStatus.Note("查看日志：" + System.IO.Path.GetFileName(p));
        }
        catch { ShellStatus.Note("查看日志：打不开，文件在 logs 目录里"); }
    }

    /// <summary>一键保底：按推荐值真写 settings.ini 并回读校验，不是写回执。</summary>
    private void OnSafe(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var ed = new ParamEditor(Root);
        string[] keys = { "texture_quality", "upscaler_mode", "frame_generation", "resolution", "frame_rate", "display_mode" };
        string[] recommend = { "medium", "performance", "2x", "1920x1080", "不限", "无边框窗口" };
        for (int i = 0; i < keys.Length; i++) ed.Draft[keys[i]] = recommend[i];

        var (w, bad) = ed.WriteAndReadBack(keys);
        var rows = new List<(string, string)> { ("写入", w.Count + " 项"), ("未生效", bad.Count + " 项") };
        foreach (var b in bad.Take(4)) rows.Add((b.Name, "实际 " + b.Actual));
        ShellDialog.Show(owner, bad.Count == 0 ? "一键保底：已写入并回读一致" : "一键保底：已写入但未生效",
            rows,
            bad.Count == 0 ? "六项保底参数已落盘并回读一致，重进世界后生效。" : "下列参数回读不一致，按「实际」值再改一次。",
            new (string, Action?, bool)[] { ("我知道了", null, false), ("查看参数", () => ActionRequestedNav?.Invoke(NavTarget.Performance), false) });
        ShellStatus.Note(bad.Count == 0 ? $"一键保底：写入 {w.Count} 项" : $"一键保底：{bad.Count} 项未生效");
    }

    /// <summary>一键优化五步：校验文件 → 套推荐画质 → 按需清缓存 → 体检 → 一句结论（单飞）。</summary>
    private async void OnOptimize(object sender, RoutedEventArgs e)
    {
        if (_optimizing) return;
        _optimizing = true;
        OptimizeRunCount++;
        var btn = FindName("BtnOptimize") as Button;
        if (btn is not null) btn.IsEnabled = false;

        int fileIssues = 0, wrote = 0, badKeys = 0, cleaned = 0;
        var changes = new List<string>();
        var fileDetails = new List<string>();
        try
        {
            // 1/5 校验文件
            Step(1);
            if (!OptimizeDryRun)
            {
                try
                {
                    var chk = await Task.Run(() => ManifestCheck.Run(Root));
                    fileIssues = chk.Bad;
                    // 「N 处不一致」必须说清是哪些文件（原来是"有东西不对你自己猜"）
                    fileDetails.AddRange(chk.Missing.Take(5).Select(m => "缺 " + m));
                    fileDetails.AddRange(chk.SizeBad.Take(5));
                    fileDetails.AddRange(chk.HashBad.Take(5).Select(h => "内容不一致 " + h));
                    // 「N 处不一致」必须能看见是哪些文件（原来是"有东西不对你自己猜"）
                    fileDetails.AddRange(chk.Missing.Select(m => "缺 " + m));
                    fileDetails.AddRange(chk.SizeBad.Take(5));
                    fileDetails.AddRange(chk.HashBad.Take(5).Select(h => "内容不一致 " + h));
                }
                catch { }
            }

            // 2/5 套推荐画质（按本机档位，不再手写一串猜的值）
            Step(2);
            {
                var (w, bad, chg) = await Task.Run(() => ApplyRecommended());
                wrote = w;
                badKeys = bad;
                changes.AddRange(chg);
            }

            // 3/5 按需清缓存（本机有预编译记录才清，没记录不动）
            Step(3);
            try { cleaned = await Task.Run(() => CleanShaderCacheIfAny()); } catch { }

            // 4/5 体检
            Step(4);
            try
            {
                HealthRunner.ResetForTest();
                var snap = await HealthRunner.RunAsync(Root, sync: false);
                _lastOptimizeSummary = snap.Summary;
            }
            catch { }

            // 5/5 一句结论
            Step(5);
        }
        finally
        {
            _optimizing = false;
            if (btn is not null) btn.IsEnabled = true;
            if (FindName("TxtOptimize") is TextBlock t) t.Text = "一键优化";
        }

        var owner = Window.GetWindow(this);
        var rows = new List<(string, string)>
        {
            ("文件校验", fileIssues == 0 ? "一致" : fileIssues + " 处不一致"),
        };
        foreach (var d in fileDetails.Take(5)) rows.Add(("　" + d, ""));
        rows.Add(("画质参数", wrote == 0 ? "未改动" : $"实际改动 {wrote} 项" + (badKeys > 0 ? $"，{badKeys} 项未生效" : "，回读一致")));
        // 逐项差异：改了什么、从什么变的，用户必须看得见（3× 被改成 2× 不许瞒着）
        foreach (var c in changes.Take(6)) rows.Add(("　" + c, ""));
        rows.Add(("缓存", cleaned > 0 ? $"已清理 {cleaned} 个文件" : "不需要清理"));
        rows.Add(("体检", _lastOptimizeSummary));
        ShellDialog.Show(owner, "优化完成", rows,
            badKeys == 0 && fileIssues == 0
                ? "已经按你的显卡和屏幕调好了。现在可以启动游戏。"
                : "有项目没达到预期，按上面的提示再处理一次；也可以到诊断页看看具体原因。",
            new (string, Action?, bool)[]
            {
                ("启动游戏", () => OnLaunch(this, new RoutedEventArgs()), true),
                ("看看诊断", () => ActionRequestedNav?.Invoke(NavTarget.Diagnose), false),
            });
        ShellStatus.Note(badKeys == 0 && fileIssues == 0 ? "优化完成 · 可以启动了" : "优化完成 · 有项目需要注意");
    }

    private bool _optimizing;
    private string _lastOptimizeSummary = "";

    /// <summary>门禁用：只走流程与进度，不真写配置、不真删缓存。</summary>
    public static bool OptimizeDryRun { get; set; }

    /// <summary>门禁：真正执行过几轮优化（连点只算 1）。</summary>
    public static int OptimizeRunCount { get; private set; }

    /// <summary>进度文案：正在优化 N/5（N 递增，门禁按顺序断言）。</summary>
    private void Step(int n)
    {
        if (FindName("TxtOptimize") is TextBlock t) t.Text = $"正在优化 {n}/5";
        LastOptimizeStep = n;
        Pump();
    }

    /// <summary>门禁：最近一次优化走到了第几步。</summary>
    public int LastOptimizeStep { get; private set; }

    private void Pump()
    {
        try { Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.Render); } catch { }
    }

    /// <summary>
    /// 套推荐画质：**只写引擎枚举，绝不写界面中文**。
    /// 上一版这里写的是 `"无边框窗口"`，把中文按 GBK 落进 settings.ini，引擎当未知值忽略
    /// （G5 抓到的 P0：用户以为设成了无边框，其实无效）。只写"确实要变"的键，
    /// 计数来自回读结果，不来自"我打算写几项"。
    /// </summary>
    private (int Wrote, int Bad, List<string> Changes) ApplyRecommended()
        => OptimizeDryRun ? (0, 0, new List<string>()) : ApplyRecommendedIn(Root);

    /// <summary>读 ini 的原始值（不过白名单过滤）；读不到返回空。</summary>
    private static string ReadIniRaw(string iniPath, string key)
    {
        try
        {
            if (!File.Exists(iniPath)) return "";
            foreach (var l in File.ReadAllLines(iniPath))
            {
                var m = System.Text.RegularExpressions.Regex.Match(l, @"^\s*" + key + @"\s*=\s*(.+)$");
                if (m.Success) return m.Groups[1].Value.Trim();
            }
        }
        catch { }
        return "";
    }

    /// <summary>门禁可调：对指定安装根跑一次"套推荐画质"，返回逐项差异（中文"旧 → 新"）。</summary>
    public static (int Wrote, int Bad, List<string> Changes) ApplyRecommendedIn(string root)
    {
        var changes = new List<string>();
        var ed = new ParamEditor(root);
        var recommend = new (string Key, string Value)[]
        {
            ("texture_quality", "medium"),
            ("upscaler_mode", "performance"),
            ("frame_generation", "2x"),
            ("display_mode", "borderless"),   // 引擎枚举；写中文就是 P0
        };

        foreach (var (key, value) in recommend)
        {
            var old = ed.Actual[key];
            if (old == value) continue;           // 已经就是要的值：不写、不报
            ed.Draft[key] = value;
            var name = ParamEditor.Defs.FirstOrDefault(d => d.Key == key)?.Name ?? key;
            changes.Add($"{name}：{ParamEditor.Label(key, old)} → {ParamEditor.Label(key, value)}");
        }

        var keys = recommend.Select(r => r.Key).Where(k => ed.Draft[k] != ed.Actual[k]).ToArray();
        var (w, bad) = keys.Length == 0 ? (new List<string>(), new List<(string Name, string Actual, string Reason)>()) : ed.WriteAndReadBack(keys);

        // 帧率：**只归一非法值**，合法值(default/30/40/60)一个都不碰——用户没让动他的合法设置。
        // 注意：必须读 ini 的**原始值**，不能读 ed.Actual——EffectiveValues 会把白名单外的值过滤成默认，
        // 那样 1000 这种脏值根本看不见（第一版就是这么漏的）。
        int wrote = w.Count;
        var frDef = ParamEditor.Defs.FirstOrDefault(d => d.Key == "frame_rate");
        var frRaw = ReadIniRaw(ParamEditor.RealIniPath(root), "frame_rate");
        if (frDef is not null && frRaw.Length > 0 && !frDef.Values.Contains(frRaw))
        {
            if (ed.NormalizeInvalid("frame_rate", "default"))
            {
                wrote++;
                changes.Add($"帧率上限：{frRaw}（非法值）→ 默认");
            }
            else
            {
                bad.Add(("帧率上限", frRaw, "归一后回读不一致"));
            }
        }

        return (wrote, bad.Count, changes);
    }

    /// <summary>有预编译缓存才清；没有就返回 0，不弹「没什么可清」这种噪音。</summary>
    private int CleanShaderCacheIfAny()
    {
        if (OptimizeDryRun) return 0;
        try
        {
            var dir = ShaderCacheDir();
            if (dir is null || !Directory.Exists(dir)) return 0;
            var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
            foreach (var f in files) { try { File.Delete(f); } catch { } }
            return files.Length;
        }
        catch { return 0; }
    }

    private string? ShaderCacheDir()
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var candidates = new[]
            {
                Path.Combine(local, "AMD", "DxCache"),
                Path.Combine(local, "NVIDIA", "DXCache"),
                Path.Combine(local, "NVIDIA", "GLCache"),
            };
            return candidates.FirstOrDefault(d => Directory.Exists(d) && Directory.GetFiles(d).Length > 0);
        }
        catch { return null; }
    }

    /// <summary>缓存行：正常态整行 Collapsed（UIA 里不存在），只有异常才给一句人话 + 清理入口。</summary>
    private void UpdateCacheRow(UiSnapshot s)
    {
        if (FindName("CacheRow") is not Grid row) return;
        // 产品 §7.1.1：正常态一个字都不显示，连标签都不占位。
        // 只有"卡顿""换驱动后首次更慢"这类可判定异常才出——目前没有可靠的异常信号源，
        // 所以恒隐藏：宁可不说，也不拿"本机有缓存"当异常（那就是把内部概念塞回一级界面）。
        row.Visibility = Visibility.Collapsed;
    }

    private void OnCacheClean(object sender, RoutedEventArgs e)
    {
        int n = CleanShaderCacheIfAny();
        ShellStatus.Note(n > 0 ? $"已清理 {n} 个缓存文件" : "没有可清理的缓存");
        if (FindName("CacheRow") is Grid row) row.Visibility = Visibility.Collapsed;
    }

    /// <summary>回滚上次（已移入性能页二级，这里保留能力供性能页调用）。</summary>
    public void OnRollbackFromSecondary(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var paths = new GTA6Box.Core.AppPaths(Root);
        var prev = paths.ReadPrev();
        if (string.IsNullOrWhiteSpace(prev))
        {
            ShellDialog.Show(owner, "回滚上次",
                new (string, string)[] { ("可回滚版本", "没有") },
                "还没有上一版记录：工具第一次成功写入后才会有可回滚的快照。",
                new (string, Action?, bool)[] { ("我知道了", null, false) });
            return;
        }

        // 会话级快照：每次写入前把 settings.ini 备一份到 data\snapshots
        var snapDir = System.IO.Path.Combine(Root, "data", "snapshots");
        var snap = System.IO.Directory.Exists(snapDir)
            ? System.IO.Directory.GetFiles(snapDir, "settings-*.ini").OrderByDescending(f => f).FirstOrDefault()
            : null;
        if (snap is null)
        {
            ShellDialog.Show(owner, "回滚上次",
                new (string, string)[] { ("快照", "还没有") },
                "还没有写入过快照：点一次「一键保底」或「写入并应用」后，这里就能回滚。",
                new (string, Action?, bool)[] { ("我知道了", null, false) });
            return;
        }

        try
        {
            var target = ParamEditor.RealIniPath(Root);
            System.IO.File.Copy(snap, target, true);
            RunCheck(sync: true);   // 回滚后立刻重新体检，界面刷新
            ShellDialog.Show(owner, "已回滚",
                new (string, string)[] { ("来源", System.IO.Path.GetFileName(snap)), ("写回", "settings.ini") },
                "已用上一份快照覆盖当前配置，并重新体检。",
                new (string, Action?, bool)[] { ("我知道了", null, false) });
            ShellStatus.Note("回滚上次：已恢复快照 " + System.IO.Path.GetFileName(snap));
        }
        catch
        {
            HealthActions.Blocked(owner, "回滚上次", "写回配置失败", "可能配置文件被占用，关掉游戏再试一次。");
        }
    }
    /// <summary>重扫目录：就地重跑六项体检并刷新，不跳页。</summary>
    private void OnRescan(object sender, RoutedEventArgs e)
    {
        ShellStatus.Note("重扫目录：开始");
        RunCheck(sync: true);
    }

    /// <summary>去启动游戏：回启动台并把焦点给主按钮（可用时可直接回车启动）。</summary>
    private void OnGoLaunch(object sender, RoutedEventArgs e)
    {
        ShellStatus.Note("去启动游戏");
        ActionRequestedNav?.Invoke(NavTarget.Launch);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (BtnLaunch.IsEnabled) { BtnLaunch.Focus(); Keyboard.Focus(BtnLaunch); }
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>链接行三入口：运行任务 / 着色器 / 自检。</summary>
    /// <summary>链接行三入口：运行任务 / 着色器 / 自检——都做成真结果，不是跳页了事。</summary>
    private void OnLink(object sender, RoutedEventArgs e)
    {
        var id = System.Windows.Automation.AutomationProperties.GetAutomationId(sender as DependencyObject) ?? "";
        var owner = Window.GetWindow(this);
        switch (id)
        {
            case "link-shader":
                ShowShaderCache(owner);
                break;
            case "link-selftest":
                ShellStatus.Note("自检：开始");
                RunCheck(sync: true);   // 就地重跑六项并刷新，不跳页
                break;
            default:
                ShowRunningTask(owner);
                break;
        }
    }

    /// <summary>运行任务：当前运行态（进程/会话时长/上次记录），没有就如实说没有。</summary>
    private void ShowRunningTask(Window? owner)
    {
        bool running = LaunchRunner.LarpRunning();
        var last = SessionRecorder.Load(Root).FirstOrDefault();
        ShellDialog.Show(owner, "运行任务",
            new (string, string)[]
            {
                ("游戏进程", running ? "运行中" : "没在运行"),
                ("本次会话", running ? "已运行 " + _runner.State : "—"),
                ("上次运行", last is null ? "还没有记录" : last.At + " · " + last.Duration),
            },
            running ? "帧数据在游戏写日志后才会出现在「性能 → 实测」里。"
                    : "点「启动游戏」开始新的一次运行，退出后这里会出现记录。",
            new (string, Action?, bool)[] { ("我知道了", null, false), ("去看记录", () => ActionRequestedNav?.Invoke(NavTarget.Performance), false) });
        ShellStatus.Note("运行任务：已打开运行态");
    }

    /// <summary>着色器缓存：占用 + 所在盘剩余 + 清理入口（清理要二次确认）。</summary>
    private void ShowShaderCache(Window? owner)
    {
        var (bytes, files, free) = CacheStats();
        var mb = bytes / 1048576.0;
        ShellDialog.Show(owner, "着色器缓存",
            new (string, string)[]
            {
                ("占用", bytes <= 0 ? "没有缓存" : $"{mb:F1} MB（{files} 个文件）"),
                ("所在盘剩余", free.Length > 0 ? free : "—"),
            },
            "缓存删掉后第一次进游戏会重新编译，前几分钟可能会掉帧。",
            new (string, Action?, bool)[]
            {
                ("清理缓存", () => ConfirmCleanCache(owner), true),
                ("我知道了", null, false),
            });
        ShellStatus.Note("着色器：已打开缓存卡");
    }

    private void ConfirmCleanCache(Window? owner)
    {
        var (bytes, files, _) = CacheStats();
        if (bytes <= 0)
        {
            HealthActions.Blocked(owner, "清理缓存", "本机没有可清理的缓存", "不需要清理，直接启动游戏即可。");
            return;
        }
        ShellDialog.Show(owner, "确认清理着色器缓存",
            new (string, string)[] { ("将删除", $"{bytes / 1048576.0:F1} MB（{files} 个文件）") },
            "删除后第一次进游戏会重新编译着色器，这段时间可能掉帧。确定继续吗？",
            new (string, Action?, bool)[]
            {
                ("确认清理", () => DoCleanCache(owner), true),
                ("取消", null, false),
            });
    }

    private void DoCleanCache(Window? owner)
    {
        int deleted = 0;
        try
        {
            var dir = RuntimeSetup.Host(Root).CacheDir;
            if (!string.IsNullOrWhiteSpace(dir) && System.IO.Directory.Exists(dir))
            {
                foreach (var f in System.IO.Directory.GetFiles(dir, "*", System.IO.SearchOption.AllDirectories))
                {
                    try { System.IO.File.Delete(f); deleted++; } catch { }
                }
            }
        }
        catch { }
        RunCheck(sync: true);
        HealthActions.Blocked(owner, "清理完成", deleted > 0 ? "已删除 " + deleted + " 个缓存文件" : "没有可删除的缓存文件",
            "下次进游戏会重新编译着色器。");
        ShellStatus.Note("清理着色器缓存：删除 " + deleted + " 个文件");
    }

    private (long Bytes, int Files, string Free) CacheStats()
    {
        long bytes = 0; var files = 0; var free = "";
        try
        {
            var dir = RuntimeSetup.Host(Root).CacheDir;
            if (!string.IsNullOrWhiteSpace(dir) && System.IO.Directory.Exists(dir))
            {
                foreach (var f in System.IO.Directory.GetFiles(dir, "*", System.IO.SearchOption.AllDirectories))
                {
                    try { bytes += new System.IO.FileInfo(f).Length; files++; } catch { }
                }
                var rootPath = System.IO.Path.GetPathRoot(dir) ?? "";
                if (rootPath.Length > 0)
                {
                    var di = new System.IO.DriveInfo(rootPath);
                    free = (di.AvailableFreeSpace / 1073741824.0).ToString("F0") + " GB";
                }
            }
        }
        catch { }
        return (bytes, files, free);
    }

    /// <summary>体检行动作：每个都要有可感知结果（浮层 / 系统窗口 / 跳页 / 状态变化），只写回执不算。</summary>
    private void OnHealthAction(object sender, RoutedEventArgs e)
    {
        var name = System.Windows.Automation.AutomationProperties.GetName(sender as DependencyObject) ?? "";
        var owner = Window.GetWindow(this);
        switch (name)
        {
            // 运行环境不完整（D-03）：直接走同一个「一键优化」，不另起一套修复逻辑
            case "一键优化": OnOptimize(this, new RoutedEventArgs()); break;
            case "换目录":
                HealthActions.PickDir(owner, Root, _ => { VtDir.Text = UiSnapshot.ShortPath(AppConfig.Load(Root).GameDir ?? ""); RunCheck(sync: true); });
                break;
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


    /// <summary>用真机快照刷新左卡摘要、体检六项与汇总条；取不到的项由快照给人话。</summary>
    public void Apply(UiSnapshot s)
    {
        VtTier.Text = s.Tier;
        VtOut.Text = s.Output;
        VtFg.Text = s.FrameGen;
        VtDir.Text = s.GameDir;
        VtSave.Text = s.SaveSlot;
        VtCompat.Text = s.Compat;
        UpdateCacheRow(s);
        if (FindName("VtLastRun") is TextBlock lr) lr.Text = s.LastRunLine;
        VtSum.Text = s.Summary;
        VtSumRight.Text = s.SummaryRight;
        VtSumRight.Foreground = (System.Windows.Media.Brush)FindResource(s.SummaryRight == "不影响启动" ? "B.Ink2" : "B.Block");

        // 主按钮：阻断态真禁用（IsEnabled=false），红字给阻断原因（人话，不含内部名）
        _blocked = s.Health.Any(h => h.Block);
        var why = s.Health.Where(h => h.Block).Select(h => h.Title).ToList();
        if (FindName("TxtBlock") is TextBlock blk)
        {
            if (_blocked)
            {
                blk.Text = "启动被阻断：" + (why.Count > 0 ? string.Join("、", why) : "环境还不满足");
                BtnLaunch.ToolTip = blk.Text;
            }
            else BtnLaunch.ToolTip = null;
        }
        RefreshLaunchUi();   // 按钮文案/可用性/红字统一由状态机刷

        // 体检六行：符号 / 项名 / 右侧动作（真 Button）/ 右侧状态词（文本）；动作还是状态由数据定
        var panel = FindName("HealthPanel") as StackPanel;
        if (panel is null) return;
        for (int i = 0; i < panel.Children.Count && i < s.Health.Count; i++)
        {
            if (panel.Children[i] is not Grid row || row.Children.Count < 4) continue;
            if (row.Children[0] is not TextBlock sym || row.Children[1] is not TextBlock title) continue;
            var h = s.Health[i];
            var brushKey = h.Block ? "B.Block" : h.Warn ? "B.Warn" : "B.Cyan";
            sym.Text = h.Sym;
            sym.Foreground = (System.Windows.Media.Brush)FindResource(brushKey);
            title.Text = h.Title;
            if (h.Title.StartsWith("显卡驱动")) _gpuTitle = h.Title;
            if (h.Title.StartsWith("分页文件")) _pageTitle = h.Title;

            // 「切换兼容层」改叫「查看版本」：现在只有一个运行环境，写"切换"是误导（PM 已批）
            var right = h.Right == "切换兼容层" ? "查看版本" : h.Right;

            // 「通过」是状态不是动作：不给点不动的假按钮，换成同位置的状态文本
            bool isAction = !string.IsNullOrEmpty(right) && right != "通过";
            if (row.Children[2] is Button ab)
            {
                if (ab.Content is TextBlock inner)
                {
                    inner.Text = right;
                    inner.Foreground = (System.Windows.Media.Brush)FindResource(brushKey);
                }
                else ab.Content = right;
                System.Windows.Automation.AutomationProperties.SetName(ab, right);
                ab.Visibility = isAction ? Visibility.Visible : Visibility.Collapsed;
            }
            if (row.Children[3] is TextBlock tx)
            {
                tx.Text = right;
                tx.Foreground = (System.Windows.Media.Brush)FindResource(brushKey);
                tx.Visibility = isAction ? Visibility.Collapsed : Visibility.Visible;
            }
        }
    }
}
