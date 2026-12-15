using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace GTA6Box.Shell.Wpf;

/// <summary>
/// WPF 双轨壳入口。职责边界（第一张卡）：进程生命周期 + 灰度开关 + 单实例 + 托盘 + 窗口；
/// 五页业务视图不在本卡范围。
/// </summary>
public partial class App : Application
{
    /// <summary>进程最早期设置 DPI 感知，早于任何窗口创建。</summary>
    static App() { Dpi.EnablePerMonitor(); }
    /// <summary>
    /// 独立互斥名（不是旧的 Global\GTA6Box-Shell）。理由：灰度期旧 WinForms 壳可能仍在托盘常驻，
    /// 若沿用同名互斥，新壳会被静默挡在门外、用户以为"点了没反应"；独立名字让我们能明确报"旧壳在跑"，
    /// 且不去杀旧进程（旧壳持有更新与激活态，强杀有数据风险）。灰度结束删旧壳后也不需要改名字。
    /// </summary>
    private const string MutexName = @"Global\GTA6Box-Shell-Wpf";
    /// <summary>再点一次桌面图标时的"叫出来"信号（与旧壳 Global\GTA6Box-Show 同一套思路）。</summary>
    private const string ShowSignalName = @"Global\GTA6Box-Wpf-Show";

    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showSignal;
    private WinForms.NotifyIcon? _tray;
    private MainWindow? _window;

    // ── 托盘自测接口（门禁读这几个，别去反射 WinForms 控件树）──
    /// <summary>托盘图标是否已建（不是默认系统图标）。</summary>
    public static bool TrayHasIcon { get; private set; }
    /// <summary>托盘菜单项名字（顺序即显示顺序）。</summary>
    public static IReadOnlyList<string> TrayMenuItems { get; private set; } = Array.Empty<string>();
    /// <summary>门禁点过的菜单项（"退出"在门禁模式下只记录、不结束进程）。</summary>
    public static IReadOnlyList<string> TrayInvoked => _trayInvoked;
    private static readonly List<string> _trayInvoked = new();
    private WinForms.ContextMenuStrip? _trayMenu;
    private WinForms.ToolStripMenuItem? _miLaunch;
    private WinForms.ToolStripMenuItem? _miStop;
    private readonly Pages.LaunchRunner _trayRunner = new();

    /// <summary>门禁读：托盘「启动游戏」当前是否可点，以及不可点时那句原因。</summary>
    public static bool TrayLaunchEnabled { get; private set; }
    public static string TrayLaunchReason { get; private set; } = "";

    /// <summary>门禁读：本机自启项自愈的前后值与原因。</summary>
    public static string AutoStartBefore { get; private set; } = "";
    public static string AutoStartAfter { get; private set; } = "";
    public static bool AutoStartChanged { get; private set; }
    public static string AutoStartReason { get; private set; } = "";

    // 默认安装根 = **exe 所在目录**，不写死盘符路径：主程序换到安装根后，用户机器可能装在别处，
    // 不传 --root 时必须按 exe 位置推断（否则读错配置，属 P0）。single-file 下 BaseDirectory 就是 exe 目录。
    private string _root = System.IO.Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory;
    private double _w = 1280, _h = 760;
    private string? _shotPath;
    private string? _selftestPath;
    private bool _startHidden;
    private string? _printRootPath;
    /// <summary>`--exit-after-ms`：端到端验"用户正常退出 → 换壳"用，走 ExitApp() 本体。</summary>
    private int _exitAfterMs;
    /// <summary>门禁态标记（OnExit 里要知道该不该跳过联网的心跳上报）。</summary>
    private bool _gateMode;
    /// <summary>上次壳替换失败原因（启动期读出，用于界面一行提示 + 上报）。</summary>
    private static string? _shellSwapIssue;   // --tray：开机自启时只进托盘，不弹窗

    /// <summary>点灯用：把启动路径打到固定文件（ASCII，禁用 stdout）。定位完即删。</summary>
    internal static void Probe(string msg)
    {
        try { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gta6box-startup-probe.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine); } catch { }
    }

    /// <summary>启动顺序诊断（ASCII，落 %TEMP%\startup-order.log）：早退分支太多，靠猜找不到。</summary>
    private static void Order(string s)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "startup-order.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + Environment.NewLine);
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Probe("[startup] args=" + string.Join(",", e.Args));

        // ── 参数：--root <dir> / --size 1280x760 / --shot <png> ──
        for (int i = 0; i < e.Args.Length; i++)
        {
            // 取值型开关只吃非开关的下一项，否则 --selftest --size 会把 "--size" 当路径吞掉
            bool HasValue(int idx) => idx + 1 < e.Args.Length && !e.Args[idx + 1].StartsWith("--");
            switch (e.Args[i])
            {
                case "--root" when HasValue(i): _root = e.Args[++i]; break;
                case "--size" when HasValue(i): ParseSize(e.Args[++i]); break;
                case "--shot" when HasValue(i): _shotPath = e.Args[++i]; break;
                case "--selftest" when HasValue(i): _selftestPath = e.Args[++i]; break;
                // 门禁用：把推断出来的安装根写出去后立刻退出（验"不传 --root 时 root = exe 所在目录"）
                case "--print-root" when HasValue(i): _printRootPath = e.Args[++i]; break;
                case "--tray": _startHidden = true; break;
                // 端到端验"用户正常退出换壳"用：n 毫秒后走 ExitApp() 本体（不复制逻辑），只在非门禁态生效
                case "--exit-after-ms" when HasValue(i):
                    if (int.TryParse(e.Args[++i], out var ams)) _exitAfterMs = ams; break;
                case var a when a.StartsWith("--exit-after-ms=", StringComparison.Ordinal):
                    if (int.TryParse(a["--exit-after-ms=".Length..], out var bms)) _exitAfterMs = bms; break;
            }
        }

        Probe("[startup] printroot_path=" + (_printRootPath ?? "(null)") + " shot=" + (_shotPath ?? "(null)") + " selftest=" + (_selftestPath ?? "(null)"));
        // 告诉 MainWindow：这次走 --selftest，别再跑界面自测那一套（两套会互相切页，制造假红）
        if (_selftestPath is not null) Environment.SetEnvironmentVariable("GTA6BOX_SELFTEST_MODE", "1");
        if (_exitAfterMs > 0) Probe("[startup] exit_after_ms=" + _exitAfterMs + " path=ExitApp");
        // --print-root：只输出推断出的安装根后退出（门禁验"不传 --root 时 root = exe 所在目录"）
        if (!string.IsNullOrWhiteSpace(_printRootPath))
        {
            Probe("[shutdown] reason=print_root");
            try { System.IO.File.WriteAllText(_printRootPath!, _root); } catch { }
            Shutdown(0);
            return;
        }

        // ── 灰度开关 ──
        // 本壳**就是产品**：双击桌面图标 / 安装根主 exe 必须能直接起来，不许依赖外部环境变量
        // （快捷方式设不了环境变量，靠 .bat 兜着是历史遗留，那个 bat 也正是桌面图标显示成白窗口的根源）。
        // 所以判据反过来：未设置=放行；只有显式 GTA6BOX_NEW_UI=0 才关断（留给对比排查/紧急止血用）。
        // 截图/一次性模式（--shot）只负责渲染一帧：它不是壳的正常生命周期，不能碰换壳状态。
        // 2026-12-15：以前 CleanupOnStart 无条件执行 → 冒烟用的 --shot 进程会读/写共享 %TEMP%\gta6box-shell\gtaswap.log / gtaswap.handled，
        // 把真实客户端的换壳结果标成已处理 → 真实客户端下次启动漏处理。现在 --shot 跳过 CleanupOnStart（换壳状态处理不属于截图职责）。
        bool shotOnly = _shotPath is not null;
        if (!shotOnly)
        {
            // 壳自动替换：启动期清 .new/.part 残留 + 读上次替换日志（末行不是 RESULT OK 就上报并提示，禁止静默）
            try { _shellSwapIssue = Pages.ShellUpdater.CleanupOnStart(_root); } catch { }
        }

        // 运行期更新的**真实接线点**（测试也走这条）：命中→下载→落 pending，不碰界面、不退出。
        // 门禁用一个受控 seam 注入"已下载好的新壳"，这样断言走的是启动路径本身，不是直接调方法。
        // --shot 下默认不处理该注入（截图冒烟不受继承的 GTA6BOX_SHELL_UPDATE_STAGE 影响）；
        // 只有 ShellUpdaterWiringAssert 显式设置 GTA6BOX_SHOT_STAGE_ALLOW=1 的接线测试才放行。
        var stageSpec = Environment.GetEnvironmentVariable("GTA6BOX_SHELL_UPDATE_STAGE");
        if (shotOnly && Environment.GetEnvironmentVariable("GTA6BOX_SHOT_STAGE_ALLOW") != "1") stageSpec = null;
        Order("step2 seam spec_len=" + (stageSpec?.Length ?? -1) + " shot=" + (_shotPath is null ? "null" : "set"));
        if (!string.IsNullOrWhiteSpace(stageSpec))
        {
            var parts = stageSpec.Split('|');
            if (parts.Length >= 2)
            {
                // 走**真实链路**：本地 HTTP 供出新壳 → TryFromLatest（命中→下载→sha 校验→落 pending）
                var okStage = Pages.ShellUpdater.ServeAndStage(_root, parts[0], parts[1], parts.Length > 2 ? parts[2] : "seam-test");
                Order("step3 stage=" + okStage + " pending=" + System.IO.File.Exists(Pages.ShellUpdater.PendingPath(_root)) + " root=" + _root);
            }
        }

        // 门禁模式：先挂崩溃兜底，再干任何会抛异常的事（XAML 解析异常是启动期抛的，
        // 不挂就是冒到 Windows、弹 WerFault 对话框抢老板屏幕）
        bool gateMode = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GTA6BOX_UITEST"));
        if (gateMode)
        {
            Pages.CrashGuard.Install(Environment.GetEnvironmentVariable("GTA6BOX_UITEST"));
            // 门禁自测用：故意抛一个异常，验证"崩了也不弹 Windows 错误框、退出码非 0、报告有详情"
            if (Array.IndexOf(e.Args, "--crash-probe") >= 0)
                throw new InvalidOperationException("crash-probe");
        }

        bool killed = Environment.GetEnvironmentVariable("GTA6BOX_NEW_UI") == "0";
        Probe("[startup] new_ui_killed=" + killed);
        if (killed && _shotPath is null && _selftestPath is null)
        {
            Probe("[shutdown] reason=new_ui_off");
            Log("跳过启动：GTA6BOX_NEW_UI=0（显式关断）");
            Shutdown(2);
            return;
        }

        // ── 单实例 ──
        // 一次性进程不进互斥：截图(--shot)、自测(--selftest)、**以及门禁(GTA6BOX_UITEST)**。
        // 门禁不清 tray 常驻的真实实例（那是用户的 App），所以必须自己让开，否则 created=false 直接 exit 0、
        // 报告一行不写——21:16 那次「0.1 秒退出、报告不生成」就是这么来的（占用者是 tray 里的 D:\GTA6Box\GTA6Box.exe）。

        // 一次性进程（--selftest）遇到互斥被占，**必须报错退出**，不许静默 exit 0。
        // 教训：21:16 起托盘里那个真实实例占着锁，门禁每轮都"退出 0、报告零行"，看起来像通过。
        if (_selftestPath is not null)
        {
            bool held = false;
            try { using var probeLock = Mutex.OpenExisting(MutexName); held = true; } catch { }
            if (held)
            {
                const string why = "[gate] 检测到已有实例持有 Global\\GTA6Box-Shell-Wpf，门禁无法执行";
                Probe("[shutdown] reason=mutex_held_by_other_instance");
                try { System.IO.File.WriteAllLines(_selftestPath, new[] { why, "RESULT FAIL (1 failed)" }); } catch { }
                Log(why);
                Shutdown(4);
                return;
            }
        }
        if (_shotPath is null && _selftestPath is null && !gateMode)
        {
            _mutex = new Mutex(true, MutexName, out bool created);
            _ownsMutex = created;
            if (!created)
            {
                // 已有实例在托盘常驻时再点一次桌面图标，必须**把那个窗口叫出来**，
                // 不能静默退出（那在用户看来就是"点了没反应"）。
                try
                {
                    using var signal = EventWaitHandle.OpenExisting(ShowSignalName);
                    signal.Set();
                }
                catch { }
                Probe("[shutdown] reason=mutex_held_existing_instance");
                Log("已有实例在运行（" + MutexName + "），已请求它显示主界面，本次退出");
                Shutdown(0);
                return;
            }
        }

        if (!Directory.Exists(_root)) Log("警告：--root 目录不存在 → " + _root);

        // 开机自启项自愈：本机 Run\GTA6Box 原先指向不存在的 gta6box-shell.exe，自启等于废的。
        // 只修「已存在但指错」，不存在就不创建（那是用户自己关掉了自启）。
        // 门禁模式跳过：它是从 bin\Debug 跑的，自愈会把用户的自启项指到调试目录——门禁里由
        // TrayGate 自己调 Heal() 验逻辑，并负责还原。
        bool uiTestMode = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GTA6BOX_UITEST"));
        if (_shotPath is null && _selftestPath is null && !uiTestMode
            && Environment.GetEnvironmentVariable("GTA6BOX_NO_AUTOSTART_HEAL") != "1")
        {
            try
            {
                var heal = Pages.AutoStart.Heal();
                AutoStartBefore = heal.Before;
                AutoStartAfter = heal.After;
                AutoStartChanged = heal.Changed;
                AutoStartReason = heal.Reason;
                if (heal.Changed) Log("自启项已自愈：" + heal.Reason + " → " + heal.After);
            }
            catch { }
        }

        try
        {
            _window = new MainWindow(_root, _w, _h);
        }
        catch (Exception ex)
        {
            // XAML 解析异常（资源名写错这类）在这里拦住：写报告 + 非零退出，
            // 不许穿透到 Windows 弹「应用程序错误」对话框抢老板屏幕
            if (gateMode) Pages.CrashGuard.Fatal("MainWindow/XAML", ex);
            throw;
        }
        MainWindow = _window;

        // 监听"叫出来"信号：第二个实例双击桌面图标时置位，这里把窗口显示并前置
        if (_shotPath is null && _selftestPath is null && !gateMode)
        {
            try
            {
                _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
                var th = new Thread(() =>
                {
                    while (true)
                    {
                        try { _showSignal.WaitOne(); } catch { return; }
                        Dispatcher.BeginInvoke(new Action(ShowMain));
                    }
                }) { IsBackground = true };
                th.Start();
            }
            catch { }
        }

        // 圆角由系统层裁（Win11 DWM / Win10 SetWindowRgn），尺寸与 DPI 变化后重算
        _window.SourceInitialized += (_, _) => WindowRounding.Apply(_window, 10);
        _window.SizeChanged += (_, _) => WindowRounding.Apply(_window, 10);

        // 门禁/自测模式：壳**完全不可见**，不建托盘、不进任务栏、不抢焦点、挪到屏幕外。
        // 老板的原话是「能不能只弄一个客户端，现在总是启动两个」——根因就是我们每跑一次门禁
        // 就从 bin\Debug 拉起一个同名同标题的窗口，他根本分不清哪个是真的。
        // 截图本来就走 RenderTargetBitmap 离屏渲染，不需要窗口真的显示出来。
        if (gateMode)
        {
            _window.ShowInTaskbar = false;
            _window.ShowActivated = false;
            _window.WindowStartupLocation = WindowStartupLocation.Manual;
            _window.Left = -20000;
            _window.Top = -20000;
            _window.Opacity = 0;
        }

        if (_shotPath is null) SetupTray();   // 门禁模式也建托盘对象，但 Visible=false（图标本身不弹窗、菜单断言还要用）

        // ── --exit-after-ms：端到端验「用户在托盘点退出 → 换壳」 ──
        // 必须走 ExitApp() **本体**（只有它会记 TrayInvoked「退出」并调 TryHandOffSwap），
        // 复制一份退出逻辑就等于验了另一条路。门禁/自测态已有自己的快速退出，这里不生效。
        var exitAfterLive = _exitAfterMs > 0 && _shotPath is null && _selftestPath is null && !gateMode;
        if (exitAfterLive)
        {
            _window.Loaded += (_, _) =>
            {
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(_exitAfterMs) };
                t.Tick += (__, _) => { t.Stop(); ExitApp(); };
                t.Start();
            };
        }

        // ── 截图模式：渲染一帧落盘后退出（用于评审取证，不参与正常启动） ──
        if (_shotPath is not null)
        {
            _window.Loaded += (_, _) => Dispatcher.InvokeAsync(() =>
            {
                Capture(_window, _shotPath);
                Log("截图已保存 → " + _shotPath);
                Shutdown(0);
            }, DispatcherPriority.ContextIdle);
        }

        _window.Show();

        // 心跳（P0）：旧壳有、新壳一直没有 → 升级用户从后台消失。这里只做"启动即报"，
        // 60 秒定时与退出上报都在 ShellHeartbeat 里；门禁/自测/截图一律不联网。
        _gateMode = gateMode;
        if (!gateMode && _selftestPath is null && _shotPath is null)
        {
            try { Pages.ShellHeartbeat.Start(_root); } catch { }
            // 自动检查更新（旧壳有、新壳之前没有）：启动 30 秒后一次 + 每 5 分钟一次，游戏运行中跳过
            try { Pages.UpdateScheduler.Start(_root); } catch { }
        }

        if (_selftestPath is not null) { RunSelfTest(_selftestPath); return; }        // --tray（开机自启）：只进托盘，不弹窗打扰；用户点托盘图标再打开
        if (_startHidden && _shotPath is null) { _window.HideToTray(); return; }
        if (_shotPath is null && !gateMode) WindowRounding.BringToFront(_window);   // 起来要置前，否则被别的窗口盖住像"没反应"
    }

    private void ParseSize(string s)
    {
        var p = s.ToLowerInvariant().Split('x');
        if (p.Length == 2 &&
            double.TryParse(p[0], out var w) &&
            double.TryParse(p[1], out var h) &&
            w > 400 && h > 300)
        {
            _w = w; _h = h;
        }
        else Log("忽略非法 --size：" + s);
    }

    private void SetupTray()
    {
        var icon = LoadBrandIcon();
        _tray = new WinForms.NotifyIcon
        {
            Icon = icon,
            Text = "GTA6Box 中文配置台",
            // 门禁模式不显示托盘图标：老板屏幕上不能多出任何 GTA6Box 痕迹（菜单/图标对象仍建，断言要用）
            Visible = Environment.GetEnvironmentVariable("GTA6BOX_UITEST") is null,
        };
        TrayHasIcon = icon is not null;

        // 菜单与旧壳口径一致（打开 / 启动游戏 / 关闭游戏 / 检查更新 / 退出），不引入新概念。
        // 「键位提示」不做：它要读写 LARP_PROMPTS，而那个键没有 env_ 前缀、已被当死键清掉，
        // 要做必须走带 env_ 前缀的通道并单独确认语义。
        _trayRunner.Gate = () => Pages.Authorization.Current == Pages.AuthState.Active;
        _trayRunner.GateMessage = Pages.Authorization.BannerText;
        _trayRunner.Changed += () =>
        {
            if (_window is not null) Pages.ShellStatus.Note("托盘 · " + _trayRunner.Message);
        };

        _trayMenu = new WinForms.ContextMenuStrip();
        _trayMenu.Items.Add(MenuItem("打开主界面", ShowMain));
        _miLaunch = MenuItem("启动游戏", TrayLaunch);
        _trayMenu.Items.Add(_miLaunch);
        _miStop = MenuItem("关闭游戏", TrayStopGame);
        _trayMenu.Items.Add(_miStop);
        _trayMenu.Items.Add(MenuItem("检查更新", ShowUpdate));
        _trayMenu.Items.Add(new WinForms.ToolStripSeparator());
        _trayMenu.Items.Add(MenuItem("退出", ExitApp));

        // 每次弹菜单前按当前状态刷新：未激活/阻断时「启动游戏」置灰并把原因挂 tooltip，
        // 没有游戏在跑时「关闭游戏」置灰。不做"点了再回一句"，点不动的项就该是灰的。
        _trayMenu.Opening += (_, _) => RefreshTrayMenu();
        RefreshTrayMenu();

        // 左键单击 = 显示并前置；双击同一个动作（不做成一单一双两套行为）
        _tray.ContextMenuStrip = _trayMenu;
        _tray.MouseClick += (_, ev) => { if (ev.Button == WinForms.MouseButtons.Left) ShowMain(); };
        _tray.DoubleClick += (_, _) => ShowMain();

        TrayMenuItems = _trayMenu.Items.OfType<WinForms.ToolStripMenuItem>().Select(i => i.Text ?? "").ToList();
    }

    /// <summary>刷新托盘菜单可用态（弹菜单前 + 状态变化时）。</summary>
    public void RefreshTrayMenu()
    {
        // 启动游戏：只有已激活（S1）才可点；S0/S2/S3 置灰并给原因
        var auth = Pages.Authorization.Current;
        bool canLaunch = auth == Pages.AuthState.Active;
        TrayLaunchEnabled = canLaunch;
        TrayLaunchReason = canLaunch ? "" : Pages.Authorization.BannerText;
        if (_miLaunch is not null)
        {
            _miLaunch.Enabled = canLaunch;
            _miLaunch.ToolTipText = canLaunch ? "启动游戏" : TrayLaunchReason;
        }

        bool running = Pages.LaunchRunner.LarpRunning();
        if (_miStop is not null)
        {
            _miStop.Enabled = running;
            _miStop.ToolTipText = running ? "结束游戏进程（与旧壳同语义：直接关）" : "游戏没在运行";
        }
    }

    /// <summary>托盘「启动游戏」：走同一套 LaunchRunner（有 larp 在跑就直接返回，不会再起一份）。</summary>
    private void TrayLaunch()
    {
        _trayInvoked.Add("启动游戏");
        _trayRunner.GateMessage = Pages.Authorization.BannerText;
        _trayRunner.Start(_root, Pages.RuntimeSetup.GameDir(_root));
    }

    /// <summary>
    /// 托盘「关闭游戏」：结束 larp 进程。
    /// **不做二次确认**——与旧壳同语义（菜单里点「关闭游戏」就是关），
    /// 多加一层弹窗反而和旧壳不一致；游戏进度以它自己的存档为准。
    /// </summary>
    private void TrayStopGame()
    {
        _trayInvoked.Add("关闭游戏");
        try
        {
            foreach (var name in new[] { "vodka", "larp" })
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
                {
                    try { p.Kill(true); } catch { }
                }
            }
        }
        catch { }
        if (_window is not null) Pages.ShellStatus.Note("托盘 · 已结束游戏进程");
        RefreshTrayMenu();
    }

    private static WinForms.ToolStripMenuItem MenuItem(string text, Action onClick)
        => new(text, null, (_, _) => onClick());

    /// <summary>
    /// 图标：优先 pack URI 里的 Assets\app.ico（真头像，9 个尺寸含 16×16 与 32×32），退到 exe 自身图标。
    /// 视觉资源归 ui设计师 统一管——之前那个坏 ico（解不出图形）已整体删除。
    /// </summary>
    private static System.Drawing.Icon? LoadBrandIcon()
    {
        try
        {
            var res = GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (res is not null) return new System.Drawing.Icon(res.Stream, new System.Drawing.Size(16, 16));
        }
        catch { }
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var ico = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                if (ico is not null) return new System.Drawing.Icon(ico, new System.Drawing.Size(16, 16));
            }
        }
        catch { }
        return null;
    }

    /// <summary>显示并前置主界面（托盘左键 / 双击 / 菜单第一项都走这里）。</summary>
    public void ShowMain()
    {
        _trayInvoked.Add("打开主界面");
        var w = _window;
        if (w is null) return;
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
        WindowRounding.BringToFront(w);
    }

    /// <summary>托盘「检查更新」：直接切到更新页，不在这里另起一套网络逻辑。</summary>
    private void ShowUpdate()
    {
        _trayInvoked.Add("检查更新");
        _window?.Show();
        _window?.Activate();
        _window?.ShowUpdatePage();
    }

    /// <summary>门禁用：从外部验「退出走的是 ExitApp 这条路」（门禁态 ExitApp 只记录+return，不会真退）。</summary>
    internal void ExitForTest() => ExitApp();

    /// <summary>
    /// 托盘「退出」：真正结束进程（关窗只是收进托盘，退出只从这里走）。
    /// **`--tray` 常驻用户与手动点退出走的是同一个入口**——这里不接线，常驻用户永远不更新。
    /// </summary>
    private void ExitApp()
    {
        _trayInvoked.Add("退出");
        // 门禁模式下只记录，不然跑到一半进程没了、报告都写不出来
        if (!string.IsNullOrWhiteSpace(_selftestPath) || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GTA6BOX_UITEST")))
            return;

        // 换壳必须在 Shutdown **之前**起替换器：顺序反了，壳先没了、替换器还没起来就丢更新。
        TryHandOffSwap();
        Shutdown(0);
    }

    /// <summary>退出时把换壳交棒给替换器（仅当运行期已落 pending 标记）。失败不影响退出。</summary>
    private void TryHandOffSwap()
    {
        try
        {
            if (Pages.ShellUpdater.ReadPending(_root) is null) return;
            var target = Environment.ProcessPath ?? System.IO.Path.Combine(_root, "GTA6Box.exe");
            Pages.ShellUpdater.LaunchSwapper(_root, target);
        }
        catch { }
    }

    /// <summary>门禁回执：这一项有没有、能不能点、点了没有。</summary>
    public sealed record TrayInvoke(bool Found, bool Enabled, bool Clicked);

    /// <summary>
    /// 门禁调用：按名字点一个托盘菜单项（真走菜单项自己的 Click 通路）。
    /// 置灰的项**点不动**，与真实用户一致——不做"测试能绕过禁用"的后门。
    /// </summary>
    public TrayInvoke InvokeTrayItem(string text)
    {
        var item = _trayMenu?.Items.OfType<WinForms.ToolStripMenuItem>()
            .FirstOrDefault(i => i.Text == text);
        if (item is null) return new TrayInvoke(false, false, false);
        if (!item.Enabled) return new TrayInvoke(true, false, false);
        item.PerformClick();
        return new TrayInvoke(true, true, true);
    }

    /// <summary>门禁：托盘图标的 32×32 渲染（用来跟 exe 图标逐像素比同源）。</summary>
    public static byte[] TrayIconPng()
    {
        try
        {
            var icon = (Current as App)?._tray?.Icon;
            if (icon is null) return Array.Empty<byte>();
            using var bmp = new System.Drawing.Bitmap(32, 32);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.Clear(System.Drawing.Color.Transparent);
                g.DrawIcon(icon, new System.Drawing.Rectangle(0, 0, 32, 32));
            }
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }
        catch { return Array.Empty<byte>(); }
    }

    /// <summary>
    /// 门禁：托盘图标**不是**系统默认图标，且确实有像素。
    /// 判法是把托盘图标与 `SystemIcons.Application` 各画到 16×16 上逐字节比——
    /// 光判"非 null"没用，之前默认值就是 SystemIcons.Application，看着"有图标"其实是系统空白图标。
    /// </summary>
    public static bool TrayIconIsNonDefault()
    {
        try
        {
            var icon = (Current as App)?._tray?.Icon;
            if (icon is null) return false;

            static byte[] Render(System.Drawing.Icon ic)
            {
                using var bmp = new System.Drawing.Bitmap(16, 16);
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.Clear(System.Drawing.Color.Transparent);
                    g.DrawIcon(ic, new System.Drawing.Rectangle(0, 0, 16, 16));
                }
                using var ms = new MemoryStream();
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                return ms.ToArray();
            }

            var mine = Render(icon);
            var def = Render(System.Drawing.SystemIcons.Application);
            if (mine.Length == def.Length && mine.SequenceEqual(def)) return false;   // 还是系统默认图标

            // 还得真有内容：16×16 里不透明像素至少 20 个（空白图标会被这条挡下）
            int ink = 0;
            using (var bmp = new System.Drawing.Bitmap(16, 16))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.Clear(System.Drawing.Color.Transparent);
                    g.DrawIcon(icon, new System.Drawing.Rectangle(0, 0, 16, 16));
                }
                for (int y = 0; y < 16; y++)
                    for (int x = 0; x < 16; x++)
                        if (bmp.GetPixel(x, y).A > 40) ink++;
            }
            return ink >= 20;
        }
        catch { return false; }
    }

    /// <summary>渲染根视觉并存 PNG；透明窗口先垫一层 --bg，避免圆角处出黑边/透明。</summary>
    private static void Capture(Window win, string path)
    {
        var root = (FrameworkElement)win.Content;
        root.UpdateLayout();

        int w = Math.Max(1, (int)Math.Round(root.ActualWidth));
        int h = Math.Max(1, (int)Math.Round(root.ActualHeight));

        var shot = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        shot.Render(root);

        var bg = (SolidColorBrush?)(win.Resources["B.Bg"] ?? win.TryFindResource("B.Bg")) ?? Brushes.Black;
        var composer = new DrawingVisual();
        using (var dc = composer.RenderOpen())
        {
            // 按窗口圆角裁一刀：DWM / SetWindowRgn 在屏幕上裁的就是这个 10px 圆角，
            // 导出图不裁就会显示直角，和用户看到的不是一个东西。
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), 10, 10));
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
            dc.DrawImage(shot, new Rect(0, 0, w, h));
            dc.Pop();
        }
        var final = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        final.Render(composer);

        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(final));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    // ── 自测：UIA 逐页 Invoke + 坐标命中测试 + 窗口合成状态 ────────────────
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint p);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowRgn(IntPtr hWnd, IntPtr hRgn);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder sb, int max);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect r);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint p);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint p);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; public NativePoint(int x, int y) { X = x; Y = y; } }

    /// <summary>跑完把 PASS/FAIL 写盘，退出码 = 失败条数。老板要求"别只看截图"，所以这里全走真实交互路径。</summary>
    private void RunSelfTest(string reportPath)
    {
        var lines = new List<string>();
        int fails = 0;
        void Check(string name, bool ok, string detail = "")
        {
            lines.Add((ok ? "PASS  " : "FAIL  ") + name + (detail.Length == 0 ? "" : "   → " + detail));
            if (!ok) fails++;
        }

        Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(700);          // 等首帧与圆角都落定
            var win = _window!;
            var hwnd = new WindowInteropHelper(win).Handle;

            for (int i = 0; i < 6; i++)
            {
                var btn = FindNavButton(win, "nav-" + i);
                if (btn is null) { Check($"nav-{i} 可被找到", false, "UIA 未定位到 AutomationId"); continue; }

                var peer = new ButtonAutomationPeer(btn);
                if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider inv)
                { Check($"nav-{i} 支持 Invoke 模式", false); continue; }

                try { inv.Invoke(); }                 // 与真人点击走同一条 Click 链路
                catch (Exception navEx)
                {
                    // 页面构造抛异常会被 CrashGuard 吃掉（Handled=true），断言只看得到"没切页"，
                    // 这里必须把异常本身记下来，否则永远查不到真正原因。
                    lines.Add($"INFO  nav-{i} Invoke 抛异常 {navEx.GetType().Name}: {navEx.Message}");
                }
                // **不许固定 delay 再读**：Select() 里要建页面，页面 Loaded 里还有活（体检/枚举/布局），
                // 固定 150ms 读到的是中间态——实测同一产物两次跑出 0 / 5 / 1 三种值，
                // 被当成"导航坏了"报上来一次。改成轮询等到位，超时才算失败。
                var swNav = System.Diagnostics.Stopwatch.StartNew();
                while (swNav.ElapsedMilliseconds < 3000 && win.CurrentIndex != i)
                    await Task.Delay(50);
                Check($"nav-{i} 点击后切页", win.CurrentIndex == i,
                      $"CurrentIndex={win.CurrentIndex}（等待 {swNav.ElapsedMilliseconds}ms）"
                      + $" Page={win.PageHostType} Title={win.PageTitleForTest}");
            }

            // 命中测试前把自己置顶：否则 WindowFromPoint 返回的是恰好压在上面的别的窗口，
            // 测出来是"别人的窗口"，与穿透/命中丢失无关。
            bool prevTopmost = win.Topmost;
            win.Topmost = true;
            WindowRounding.BringToFront(win);
            await Task.Delay(300);

            var pts = new[] { ("rail", new Point(28, 340)), ("内容区", new Point(620, 340)), ("底轨", new Point(640, 740)) };
            const int WM_NCHITTEST = 0x0084, HTCLIENT = 1;
            foreach (var (label, p) in pts)
            {
                var inputHit = win.InputHitTest(p);          // WPF 层：点在视觉树里有没有东西接
                var sp = win.PointToScreen(p);
                var cp = new NativePoint((int)sp.X, (int)sp.Y);
                ScreenToClient(hwnd, ref cp);
                long lp = ((long)(cp.Y & 0xFFFF) << 16) | (uint)(cp.X & 0xFFFF);
                long ht = SendMessage(hwnd, WM_NCHITTEST, IntPtr.Zero, new IntPtr(lp)).ToInt64();
                Check($"命中测试·{label}",
                      inputHit is not null && ht == HTCLIENT,
                      $"InputHitTest={inputHit?.GetType().Name ?? "null"}，WM_NCHITTEST={ht}（HTCLIENT={HTCLIENT}）");
            }
            win.Topmost = prevTopmost;

            // 真鼠标点击：SetCursorPos + mouse_event 产生一条与真人完全相同的输入，
            // 比 PostMessage 可信（posted 消息 WPF 会校验光标位置，容易被忽略）。
            // **但门禁壳被挪到屏幕外（Left=-20000）+ Opacity=0**：这时屏幕坐标点击会落到别的窗口或
            // 错位到相邻按钮上（实测点 nav-2 得到 CurrentIndex=3），所以这一条只在窗口可见时判分，
            // 屏幕外只记 INFO——不能用它给"门禁能不能点"下结论，UIA Invoke 那条才是判据。
            var target = FindNavButton(win, "nav-2");
            bool offscreenWindow = win.Left < -10000 || win.Opacity <= 0.01;
            if (target is not null && offscreenWindow)
            {
                lines.Add($"INFO  坐标点击 nav-2（门禁壳在屏幕外 / Opacity=0，鼠标坐标点击不适用，不计分）" +
                          $"CurrentIndex={win.CurrentIndex}");
            }
            else if (target is not null)
            {
                var c = target.TranslatePoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2), win);
                var spt = win.PointToScreen(c);

                bool hadCursor = GetCursorPos(out var prev);
                SetCursorPos((int)spt.X, (int)spt.Y);
                await Task.Delay(80);
                mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);   // LEFTDOWN
                await Task.Delay(40);
                mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);   // LEFTUP
                await Task.Delay(300);
                if (hadCursor) SetCursorPos(prev.X, prev.Y);

                Check("坐标点击 nav-2（性能）真能切页", win.CurrentIndex == 2, $"CurrentIndex={win.CurrentIndex}");
            }

            // 仅记录，不计分：WindowFromPoint 受桌面 z 序影响，测试机上常被浏览器的 Chromium 窗口压住
            {
                var sp = win.PointToScreen(new Point(28, 340));
                var at = WindowFromPoint(new NativePoint((int)sp.X, (int)sp.Y));
                var sb = new System.Text.StringBuilder(256);
                GetClassName(at, sb, sb.Capacity);
                GetWindowRect(hwnd, out var wr);
                lines.Add($"INFO  窗口坐标 self=0x{hwnd.ToInt64():X} rect=[{wr.Left},{wr.Top},{wr.Right},{wr.Bottom}]，" +
                          $"该点最上层 hwnd=0x{at.ToInt64():X} class='{sb}' fg=0x{GetForegroundWindow().ToInt64():X}（z 序相关，不计分）");
            }

            long ex = hwnd == IntPtr.Zero ? 0 : GetWindowLongPtr(hwnd, -20).ToInt64();
            Check("非 layered 窗口（硬件合成未被关闭）", (ex & 0x80000) == 0, "EXSTYLE=0x" + ex.ToString("X"));
            Check("根容器不透明可命中", win.RootSurface is { Background: SolidColorBrush }, "WinRoot.Background 必须是实色");

            // 圆角是系统层裁的：Win11 查 DWM 偏好、Win10 查窗口区域是否非矩形
            bool isWin11 = Environment.OSVersion.Version.Build >= 22000;
            if (isWin11)
            {
                int pref = -1;
                int hr = DwmGetWindowAttribute(hwnd, 33 /*DWMWA_WINDOW_CORNER_PREFERENCE*/, out pref, sizeof(int));
                Check("Win11 DWM 圆角=ROUND", hr == 0 && pref == 2, $"hr=0x{hr:X} preference={pref}（2=ROUND）");
            }
            else
            {
                int rgn = GetWindowRgn(hwnd, IntPtr.Zero);
                Check("Win10 窗口区域已裁圆角", rgn > 0, $"GetWindowRgn 返回 {rgn}（1=COMPLEXREGION 即已裁角，0=ERROR）");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
            File.WriteAllLines(reportPath, lines, new System.Text.UTF8Encoding(true));
            Log($"自测完成：{lines.Count - fails}/{lines.Count} 通过");
            Shutdown(fails);
        });
    }

    private static System.Windows.Controls.Button? FindNavButton(DependencyObject root, string automationId)
    {
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.Button b &&
                System.Windows.Automation.AutomationProperties.GetAutomationId(b) == automationId)
                return b;
            var found = FindNavButton(child, automationId);
            if (found is not null) return found;
        }
        return null;
    }

    private static void Log(string msg)
    {        try
        {
            var f = Path.Combine(Path.GetTempPath(), "gta6box-shell-wpf.log");
            // 带 BOM：团队用 PowerShell 5.1 默认 Get-Content 读日志，无 BOM 会按 GBK 乱码
            File.AppendAllText(f, DateTime.Now.ToString("HH:mm:ss") + "  " + msg + Environment.NewLine,
                new System.Text.UTF8Encoding(true));
        }
        catch { /* 日志失败不影响启动 */ }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 退出上报 running=false（旧壳同口径）：先报再拆托盘，发不出去也不拦退出
        if (!_gateMode) { try { Pages.ShellHeartbeat.StopAndReportExit(); } catch { } }
        try { Pages.UpdateScheduler.Stop(); } catch { }
        _tray?.Dispose();
        // 只有真正持有互斥的进程才能 Release，否则抛 ApplicationException
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch (ApplicationException) { }
        }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
