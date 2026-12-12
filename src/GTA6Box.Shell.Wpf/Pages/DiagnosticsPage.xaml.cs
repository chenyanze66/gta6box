using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace GTA6Box.Shell.Wpf.Pages;

public partial class DiagnosticsPage : UserControl
{
    /// <summary>安装根（由 PageFactory 注入），崩溃包与日志要走它。</summary>
    public string Root { get; set; } = "";

    public DiagnosticsPage()
    {
        InitializeComponent();
        // 体检结论与启动台共用同一个执行器：那边跑完，这边跟着刷新与时间戳
        Loaded += (_, _) => HealthRunner.Completed += OnHealthDone;
        Unloaded += (_, _) => HealthRunner.Completed -= OnHealthDone;
    }

    /// <summary>正在跑体检（同一把锁：连点只跑一次，按钮期间真禁用）。</summary>
    private bool _checking;

    public void Apply(UiSnapshot s)
    {
        TreeBinder.Replace(this, "会话 —　·　FPS —　·　帧时间 —　·　显存 1.4 / 11.9 GB",
            "会话 —　·　FPS —　·　帧时间 —　·　显存 " + s.VramText);
        TreeBinder.ReplaceSymbolRows(this, s.Health, "B.");
        TreeBinder.Replace(this, "还没有运行记录：启动一次游戏后这里会出现数据。", s.HistoryLine);
        SyncCheckedAt();
        SyncAdvanced();
        SyncCache();
    }

    // ── 缓存：自动检测、手动清理 ───────────────────────────────────
    private bool _measuring;

    /// <summary>先显示上次快照（标「测量中…」），再后台重量一次；主线程不等待。</summary>
    private void SyncCache()
    {
        var cached = CacheReport.LoadCached(Root);
        if (FindName("TxtCacheStatus") is TextBlock t0) t0.Text = CacheReport.StatusLine(cached);
        SyncCacheButton();
        if (_measuring) return;

        _measuring = true;
        _ = CacheReport.MeasureAsync(Root).ContinueWith(task =>
        {
            _measuring = false;
            if (task.Status != System.Threading.Tasks.TaskStatus.RanToCompletion) return;
            var snap = task.Result;
            CacheReport.Save(Root, snap);
            Dispatcher.Invoke(() =>
            {
                if (!IsLoaded) return;
                if (FindName("TxtCacheStatus") is TextBlock t) t.Text = CacheReport.StatusLine(snap);
                SyncCacheButton();
            });
        });
    }

    /// <summary>游戏在跑就只显示不可点（禁区：正在读的缓存不能删）。</summary>
    private void SyncCacheButton()
    {
        bool running = CacheReport.IsGameRunning();
        if (FindName("BtnCacheClean") is Button b) b.IsEnabled = !running;
        if (FindName("TxtCacheClean") is TextBlock t) t.Text = running ? "运行中不可清理" : "清理";
        if (FindName("TxtCacheHint") is TextBlock h) h.Text = running ? "游戏运行中，退出后再清理" : "";
    }

    /// <summary>清理只在用户点按钮 + 弹窗确认后执行；取消则一个文件都不动。</summary>
    private void OnCacheClean(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        if (CacheReport.IsGameRunning())
        {
            ShellStatus.Note("缓存清理：游戏运行中，退出后再清理");
            SyncCacheButton();
            return;
        }

        var snap = CacheReport.LoadCached(Root) ?? CacheReport.Measure(Root);
        long before = snap.TotalBytes;
        long reclaim = snap.ReclaimableBytes;

        ShellDialog.Show(owner, "清理缓存",
            new (string, string)[]
            {
                ("清理前", CacheReport.Human(before)),
                ("可释放", CacheReport.Human(reclaim)),
            },
            $"清理会释放约 {CacheReport.Human(reclaim)}，下次进游戏要重新编译着色器，前 5–12 分钟会更卡。确定清理吗？",
            new (string, Action?, bool)[]
            {
                ("确定清理", () => DoClean(before), false),
                ("取消", null, true),
            });
    }

    private void DoClean(long before)
    {
        var r = CacheCleanup.Run(Root, confirmed: true);
        if (!r.Ran)
        {
            ShellStatus.Note("缓存清理未执行：" + (r.Refused ?? "未知原因"));
            return;
        }
        SyncCache();
        ShellStatus.Note($"已释放 {CacheReport.Human(r.Freed)}（{CacheReport.Human(before)} → {CacheReport.Human(r.AfterBytes)}）");
    }

    /// <summary>高级（实验性）：值胶囊显示当前生效值，下面一行写这个档的取舍。</summary>
    private void SyncAdvanced()
    {
        var v = AdvancedOptions.Read(Root);
        if (FindName("VtAdvPipeline") is TextBlock t) t.Text = AdvancedOptions.Label(v) + " ▾";
        if (FindName("TxtAdvHint") is TextBlock h)
            h.Text = v == "off"
                ? "当前不启用：引擎按原样阻塞等待，最稳但卡顿尖峰最明显。"
                : $"当前 {AdvancedOptions.Label(v)}：{AdvancedOptions.Hint(v)}。";
    }

    /// <summary>点值胶囊 → 选档 → 立刻写 launch-overrides.json → 强制回读 → 刷新显示。</summary>
    private void OnAdvPipeline(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        var cur = AdvancedOptions.Read(Root);
        ValuePopup.Show(btn, AdvancedOptions.Values, cur == "off" ? "off" : cur, v =>
        {
            var (ok, actual, why) = AdvancedOptions.Write(Root, v);
            SyncAdvanced();
            if (ok)
                ShellStatus.Note(v == "off"
                    ? "管线等待预算：已关闭（覆盖文件里这个键已删除）"
                    : $"管线等待预算：已写入 {AdvancedOptions.Label(v)} 并回读一致，重进游戏生效");
            else
                ShellStatus.Note($"管线等待预算：写入了 {AdvancedOptions.Label(v)}，但回读是「{AdvancedOptions.Label(actual)}」（{why}）");
        },
        label: AdvancedOptions.Label,
        hint: AdvancedOptions.Hint);
    }

    /// <summary>时间戳与启动台同源：取执行器记录的完成时间，没跑过就写「—」，不编时间。</summary>
    private void SyncCheckedAt()
    {
        if (FindName("VtCheckedAtDiag") is not TextBlock t) return;
        var at = HealthRunner.LastAt;
        t.Text = at == default ? "上次自检 —" : "上次自检 " + at.ToString("HH:mm");
    }

    /// <summary>诊断页「重新自检」：与启动台卡头那个走同一个执行器、同一把锁、同一份结论。</summary>
    private void OnRecheckDiag(object sender, RoutedEventArgs e)
    {
        if (_checking) return;
        RunRecheck();
    }

    private async void RunRecheck()
    {
        _checking = true;
        if (FindName("BtnRecheckDiag") is Button b) b.IsEnabled = false;
        if (FindName("TxtRecheckDiag") is TextBlock t) t.Text = "检测中…";
        if (FindName("VtCheckedAtDiag") is TextBlock at) at.Text = "上次自检 —";

        UiSnapshot snap = UiSnapshot.Empty;
        try { snap = await HealthRunner.RunAsync(Root, sync: false); }
        catch { snap = UiSnapshot.Empty; }

        _checking = false;
        if (!IsLoaded) return;
        TreeBinder.ReplaceSymbolRows(this, snap.Health, "B.");
        SyncCheckedAt();
        if (FindName("BtnRecheckDiag") is Button b2) b2.IsEnabled = true;
        if (FindName("TxtRecheckDiag") is TextBlock t2) t2.Text = "重新自检";
        ShellStatus.Note("自检完成 · " + snap.Summary);
    }

    /// <summary>启动台那边跑完时刷新本页（自己发起的那次由 RunRecheck 收尾，这里跳过以免刷两遍）。</summary>
    private void OnHealthDone(UiSnapshot snap, DateTime at)
    {
        if (_checking || !IsLoaded) return;
        TreeBinder.ReplaceSymbolRows(this, snap.Health, "B.");
        SyncCheckedAt();
        if (FindName("BtnRecheckDiag") is Button b) b.IsEnabled = true;
        if (FindName("TxtRecheckDiag") is TextBlock t) t.Text = "重新自检";
    }

    /// <summary>生成崩溃包：真打包 logs / 环境摘要 / 会话记录 → crashes\*.zip，完成后给路径与大小。</summary>
    /// <summary>闪退记录：扫日志与崩溃包按六条线归类，每条给「现象 → 建议」，结论写"建议"不写定论。</summary>
    private void OnCrashList(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var list = DiagChecks.Crashes(Root);
        if (list.Count == 0)
        {
            ShellDialog.Show(owner, "闪退记录",
                new (string, string)[] { ("记录", "没有") },
                "没有异常退出记录。真出问题时，这里会记下时间和原因。",
                new (string, Action?, bool)[] { ("我知道了", null, false) });
            ShellStatus.Note("闪退记录：没有记录");
            return;
        }
        var rows = list.Take(6).Select(c => (c.When + " · " + c.Kind, c.Advice)).ToList();
        ShellDialog.Show(owner, "闪退记录", rows,
            "以上是按日志特征给的建议，不是定论；同一现象可能有别的原因。",
            new (string, Action?, bool)[]
            {
                ("生成崩溃包", () => OnCrashPack(sender, e), true),
                ("我知道了", null, false),
            });
        ShellStatus.Note("闪退记录：" + list.Count + " 条");
    }

    /// <summary>日志分析：默认取最新日志，给「结论 / 依据 / 动作」三行 + 打开所在文件夹。</summary>
    /// <summary>日志分析：游戏日志优先，界面上说清正在分析哪份，可换下一份。</summary>
    private void OnLogAnalyze(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var files = DiagChecks.LogFiles(Root);
        if (files.Length == 0)
        {
            ShellDialog.Show(owner, "日志分析",
                new (string, string)[] { ("日志", "没有") },
                "还没有可分析的运行日志，启动一次游戏后再看。",
                new (string, Action?, bool)[] { ("我知道了", null, false) });
            ShellStatus.Note("日志分析：没有日志");
            return;
        }

        // 只有工具日志时不拿它下结论，直接说明并给下一步
        if (!DiagChecks.HasGameLog(Root))
        {
            ShellDialog.Show(owner, "日志分析",
                new (string, string)[]
                {
                    ("可用日志", files.Length + " 份（都是工具日志）"),
                    ("其中", Path.GetFileName(files[0])),
                },
                "当前只有工具日志，进入游戏后再来。",
                new (string, Action?, bool)[] { ("我知道了", null, false) });
            ShellStatus.Note("日志分析：只有工具日志");
            return;
        }

        _logIndex %= Math.Max(1, files.Length);
        var pick = files[_logIndex];
        var insight = DiagChecks.Analyze(pick);
        var rows = new List<(string, string)>
        {
            ("正在分析", insight.File),
            ("候选", (_logIndex + 1) + " / " + files.Length + " 份（游戏日志优先）"),
            ("结论", insight.Conclusion),
            ("依据", insight.Evidence),
            ("动作", insight.Action),
        };

        var actions = new List<(string, Action?, bool)>();
        if (files.Length > 1)
            actions.Add(("换下一份", () => { _logIndex = (_logIndex + 1) % files.Length; OnLogAnalyze(sender, e); }, true));
        actions.Add(("打开所在文件夹", () =>
        {
            try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + pick + "\""); }
            catch { }
        }, actions.Count == 0));
        actions.Add(("我知道了", null, false));

        ShellDialog.Show(owner, "日志分析", rows,
            "结论来自关键字特征匹配，是排查建议，不是定论。",
            actions);
        ShellStatus.Note("日志分析：" + insight.File + " · " + insight.Conclusion);
    }

    private int _logIndex;

    private void OnCrashPack(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var root = Root;
        var r = CrashPack.Build(root);
        if (!r.Ok)
        {
            HealthActions.Blocked(owner, "生成崩溃包", r.Message, "启动一次游戏产生日志后再来。");
            ShellStatus.Note("生成崩溃包：" + r.Message);
            return;
        }
        ShellDialog.Show(owner, "崩溃包已生成",
            new (string, string)[]
            {
                ("文件", System.IO.Path.GetFileName(r.Path)),
                ("大小", $"{r.Bytes / 1024.0:F1} KB"),
                ("内容", r.Files + " 个文件"),
            },
            "已放在安装目录的 crashes 文件夹里，可直接发给技术支持。",
            new (string, Action?, bool)[]
            {
                ("打开所在文件夹", () =>
                {
                    try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + r.Path + "\""); }
                    catch { }
                }, true),
                ("我知道了", null, false),
            });
        ShellStatus.Note("生成崩溃包：" + r.Message);
    }
}
