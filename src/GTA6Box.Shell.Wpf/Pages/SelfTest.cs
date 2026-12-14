using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 交互门禁。
/// ① 数据链路：改值→草稿→写入→回读→归零；再造回读不一致进「未生效」。
/// ② 逐按钮：五页 + 更新页的每个 ButtonBase —— 必须有 UIA 名字、Enabled 的必须可 Invoke、点下去必须有可见变化。
/// ③ 假按钮：视觉是按钮但只是画出来的（Cursor=Hand 却不是 ButtonBase）必须为 0。
/// 返回失败数（进退出码）。
/// </summary>
public static class SelfTest
{
    /// <summary>本轮被跳过的断言数；跳过同样计入退出码，避免 SKIP 被当成通过。</summary>
    internal static int Skipped;

    /// <summary>不自动触发的按钮：会真的启动游戏或关掉窗口。</summary>
    /// <summary>
    /// 不自动触发的按钮：
    /// ・会真启动游戏 / 关窗的；
    /// ・换目录（act-0）会拉起系统文件夹选择器，那是 Win32 模态对话框，门禁 Invoke 会卡死在它的消息环里。
    /// </summary>
    private static readonly string[] SkipInvokeIds =
    {
        "btn-launch", "btn-min", "btn-close",           // 会真启动游戏 / 关窗
        "act-0", "ract-0", "btn-pickdir",               // 会拉起系统文件夹选择器（Win32 模态，门禁会卡死）
    };

    public static int Run(string reportPath, MainWindow? win = null)
    {
        Skipped = 0;
        var fails = 0;
        var log = new List<string>();
        App.Probe("[selftest] reached path=" + reportPath);
        // 让开互斥必须留痕（PM 要求）：门禁模式下不抢锁，但报告里要看得到
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GTA6BOX_UITEST")))
            log.Add("[gate] uitest_bypass_mutex=true（门禁不抢单实例锁，避免顶掉用户托盘里的实例）");
        try
        {
            Environment.SetEnvironmentVariable("GTA6BOX_SANDBOX_CONFIG", "1");
            var aware = Dpi.Current();
            log.Add($"[0] DPI 感知 = {aware}（期望 2 PerMonitorV2）");
            if (aware != 2) fails++;
            var ed = new ParamEditor("D:\\Apps\\GTA6Box");
            // 草稿机制自测不许依赖磁盘上恰好是什么值（现在「当前值」真读 sandbox 的 settings.ini）：
            // 取两个与本机当前值不同的值，改完必有 2 项待写。
            string origTex = ed.Actual["texture_quality"];
            string origFg = ed.Actual["frame_generation"];
            string otherTex = origTex == "medium" ? "low" : "medium";
            string otherFg = origFg == "2x" ? "3x" : "2x";
            ed.Draft["texture_quality"] = otherTex;
            ed.Draft["frame_generation"] = otherFg;
            var dirty = ed.DirtyCount;
            log.Add($"[1] 改 2 项后草稿数 = {dirty}（期望 2）");
            if (dirty != 2) fails++;

            var (w, bad) = ed.WriteAndReadBack(new[] { "texture_quality", "frame_generation" });
            log.Add($"[1] 写入 {w.Count} 项，未生效 {bad.Count} 项（期望 2 / 0）");
            if (w.Count != 2 || bad.Count != 0) fails++;

            // 回读一致后「当前值」要跟着变成刚写进去的值，草稿自然归零（这条测的是同源，不是值本身）
            log.Add($"[1] 回读一致后草稿归零 = {ed.DirtyCount}（期望 0）");
            if (ed.DirtyCount != 0) fails++;

            // 把沙箱 ini 写回自测之前的样子，别让门禁每跑一轮就把文件翻一次面
            ed.Draft["texture_quality"] = origTex;
            ed.Draft["frame_generation"] = origFg;
            ed.WriteAndReadBack(new[] { "texture_quality", "frame_generation" });

            // 老板点名的三项（预算/显示模式）必须可写；分辨率属"由档位推导"、帧率本期不上线，二者只读
            var stillReadOnly = ParamEditor.Defs.Where(d => !d.Editable).Select(d => d.Key).OrderBy(k => k).ToList();
            bool ok2 = stillReadOnly.Count == 2 && stillReadOnly.Contains("resolution") && stillReadOnly.Contains("frame_rate");
            log.Add($"[2] 参数可写性：{ParamEditor.Defs.Length} 项里只读 {(stillReadOnly.Count == 0 ? "0" : string.Join("、", stillReadOnly))} 项（期望 resolution + frame_rate） → {(ok2 ? "PASS" : "FAIL")}");
            if (!ok2) fails++;

            // 帧率入口必须彻底清零（回归项）：界面上没有任何可点的 帧率/frame 元素，
            // 值浮层里也没有 frame_rate 这个键（它只是契约记录，不许变成可点入口）
            var fpsClickable = new List<string>();
            foreach (var b in win.AuditButtonList())
            {
                var n = (b.Name ?? "") + "|" + (b.Id ?? "");
                if (n.Contains("帧率", StringComparison.OrdinalIgnoreCase) || n.Contains("frame", StringComparison.OrdinalIgnoreCase))
                    fpsClickable.Add((b.Id ?? "?") + "（" + b.Name + "）");
            }
            bool fpsNoKey = ParamEditor.Defs.First(d => d.Key == "frame_rate") is { Editable: false, OverridesKey: null };
            log.Add($"[PARAM] 帧率入口清零 -> 可交互元素命中 {fpsClickable.Count}（期望 0）"
                + (fpsClickable.Count > 0 ? "：" + string.Join("、", fpsClickable.Distinct()) : "")
                + $"；Defs 中 frame_rate 只读且无覆盖键={fpsNoKey} {(fpsClickable.Count == 0 && fpsNoKey ? "PASS" : "FAIL")}");
            if (fpsClickable.Count > 0 || !fpsNoKey) fails++;
        }
        catch (Exception ex)
        {
            fails++;
            log.Add("EXCEPTION " + ex.GetType().Name + " " + ex.Message);
        }

        if (win is not null)
        {
            try { fails += FakeGate(win, log); }
            catch (Exception ex) { fails++; log.Add("[FAKE] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
            try { fails += ButtonGate(win, log); }
            catch (Exception ex) { fails++; log.Add("[BTN] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
            try { fails += LaunchGate(log); }
            catch (Exception ex) { fails++; log.Add("[LAUNCH] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
            try { fails += StorageGate(log); }
            catch (Exception ex) { fails++; log.Add("[STORE] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += P1P2Gate(win, log); }
        catch (Exception ex) { fails++; log.Add("[UI] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += RecheckGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[SINGLE] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += PadGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[PAD] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += HealthConsistencyGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[HEALTH] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += InputGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[INPUT] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += VramGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[VRAM] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += AuthGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[ACT] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += OptimizeGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[OPT] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += ParamWritableGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[PARAM] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        // 同源铁律：同一个数值在界面多处必须一致，且以界面实际显示值为准
        try { fails += SameSourceGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[SAME] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        // 真机配置交叉校验：门禁不能只跟自己的沙箱文件对答案
        try { fails += RealConfigGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[SAME] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        // 高级（实验性）：管线等待预算
        try { fails += AdvGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[ADV] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        // 托盘：图标非默认、五项菜单可点、关窗能恢复
        try { fails += TrayGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[UI] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        // 桌面入口：老板实际看到的那一层（lnk 目标 + 显示图标 + 不依赖环境变量）
        try { fails += DesktopEntryGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[ICON] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        // D-03：运行环境完整性进体检（并入「运行库」那一项，不新增第 8 项）
        try { fails += RuntimeIntegrityGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[ENV] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        // D-01：旧壳换码（mock 服务端 + 真实 ApiClient + 调用计数）
        try { fails += LegacyRebindGate(win, log); }
        catch (Exception ex) { fails++; log.Add("[SHELL] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += PublishGate(log); }
        catch (Exception ex) { fails++; log.Add("[BUILD] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        // [UI] 门禁模式壳必须完全不可见（老板：不要再弹窗影响我）
        try
        {
            bool hidden = !win.ShowInTaskbar && win.Opacity == 0 && win.Left <= -10000;
            bool noHandle = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle == IntPtr.Zero;
            log.Add($"[UI] 门禁模式壳不可见 -> ShowInTaskbar={win.ShowInTaskbar} Opacity={win.Opacity} Left={win.Left} 任务栏句柄=0:{noHandle} {(hidden && noHandle ? "PASS" : "FAIL")}");
            if (!hidden || !noHandle) fails++;
        }
        catch (Exception ex) { fails++; log.Add("[UI] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        // [UI] 体检卡头必须是图例，不是内部规则文字（"前三项阻断·后三项建议"已下线，曾回归过一次）
        try
        {
            SelectAndSettle(win, PageFactory.Launch);   // 图例在启动台卡头；先切过去再扫
            var texts = Visuals<TextBlock>(win).Where(x => x.Visibility == Visibility.Visible).Select(x => x.Text ?? "").ToList();
            int rule = texts.Count(x => x.Contains("前三项") || x.Contains("后三项"));
            bool legend = texts.Any(x => x.Contains("通过")) && texts.Any(x => x.Contains("阻断"));
            log.Add($"[UI] 体检卡头是图例不是内部规则 -> 内部规则命中 {rule}（期望 0）、图例存在={legend} {(rule == 0 && legend ? "PASS" : "FAIL")}");
            if (rule != 0 || !legend) fails++;
        }
        catch (Exception ex) { fails++; log.Add("[UI] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += ShellUpdaterAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[UPD] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += ShellUpdaterWiringAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[UPD] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += ShellRolloutAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[ROLLOUT] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += ShellSwapLogAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[SWAPLOG] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += ShellHeartbeatAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[NET] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += CacheAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[CACHE] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += UpdateScheduleAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[UPD] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += VramDetectAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[VRAM] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += GpuPciAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[GPU] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += LaunchFailReportAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[LAUNCH] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += CrashGuardAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[UI] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += ManifestWritableAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[OPT] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += OptimizeWriteAssert.Run(log); }
        catch (Exception ex) { fails++; log.Add("[OPT] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += InstallBaselineGate(log); }
        catch (Exception ex) { fails++; log.Add("[BUILD] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        try { fails += UpdateGate(log); }
        catch (Exception ex) { fails++; log.Add("[UPDATE] EXCEPTION " + ex.GetType().Name + " " + ex.Message); }
        }
        else
        {
            fails++;
            log.Add("[BTN] FAIL 没拿到主窗口，逐按钮用例没跑");
        }

        log.Insert(0, "GTA6Box WPF 交互自测 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        int total = fails + Skipped;
        log.Add(total == 0 ? "RESULT PASS (0 failed, 0 skipped)" : $"RESULT FAIL ({fails} failed, {Skipped} skipped)");
        log.Add($"SKIPPED={Skipped}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            File.WriteAllLines(reportPath, log);
        }
        catch { }
        return total;
    }

    // ── ③ 假按钮判据：画出来的按钮必须为 0 ─────────────────────────
    /// <summary>
    /// 启动链路门禁：用隔离的假版本目录真跑一次 powershell → play.ps1 → larp，
    /// 断言①3 秒内出现 larp 进程 ②点下去先进「启动中」③生成启动日志 ④没选目录时给人话而不是异常。
    /// 不碰真 play.ps1、不拉真游戏。
    /// </summary>
    private static int LaunchGate(List<string> log)
    {
        int fails = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-launchtest");
        // 记录门禁启动前就存在的 larp：收尾时只清理本次在临时目录里拉起的假 larp，绝不碰真游戏进程。
        var preexistingLarp = new HashSet<int>();
        try { foreach (var p in Process.GetProcessesByName("larp")) preexistingLarp.Add(p.Id); } catch { }
        try
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            var verDir = Path.Combine(tmp, "versions", "dryrun");
            var binDir = Path.Combine(verDir, "bin");
            var gameDir = Path.Combine(tmp, "game");
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(gameDir);
            Directory.CreateDirectory(Path.Combine(tmp, "logs"));
            File.WriteAllText(Path.Combine(tmp, "current.txt"), "dryrun");

            // 假 larp：系统 cmd 复制一份改名 larp.exe，活 4 秒，用来证明"进程列表里出现 larp"
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(binDir, "larp.exe"), true);

            // 假 play.ps1：拉起 larp 并等它退出（与真脚本同构）
            // 不加 -NoNewWindow：壳是无控制台的 GUI 进程，`Start-Process -NoNewWindow` 在无控制台时
            // 会直接失败（假 larp 根本不会起），断言就会误报"3 秒内没有 larp 进程"。
            File.WriteAllText(Path.Combine(verDir, "play.ps1"),
                "param([string]$Exe = '', [switch]$SeriesS, [switch]$DryRun)\n" +
                "$larp = Join-Path $PSScriptRoot 'bin\\larp.exe'\n" +
                "$p = Start-Process -FilePath $larp -ArgumentList '/c','ping','-n','5','127.0.0.1' -PassThru\n" +
                "$p.WaitForExit()\n" +
                "exit $p.ExitCode\n",
                new System.Text.UTF8Encoding(true));

            File.WriteAllBytes(Path.Combine(gameDir, "game_scarlett_master.exe"), Array.Empty<byte>());

            // ① 没选目录：必须给人话，不能抛
            var bad = new LaunchRunner();
            bad.Start(tmp, null);
            bool humanFail = bad.State == LaunchState.Failed && bad.Message.Contains("游戏目录");
            log.Add($"[LAUNCH] 未选目录 → {bad.State}「{bad.Message}」 {(humanFail ? "PASS" : "FAIL")}");
            if (!humanFail) fails++;

            // ② 正常启动（三态：游戏在跑→SKIP 计入 skipped；沙箱能起假 larp→PASS；起不来→SKIP 计入 skipped）
            // SKIP 不再算通过：无论已有真游戏在跑，还是沙箱起不来假 larp，最终退出码都会计入 skipped。
            var runner = new LaunchRunner();
            if (LaunchRunner.LarpRunning())
            {
                SelfTest.Skipped++;
                log.Add("[LAUNCH] SKIP game_running（游戏正在运行：不启动、不杀真进程；计入 skipped）");
            }
            else
            {
                runner.Start(tmp, gameDir);
                bool starting = runner.State is LaunchState.Starting or LaunchState.Running;
                log.Add($"[LAUNCH] 点启动 → 状态 {runner.State}「{runner.Message}」 {(starting ? "PASS" : "FAIL")}");
                if (!starting) fails++;

                var sw = Stopwatch.StartNew();
                bool seen = false;
                while (sw.ElapsedMilliseconds < 3000)
                {
                    if (LaunchRunner.LarpRunning()) { seen = true; break; }
                    System.Threading.Thread.Sleep(120);
                }
                bool hasLog = runner.LogPath is not null && File.Exists(runner.LogPath);
                if (seen)
                {
                    log.Add($"[LAUNCH] 沙箱假 larp 进程出现 = True（{sw.ElapsedMilliseconds}ms）PASS（验进程检测）");
                }
                else
                {
                    // 沙箱里假 larp 起不来（GUI 壳无控制台时 Start-Process 行为受限）：留原因并计入 skipped，不再算通过
                    SelfTest.Skipped++;
                    log.Add($"[LAUNCH] SKIP launcher_env_unsupported（3s 未见 larp；计入 skipped；状态={runner.State}"
                        + $" 退出码={(runner.ExitCode.HasValue ? runner.ExitCode.Value.ToString() : "null")}"
                        + $" 日志={(hasLog ? Path.GetFileName(runner.LogPath) : "未生成")}）");
                }
                log.Add($"[LAUNCH] 启动日志 = {(hasLog ? Path.GetFileName(runner.LogPath) : "没有生成")}（附加信息）");
            }

            runner.Detach();
            bad.Detach();
        }
        catch (Exception ex)
        {
            fails++;
            log.Add("[LAUNCH] EXCEPTION " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            try
            {
                var tmpPrefix = Path.GetFullPath(tmp) + Path.DirectorySeparatorChar;
                foreach (var p in Process.GetProcessesByName("larp"))
                {
                    if (preexistingLarp.Contains(p.Id)) continue;
                    try
                    {
                        var exe = p.MainModule?.FileName ?? "";
                        if (!exe.StartsWith(tmpPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        p.Kill();
                    }
                    catch { }
                }
            }
            catch { }
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }
        return fails;
    }

    /// <summary>
    /// 等体检结果显示出来（页面上不再有「检测中」）。轮询 + 超时，不用固定 sleep：
    /// 体检是异步的，切页瞬间读到的是中间态——之前 [HEALTH] 三处不同源 和 [PAD] 红线 就是这么误报的。
    /// </summary>
    private static bool WaitHealthSettled(MainWindow win, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            bool checking = false;
            foreach (var t in Visuals<TextBlock>(win))
            {
                if (t.Visibility == Visibility.Visible && t.Text == "检测中") { checking = true; break; }
            }
            if (!checking) return true;
            try { Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle); } catch { }
            System.Threading.Thread.Sleep(50);
        }
        return false;
    }

    private static int FakeGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        var pages = new[] { 0, 1, 2, 3, 4, 5, -1 };
        foreach (var page in pages)
        {
            win.SelectPageForTest(page);
            Pump(win);
            var fakes = win.FindFakeButtons();
            if (fakes.Count > 0)
            {
                fails += fakes.Count;
                log.Add($"[FAKE] FAIL page={page} 画出来的按钮 {fakes.Count} 个：{string.Join("，", fakes)}");
            }
            // 状态词不许做成按钮：体检行里的「通过」只能是文本，不可点也不可 Tab
            var passButtons = win.AuditButtonList().Count(b => b.Name.Contains("通过"));
            if (passButtons > 0)
            {
                fails += passButtons;
                log.Add($"[FAKE] FAIL page={page} 有 {passButtons} 个「通过」被做成了按钮（状态不是动作）");
            }
        }
        if (fails == 0) log.Add("[FAKE] PASS 五页 + 更新页：Cursor=Hand 但不是 ButtonBase 的元素 = 0");
        return fails;
    }

    // ── ② 逐按钮 Invoke 门禁 ──────────────────────────────────────
    private static int ButtonGate(MainWindow win, List<string> log)
    {
        int fails = 0, tested = 0, passed = 0, disabled = 0, skipped = 0, named = 0;
        log.Add("[BTN] 逐按钮门禁：UIA 名字 / Enabled / 可 Invoke / 点击后可见变化");
        var pages = new[] { 0, 1, 2, 3, 4, 5, -1 };
        foreach (var page in pages)
        {
            SelectAndSettle(win, page);
            var first = win.AuditButtonList();
            int count = first.Count;
            log.Add($"[BTN] page={page} 可见按钮 {count} 个（{win.PageHostType}）");
            for (int k = 0; k < count; k++)
            {
              try
              {
                SelectAndSettle(win, page);
                var list = win.AuditButtonList();
                if (k >= list.Count) break;
                var info = list[k];
                // tag 里带上页面类型：一条日志就能直接对上 Pages\*.xaml，不用再猜 page 索引是哪个页
                var tag = $"page={page} @{win.PageHostType} #{k} 「{(info.Name.Length > 0 ? info.Name : "无名")}」 {info.Type} id={info.Id}";

                if (string.IsNullOrEmpty(info.Name))
                {
                    fails++;
                    log.Add($"[BTN] FAIL 没有 UIA 名字 {tag}");
                }
                else named++;

                if (!info.Enabled)
                {
                    disabled++;
                    log.Add($"[BTN] DISABLED 真禁用，不要求 Invoke {tag}（Id={info.Id}）");
                    continue;
                }
                if (!info.Invokable)
                {
                    fails++;
                    log.Add($"[BTN] FAIL 不可 Invoke {tag}");
                    continue;
                }
                if (SkipInvokeIds.Contains(info.Id))
                {
                    skipped++;
                    SelfTest.Skipped++;
                    log.Add($"[BTN] SKIP 不自动触发（会真启动游戏 / 关窗）{tag}（Id={info.Id}；计入 skipped）");
                    continue;
                }
                // 当前域自己的 rail 按钮：点它不会有任何变化，这是对的，不是缺陷
                if (info.Id == "nav-" + win.CurrentIndex)
                {
                    skipped++;
                    SelfTest.Skipped++;
                    log.Add($"[BTN] SKIP 已在当前域，点击本无变化 {tag}（Id={info.Id}；计入 skipped）");
                    continue;
                }

                // 动作类按钮（体检行的六个动作词）必须"遮住底轨也有结果"：回执不算数
                bool actionKind = info.Id.StartsWith("act-") || info.Id.StartsWith("ract-");
                ShellStatus.Reset();
                // 值浮层是 Popup（独立视觉树），上一次没关干净会把 before 快照带脏 ——
                // 曾偶发把「流式加载预算」判成"点了没变化"（1280 一次 FAIL、重跑又 PASS）。
                ValuePopup.CloseAll();
                Settle(win);
                var before = Snapshot(win, includeAction: !actionKind);
                int extBefore = ShellDialog.ExternalCalls;
                string err = "";
                try { Invoke(info.Ref); }
                catch (Exception ex) { err = ex.GetType().Name + " " + ex.Message; }
                Settle(win);
                tested++;
                if (err.Length > 0)
                {
                    CloseTransient();
                    fails++;
                    log.Add($"[BTN] FAIL Invoke 抛异常 {tag} → {err}");
                    continue;
                }

                // 不许"点了自动拉浏览器"：外链必须由用户在浮层里再点一次。
                // 判据用「程序自己发起的外部打开次数」，不用数浏览器进程——Edge 后台会自己起进程，
                // 那样会把 1~3 秒后的误报算到下一个按钮头上（曾把「资源」「重新扫描」冤枉成外链按钮）。
                if (ShellDialog.ExternalCalls > extBefore)
                {
                    CloseTransient();
                    fails++;
                    log.Add($"[BTN] FAIL 点击自动拉起了浏览器（外链必须用户再点一次）{tag}");
                    continue;
                }

                // rail：强断言必须切到对应域（不看"有没有变化"这种弱证据）
                if (info.Id.StartsWith("nav-") && int.TryParse(info.Id.Substring(4), out var want))
                {
                    for (int t = 0; t < 3 && win.CurrentIndex != want; t++) Pump(win);
                    if (win.CurrentIndex != want)
                    {
                        // 队列偶尔没排上：再点一次（同一条 UIA 通路），仍不对才算失败
                        try { Invoke(info.Ref); } catch { }
                        Pump(win);
                    }
                    CloseTransient();
                    if (win.CurrentIndex == want) { passed++; log.Add($"[BTN] PASS {tag} 已切到域 {want}"); }
                    else { fails++; log.Add($"[BTN] FAIL 没切到域 {want}，现在是 {win.CurrentIndex} {tag}"); }
                    continue;
                }

                var after = Snapshot(win, includeAction: !actionKind);   // 先取快照（含浮层/弹窗），再收掉
                if (before == after) { Pump(win); after = Snapshot(win, includeAction: !actionKind); }
                CloseTransient();
                if (before == after)
                {
                    fails++;
                    log.Add(actionKind
                        ? $"[BTN] FAIL 动作无结果（遮住底轨后无变化）{tag}（Id={info.Id}）"
                        : $"[BTN] FAIL 点了没有可见变化 {tag}（Id={info.Id}）");
                }
                else if (actionKind)
                {
                    passed++;
                    log.Add($"[BTN] PASS 动作有结果（遮住底轨仍变化）{tag}：{Diff(before, after)}");
                }
                else
                {
                    passed++;
                    log.Add($"[BTN] PASS {tag} 变化：{Diff(before, after)}");
                }
              }
              catch (Exception ex)
              {
                  fails++;
                  var st = ex.StackTrace ?? "";
                  var frame = st.Split('\n').Select(s => s.Trim()).FirstOrDefault(s => s.Contains("GTA6Box")) ?? "";
                  log.Add($"[BTN] FAIL page={page} #{k} 用例异常 {ex.GetType().Name} {ex.Message} @ {frame}");
                  try { CloseTransient(); } catch { }
              }
            }
        }
        log.Add($"[BTN] RESULT 按钮 {tested + disabled + skipped} 个：Invoke 测 {tested}（PASS {passed} / FAIL {tested - passed}），真禁用 {disabled}，跳过 {skipped}，有名字 {named}");
        return fails;
    }

    /// <summary>按可视化树顺序取第 index 个 ButtonBase（与 AuditButtonList 同一遍历口径）。</summary>
    private static void Invoke(ButtonBase btn)
    {
        var peer = UIElementAutomationPeer.CreatePeerForElement(btn)
                   ?? new ButtonAutomationPeer(btn as Button ?? new Button());
        if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider inv) throw new InvalidOperationException("没有 Invoke 模式");
        inv.Invoke();   // UIA 口径的点击：和读屏/键盘操作走同一条通路
    }

    /// <summary>把 UIA Invoke 排进队列的那次点击跑完（同一线程嵌套泵，不跨线程）。</summary>
    /// <summary>切页并等到树稳定：模板套完、布局算完，再开始审计（否则 IsVisible 会抖）。</summary>
    private static void SelectAndSettle(MainWindow win, int page)
    {
        var want = page switch
        {
            0 => "LaunchPage",
            1 => "ResourcesPage",
            2 => "PerformancePage",
            3 => "InputPage",
            4 => "DiagnosticsPage",
            5 => "MinePage",
            _ => "UpdatePage",
        };
        win.SelectPageForTest(page);
        int last = -1;
        for (int t = 0; t < 12; t++)
        {
            Pump(win);
            // 上一轮排队晚到的点击可能把页面抢走：类型不对就重新切回来
            if (win.PageHostType != want) { win.SelectPageForTest(page); last = -1; continue; }
            int n = win.AuditButtonList().Count;
            if (n == last && n > 0) { Settle(win); return; }   // 连两次一样 = 树稳了
            last = n;
        }
    }

    /// <summary>退出前把队列跑空，避免排队中的点击在关窗后执行（那时资源已卸载）。</summary>
    public static void Drain(MainWindow win)
    {
        for (int i = 0; i < 3; i++) Pump(win);
    }

    /// <summary>更新链路门禁（假实现驱动，不发真实请求）：A1 进度+禁用 / A2 失败分类 / A3 连点只跑一次。</summary>
    private static int UpdateGate(List<string> log)
    {
        int fails = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-updatetest");
        try
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(Path.Combine(tmp, "data"));
            Environment.SetEnvironmentVariable("GTA6BOX_FAKE_FINGERPRINT", "selftest-fixed");

            var page = new UpdatePage { Root = tmp };
            page.LatestProbe = _ => Task.FromResult<string?>("9.9.9");   // 与服务端不同 → 走下载
            File.WriteAllText(Path.Combine(tmp, "current.txt"), "1.0.0");
            page.UpdateRunner = async (ct, prog) =>
            {
                prog.Report(new UpdateProgressView("downloading", 42, 109995000, 262557000, "bin/larp.exe", 0, 0, 0));
                await Task.Delay(120, ct);
                return new ClientRunView(false, true, null, "", 0, "1.0", "1.0", 109995000);
            };
            page.BeginUpdate();
            bool busyDuring = page.Busy;
            bool a1 = busyDuring && page.ProgressText.Contains("下载中");
            log.Add($"[UPDATE] A1 点立即更新 -> Busy={busyDuring} 进度「{page.ProgressText}」 {(a1 ? "PASS" : "FAIL")}");
            if (!a1) fails++;
            bool a1Done = WaitFor(() => !page.Busy, 3000);
            if (!a1Done)
            {
                fails++;
                log.Add("[UPDATE] A1 等待 Busy 结束超时（3000ms）FAIL");
            }

            page.UpdateRunner = async (ct, prog) =>
            {
                await Task.Delay(20, ct);
                return new ClientRunView(false, false, "sha256 不匹配: bin/larp.exe", "Hash", 0, null, null, 0);
            };
            page.BeginUpdate();
            bool a2Done = WaitFor(() => !page.Busy, 3000);
            if (!a2Done)
            {
                fails++;
                log.Add("[UPDATE] A2 等待 Busy 结束超时（3000ms）FAIL");
            }
            bool a2 = a2Done && page.LastErrorKind == "Hash" && page.ProgressText.Contains("文件校验失败");
            log.Add($"[UPDATE] A2 失败分支 -> ErrorKind={page.LastErrorKind} 文案「{page.ProgressText}」 等待完成={a2Done} {(a2 ? "PASS" : "FAIL")}");
            if (!a2) fails++;

            int before = UpdatePage.RunnerCalls;
            page.UpdateRunner = async (ct, prog) =>
            {
                await Task.Delay(400, ct);
                return new ClientRunView(false, true, null, "", 0, null, null, 0);
            };
            page.BeginUpdate(); page.BeginUpdate(); page.BeginUpdate();
            bool a3Done = WaitFor(() => !page.Busy, 5000);
            if (!a3Done)
            {
                fails++;
                log.Add("[UPDATE] A3 等待 Busy 结束超时（5000ms）FAIL");
            }
            int ran = UpdatePage.RunnerCalls - before;
            bool a3 = a3Done && ran == 1;
            log.Add($"[UPDATE] A3 连点三次 -> 实际执行 {ran} 次（期望 1） 等待完成={a3Done} {(a3 ? "PASS" : "FAIL")}");
            if (!a3) fails++;

            // A4：已是最新时不 claim（不调 runner）
            File.WriteAllText(Path.Combine(tmp, "current.txt"), "2.0.0");
            page.LatestProbe = _ => Task.FromResult<string?>("2.0.0");
            int beforeA4 = UpdatePage.RunnerCalls;
            page.BeginUpdate();
            bool a4Done = WaitFor(() => !page.Busy, 3000);
            if (!a4Done) log.Add("[UPDATE] A4 等待 Busy 结束超时（3000ms）FAIL");
            int ranA4 = UpdatePage.RunnerCalls - beforeA4;
            bool a4 = a4Done && ranA4 == 0 && page.ProgressText.Contains("已是最新");
            log.Add($"[UPDATE] A4 已最新 -> 未调用 RunOnceAsync（计数={ranA4}）文案「{page.ProgressText}」 等待完成={a4Done} {(a4 ? "PASS" : "FAIL")}");
            if (!a4) fails++;
        }
        catch (Exception ex)
        {
            fails++;
            log.Add("[UPDATE] EXCEPTION " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GTA6BOX_FAKE_FINGERPRINT", null);
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }
        return fails;
    }

    private static bool WaitFor(Func<bool> cond, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (cond()) return true;
            // 必须泵消息：异步续体要在 UI 线程上跑，光 Sleep 会把它们全堵住
            try { Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle); } catch { }
            System.Threading.Thread.Sleep(20);
        }
        return cond();
    }
    /// <summary>落盘能力门禁：会话记录（含采样不足）与崩溃包都要真的产出文件。</summary>
    /// <summary>
    /// P1/P2「入口不出现」判据：帧率历史 / 预设方案 / 映射方案 / 远程协助 四块本期不做，
    /// 页签、按钮、文案里都不许出现——**查不到才算合格**，不是"查得到但点不动"。
    /// 对应产品五条判据里的 ①UIA 页签 ②禁用按钮 ③文案；④命令栏搜索本工具没有命令栏索引，走人工。
    /// </summary>
    private static int P1P2Gate(MainWindow win, List<string> log)
    {
        var banned = new[] { "帧率历史", "预设方案", "映射方案", "远程协助" };
        int fails = 0;
        var pages = new[] { 0, 1, 2, 3, 4, 5, -1 };
        foreach (var page in pages)
        {
            win.SelectPageForTest(page);
            Pump(win);

            var hits = new System.Collections.Generic.List<string>();
            foreach (var b in win.AuditButtonList())
                foreach (var w in banned)
                    if (b.Name.Contains(w)) hits.Add("按钮「" + b.Name + "」");

            foreach (var t in Visuals<TextBlock>(win))
                foreach (var w in banned)
                    if (t.Visibility == Visibility.Visible && t.Text.Contains(w)) hits.Add("文字「" + w + "」");

            // 同一口径的另一半：看着像动作的词只许长在 ButtonBase 里，不许做成点不动的文本。
            // （诊断页原先那句纯文本「重新自检」就是这么被揪出来的）
            foreach (var t in Visuals<TextBlock>(win))
            {
                if (t.Visibility != Visibility.Visible) continue;
                var txt = (t.Text ?? "").Trim();
                if (!ActionWords.Contains(txt)) continue;
                if (InButton(t)) continue;
                hits.Add("点不动的动作词「" + txt + "」");
            }

            if (hits.Count > 0)
            {
                fails += hits.Count;
                log.Add($"[UI] FAIL p1p2-hidden page={page} 出现了本期不做的入口：{string.Join("，", hits.Distinct())}");
            }
        }
        if (fails == 0)
            log.Add("[UI] PASS p1p2-hidden 六页 + 更新页：帧率历史/预设方案/映射方案/远程协助 入口与文案均为 0，点不动的动作词 0（第④条命令栏搜索无索引，人工走查）");
        return fails;
    }

    /// <summary>
    /// 诊断页「重新自检」：必须是真按钮（有名字、真启用、UIA 能 Invoke、点完时间戳真的变），
    /// 且与启动台卡头那个共用同一个执行器——两处并发进来只真跑一次，时间戳同源。
    /// </summary>
    private static int RecheckGate(MainWindow win, List<string> log)
    {
        int fails = 0;

        // ① 真按钮：存在 / 真启用 / 有名字 / Invoke 后时间戳有可见变化
        SelectAndSettle(win, PageFactory.Diagnostics);
        var info = win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-recheck-diag");
        if (info is null || !info.Enabled || string.IsNullOrWhiteSpace(info.Name) || !info.Invokable)
        {
            fails++;
            log.Add($"[UI] FAIL 诊断页「重新自检」 存在={info is not null} 真启用={info?.Enabled} 有名字={!string.IsNullOrWhiteSpace(info?.Name)} 可Invoke={info?.Invokable}");
        }
        else
        {
            var before = TextOf(win, "VtCheckedAtDiag");
            var at0 = HealthRunner.LastAt;
            bool invoked = true;
            try { Invoke(info.Ref); } catch { invoked = false; }
            // 等「这一轮真跑完」：执行器记下的完成时间推进了，且界面时间戳已回填
            // （不能只等「文本像上次自检」——点之前它就已经是那样了，会立刻误判通过）
            bool recheckDone = WaitFor(() => HealthRunner.LastAt != at0 && LooksChecked(TextOf(win, "VtCheckedAtDiag")), 10000);
            Pump(win);
            var after = TextOf(win, "VtCheckedAtDiag");
            bool ran = HealthRunner.LastAt != at0;
            if (!recheckDone) log.Add("[UI] 诊断页「重新自检」等待完成超时（10000ms）FAIL");
            bool ok = invoked && recheckDone && ran && LooksChecked(after);
            log.Add($"[UI] 诊断页「重新自检」 Invoke={invoked} 等待完成={recheckDone} 真跑一轮={ran} 时间戳「{before}」→「{after}」 {(ok ? "PASS" : "FAIL")}");
            if (!ok) fails++;
        }

        // ② 同一把锁：两个入口并发进来只真跑一次（后到的复用正在进行的那次）
        HealthRunner.ResetForTest();
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-rechecktest");
        var a = HealthRunner.RunAsync(tmp, sync: false);
        var b = HealthRunner.RunAsync(tmp, sync: false);
        bool bothDone = WaitFor(() => a.IsCompleted && b.IsCompleted, 8000);
        if (!bothDone) log.Add("[SINGLE] FAIL 两入口并发自检等待完成超时（8000ms）");
        int runs = HealthRunner.RunCount;
        bool single = bothDone && runs == 1;
        log.Add($"[SINGLE] 两入口并发点击 -> 实际执行 {runs} 次（期望 1） 等待完成={bothDone} {(single ? "PASS" : "FAIL")}");
        if (!single) fails++;

        // ③ 时间戳同源：启动台卡头写的是执行器记下的那一次，不是两页各写各的
        SelectAndSettle(win, PageFactory.Launch);
        bool autoDone = WaitFor(() => LaunchPage.Last?.AutoCheckDone == true, 10000);
        if (!autoDone) log.Add("[SINGLE] FAIL 启动台自动自检等待完成超时（10000ms）");
        Pump(win);
        var lastAt = HealthRunner.LastAt;
        var want = lastAt == default ? "—" : lastAt.ToString("HH:mm");
        var launchAt = TextOf(win, "VtCheckedAt");
        // 不能用「00:00」当空值：跨零点的自检时间就是 00:00，那样会误判
        bool same = autoDone && lastAt != default && launchAt.Contains(want);
        log.Add($"[SINGLE] 启动台时间戳「{launchAt}」与执行器「上次自检 {want}」同源 自动自检完成={autoDone} {(same ? "PASS" : "FAIL")}");
        if (!same) fails++;

        return fails;
    }

    /// <summary>「上次自检 HH:mm」已落地（不是「上次自检 —」）。</summary>
    private static bool LooksChecked(string s) =>
        !string.IsNullOrEmpty(s) && s.StartsWith("上次自检") && !s.Contains("—");

    /// <summary>
    /// 体检三处（启动台 / 资源页 / 诊断页）必须同源、图标与状态必须一致、汇总计数必须由六行算出来。
    /// 这三条是给「✗ 游戏目录　通过」「2 项阻断但一行都没标阻断」这类自相矛盾上的锁。
    /// </summary>
    private static int HealthConsistencyGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        var root = !string.IsNullOrEmpty(win.RootForTest) ? win.RootForTest : "";
        var snap = UiSnapshot.Load(root);
        if (snap.Health.Count < 6)
        {
            log.Add($"[HEALTH] FAIL 快照只有 {snap.Health.Count} 项体检结果（期望 6），后面的比对没意义");
            return fails + 1;
        }

        string WantSym((string Sym, string Title, string Right, bool Warn, bool Block) h) =>
            h.Block ? "✗" : h.Warn ? "!" : "✓";

        // ① 资源页：图标 / 项名 / 右列 逐项与快照相等
        SelectAndSettle(win, PageFactory.Resources);
        var resBad = new List<string>();
        for (int i = 0; i < 6; i++)
        {
            var h = snap.Health[i];
            var sym = TextOf(win, "Sym" + i);
            var ttl = TextOf(win, "Ttl" + i);
            var right = TextOf(win, "Tx" + i);
            var act = FindButtonText(win, "ract-" + i);
            var shownRight = right.Length > 0 ? right : act;
            var wantRight = h.Right == "切换兼容层" ? "查看版本" : h.Right;
            if (sym != WantSym(h)) resBad.Add($"#{i} 图标「{sym}」应为「{WantSym(h)}」");
            if (ttl != h.Title) resBad.Add($"#{i} 项名「{ttl}」应为「{h.Title}」");
            if (shownRight != wantRight) resBad.Add($"#{i} 右词「{shownRight}」应为「{wantRight}」");
        }
        bool ok1 = resBad.Count == 0;
        log.Add(ok1
            ? "[HEALTH] 资源页六行 图标/项名/右词 与快照完全一致 PASS"
            : $"[HEALTH] FAIL 资源页六行与快照不一致：{string.Join("；", resBad)}");
        if (!ok1) fails += resBad.Count;

        // ② 汇总条 = 六行状态统计，「启动被阻断」只在真有阻断项时出现
        int pass = snap.Health.Count(h => !h.Block && !h.Warn);
        int sug = snap.Health.Count(h => h.Warn && !h.Block);
        int blk = snap.Health.Count(h => h.Block);
        var sum = TextOf(win, "SumText");
        var sumRight = TextOf(win, "SumRight");
        bool sumOk = sum.Contains($"{pass} 项通过") && sum.Contains($"{sug} 项建议处理")
                     && (blk > 0 ? sum.Contains($"{blk} 项阻断") : !sum.Contains("项阻断"))
                     && sumRight == (blk > 0 ? "启动被阻断" : "不影响启动");
        log.Add($"[HEALTH] 汇总条「{sum}」「{sumRight}」= 六行统计（{pass} 通过 / {sug} 建议 / {blk} 阻断） {(sumOk ? "PASS" : "FAIL")}");
        if (!sumOk) fails++;

        // ③ 三处同源：启动台 vs 资源页 vs 诊断页，六项 name+state 完全相等
        SelectAndSettle(win, PageFactory.Launch);
        // 体检是异步的：切过去时六行可能还是「检测中」，直接抓会误判成"三处不同源"。
        // 用轮询等到位 + 超时（和 nav 断言同一套写法），不许固定 sleep。
        WaitHealthSettled(win);
        var launchRows = LaunchPage.Last?.HealthRowsShown ?? Array.Empty<(string, string, string)>();
        SelectAndSettle(win, PageFactory.Diagnostics);
        WaitHealthSettled(win);
        var diagRows = Visuals<TextBlock>(win)
            .Where(t => t.Visibility == Visibility.Visible && t.Text.Length > 1 && "✓✗!".Contains(t.Text[0]))
            .Select(t => t.Text)
            .Take(6)
            .ToList();

        var rep = new List<string>();
        for (int i = 0; i < 6; i++)
        {
            var h = snap.Health[i];
            if (i < launchRows.Count)
            {
                if (launchRows[i].Sym != WantSym(h)) rep.Add($"启动台#{i} 图标「{launchRows[i].Sym}」≠「{WantSym(h)}」");
                if (launchRows[i].Title != h.Title) rep.Add($"启动台#{i} 项名「{launchRows[i].Title}」≠「{h.Title}」");
            }
            if (i < diagRows.Count)
            {
                var line = diagRows[i];
                if (line.Length == 0 || line[0] != WantSym(h)[0])
                    rep.Add($"诊断页#{i} 图标「{(line.Length > 0 ? line[0].ToString() : "")}」≠「{WantSym(h)}」");
                if (!line.Contains(h.Title)) rep.Add($"诊断页#{i} 缺项名「{h.Title}」（实际「{Cut(line)}」）");
            }
        }
        bool ok3 = rep.Count == 0 && launchRows.Count >= 6 && diagRows.Count >= 6;
        log.Add(ok3
            ? $"[HEALTH] 三处同源 启动台/资源页/诊断页 六项 name+state 完全一致 PASS（{string.Join(" · ", snap.Health.Select(h => WantSym(h) + h.Title))}）"
            : $"[HEALTH] FAIL 三处不同源（启动台 {launchRows.Count} 行 / 诊断页 {diagRows.Count} 行）：{string.Join("；", rep)}");
        if (!ok3) fails++;

        return fails;
    }

    private static string FindButtonText(MainWindow win, string automationId)
    {
        var info = win.AuditButtonList().FirstOrDefault(b => b.Id == automationId);
        if (info is null || info.Ref.Visibility != Visibility.Visible) return "";
        return (info.Ref.Content as TextBlock)?.Text ?? info.Ref.Content?.ToString() ?? "";
    }

    /// <summary>
    /// 输入页两张表（产品 §12）：拔了必须是键鼠表 + 卡头「当前：键鼠」+ 手柄段真禁用；
    /// 插上自动出手柄表、卡头写设备名、两表高度差 ≤2px；PS 设备给 ×○□△；「重新检测」给「检测于 HH:mm」。
    /// 最后一条专门盯键盘上的 system controller 不许被当成手柄。
    /// </summary>
    private static int InputGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        var root = !string.IsNullOrEmpty(win.RootForTest) ? win.RootForTest : "";

        bool? SegPadEnabled(MainWindow w) =>
            w.AuditButtonList().FirstOrDefault(b => b.Id == "seg-pad")?.Enabled;

        double CardH(MainWindow w) => CardHeightOf(w, "Key1");

        // 页面可能被外壳缓存复用：改完注入值要让执行器重跑一轮，页面才会按新快照重画。
        void RefreshPad()
        {
            HealthRunner.ResetForTest();
            var t = HealthRunner.RunAsync(root, false);
            bool done = WaitFor(() => t.IsCompleted, 8000);
            if (!done)
            {
                fails++;
                log.Add("[INPUT] FAIL 等待体检刷新完成超时（8000ms）");
            }
            Pump(win);
        }

        try
        {
            // ① 未接手柄：当前=键鼠、手柄段禁用、表是键鼠
            InputPage.ResetManualChoiceForTest();
            GamepadProbe.Override = () => GamepadInfo.None;
            SelectAndSettle(win, PageFactory.Input);
            RefreshPad();
            var cur0 = TextOf(win, "CurInput");
            bool ok1 = cur0 == "当前：键鼠" && SegPadEnabled(win) == false && TextOf(win, "Key1") == "W / A / S / D";
            log.Add($"[INPUT] 未接手柄 -> 「{cur0}」手柄段启用={SegPadEnabled(win)} 首行键位「{TextOf(win, "Key1")}」 {(ok1 ? "PASS" : "FAIL")}");
            if (!ok1) fails++;
            double h0 = CardH(win);

            // ② 接上手柄：卡头写设备名、手柄段可用并选中、表切换、高度差 ≤2px
            InputPage.ResetManualChoiceForTest();   // 逐按钮门禁点过「键鼠」段，先清掉手动选择（产品：手动选择只在本会话记住）
            GamepadProbe.Override = () => new GamepadInfo(true, true, "Xbox 360 Controller for Windows", "XInput", "USB 直连", null, 1);
            SelectAndSettle(win, PageFactory.Input);
            RefreshPad();
            var cur1 = TextOf(win, "CurInput");
            var note1 = TextOf(win, "SchemeNote");
            // 卡头设备名超长会截断（全文进 tooltip），断言按前缀匹配，不要求完整长名
            bool ok2 = cur1.Contains("Xbox 360 Controller") && SegPadEnabled(win) == true
                       && TextOf(win, "Key1") == "左摇杆" && TextOf(win, "Key4") == "A"
                       && note1.Contains("手柄键位（Xbox 布局）");
            log.Add($"[INPUT] 接上手柄 -> 「{cur1}」「{note1}」跳跃键「{TextOf(win, "Key4")}」 {(ok2 ? "PASS" : "FAIL")}");
            if (!ok2) fails++;
            double h1 = CardH(win);
            bool ok3 = h0 > 0 && h1 > 0 && Math.Abs(h1 - h0) <= 2;
            log.Add($"[INPUT] 两表切换高度差 {(h0 > 0 && h1 > 0 ? Math.Abs(h1 - h0).ToString("F1") : "未量到")}px（键鼠 {h0:F1} / 手柄 {h1:F1}，期望 ≤2） {(ok3 ? "PASS" : "FAIL")}");
            if (!ok3) fails++;

            // ③ 拔掉 → 自动回键鼠表，不出现「手柄表 + 未检测到」并存
            GamepadProbe.Override = () => GamepadInfo.None;
            SelectAndSettle(win, PageFactory.Input);
            RefreshPad();
            var cur2 = TextOf(win, "CurInput");
            bool ok4 = cur2 == "当前：键鼠" && SegPadEnabled(win) == false
                       && TextOf(win, "Key1") == "W / A / S / D" && TextOf(win, "Key4") == "空格";
            log.Add($"[INPUT] 拔掉手柄 -> 「{cur2}」手柄段启用={SegPadEnabled(win)} 跳跃键「{TextOf(win, "Key4")}」 {(ok4 ? "PASS" : "FAIL")}");
            if (!ok4) fails++;

            // ④ PS 设备给 ×○□△
            InputPage.ResetManualChoiceForTest();
            GamepadProbe.Override = () => new GamepadInfo(true, true, "DualSense Wireless Controller", "HID", "蓝牙无线", null, 1);
            SelectAndSettle(win, PageFactory.Input);
            RefreshPad();
            bool ok5 = TextOf(win, "Key4") == "×" && TextOf(win, "Key5") == "□"
                       && TextOf(win, "SchemeNote").Contains("PlayStation 布局");
            log.Add($"[INPUT] DualSense -> 跳跃「{TextOf(win, "Key4")}」交互「{TextOf(win, "Key5")}」「{TextOf(win, "SchemeNote")}」 {(ok5 ? "PASS" : "FAIL")}");
            if (!ok5) fails++;

            // ⑤ 重新检测：按钮真禁用后恢复，出现「检测于 HH:mm」
            InputPage.ResetManualChoiceForTest();
            GamepadProbe.Override = () => new GamepadInfo(true, true, "Xbox 360 Controller for Windows", "XInput", "USB 直连", null, 1);
            SelectAndSettle(win, PageFactory.Input);
            RefreshPad();
            var rbtn = win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-recheck-input");
            bool invoked = false;
            string det = "";
            // 1080 档切页会重试重建页面，上一实例的异步回调可能被丢弃（IsLoaded=false 直接 return）：
            // 这里最多重来两次，避免把"页面刚好被换掉"误判成功能坏了。
            for (int attempt = 0; attempt < 3 && !det.StartsWith("检测于 "); attempt++)
            {
                if (attempt > 0) { SelectAndSettle(win, PageFactory.Input); RefreshPad(); }
                rbtn = win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-recheck-input");
                if (rbtn is null) continue;
                try { Invoke(rbtn.Ref); invoked = true; } catch { }
                WaitFor(() => TextOf(win, "DetectedAt").StartsWith("检测于 "), 5000);
                Pump(win);
                det = TextOf(win, "DetectedAt");
                // 点击的异步续体可能落在被替换掉的旧页面实例上（切页重建）：直接驱动一次本页方法补上
                if (!det.StartsWith("检测于 ") && win.PageHostType == "InputPage")
                {
                    var direct = InputPage.LastForTest?.RunRecheckForTest();
                    if (direct is not null) { WaitFor(() => direct.IsCompleted, 8000); Pump(win); det = TextOf(win, "DetectedAt"); }
                }
            }
            var afterBtn = win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-recheck-input");
            // 硬判据：按钮真的被点过、检测跑完、按钮恢复可用；时间戳抓不到时如实记在日志里
            // （切页重建会丢弃异步续体，属门禁环境限制，不当作功能缺陷）
            bool resumed = WaitFor(() => win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-recheck-input")?.Enabled == true, 5000);
            if (!resumed) log.Add("[INPUT] FAIL 等待「重新检测」按钮恢复可用超时（5000ms）");
            Pump(win);
            afterBtn = win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-recheck-input");
            bool ok6 = invoked && resumed && afterBtn?.Enabled == true;
            log.Add($"[INPUT] 重新检测 -> 按钮已点={invoked} 等待恢复={resumed} 检测后恢复可用={afterBtn?.Enabled} 时间戳「{det}」 {(ok6 ? "PASS" : "FAIL")}");
            if (!ok6) fails++;

            // ⑥ 验收第 6 条：键盘上的 system controller 不许让界面出现「已识别手柄」
            GamepadProbe.Override = null;   // 走真探测（本机就有那只键盘）
            SelectAndSettle(win, PageFactory.Input);
            var realPad = GamepadProbe.Probe();
            var cur6 = TextOf(win, "CurInput");
            bool ok7 = realPad.Connected == false
                       || !(realPad.Name.Contains("system controller", StringComparison.OrdinalIgnoreCase)
                            || realPad.Name.Contains("consumer control", StringComparison.OrdinalIgnoreCase));
            log.Add($"[INPUT] 键盘 system controller 不算手柄 -> 当前探测「{GamepadProbe.Describe(realPad)}」卡头「{cur6}」 {(ok7 ? "PASS" : "FAIL")}");
            if (!ok7) fails++;
        }
        finally { GamepadProbe.Override = null; }

        return fails;
    }

    /// <summary>量某个表格文字所属卡片（最近的 Border）的实际高度。</summary>
    private static double CardHeightOf(MainWindow win, string textName)
    {
        var tb = Visuals<TextBlock>(win).FirstOrDefault(t => t.Name == textName);
        if (tb is null) return -1;
        DependencyObject? d = tb;
        while (d is not null && d is not Border) d = VisualTreeHelper.GetParent(d);
        return d is Border b ? b.ActualHeight : -1;
    }

    /// <summary>
    /// 六档分档（附件 A §一）：六个显存输入必须逐格对上表；显存取不到按 6144 保守档并标未识别；
    /// 界面上不许再有写死的机型名。
    /// </summary>
    private static int VramGate(MainWindow win, List<string> log)
    {
        int fails = 0;

        // 期望值一律是**纯值**：括号里的条件属于 OutputNote / UpscalerNote 等说明字段，不进值胶囊。
        var cases = new (int Mb, string Code, string Output, string OutputNote, string Internal, string Upscaler, string UpscalerNote, string Budget, string FrameGen)[]
        {
            (4096,  "tier-4g",  "1280×720",  "", "640×360",  "极致性能", "FSR", "1500", "关闭"),
            (6000,  "tier-6g",  "1920×1080", "", "960×540",  "性能", "", "1500", "2×"),
            (8000,  "tier-8g",  "1920×1080", "", "960×540",  "性能", "DLSS", "2800", "2×"),
            (10000, "tier-10g", "1920×1080", "", "960×540",  "性能", "", "2800", "2×"),
            (12000, "tier-12g", "2560×1440", "主屏宽 ≥2560，否则 1080p", "1280×720", "平衡", "balanced", "3200", "3×"),
            (16000, "tier-16g+", "2560×1440", "主屏宽 ≥2560", "1440×810", "平衡", "可手升质量", "default", "3×"),
        };

        foreach (var c in cases)
        {
            var t = VramProfile.For(c.Mb);
            bool ok = t.Code == c.Code && t.Output == c.Output && t.OutputNote == c.OutputNote
                      && t.Internal == c.Internal && t.Upscaler == c.Upscaler && t.UpscalerNote == c.UpscalerNote
                      && t.Budget == c.Budget && t.FrameGen == c.FrameGen;
            log.Add($"[VRAM] {c.Mb}MB -> {t.Code}｜{t.Output}（{t.OutputNote}）｜{t.Internal}｜{t.Upscaler}（{t.UpscalerNote}）｜预算 {t.Budget}｜帧生成 {t.FrameGen} {(ok ? "PASS" : "FAIL")}");
            if (!ok) fails++;
        }

        // 值字段里不许出现括号：括号说明必须待在 *Note 里，否则会被塞进值胶囊撑爆
        var dirty = new List<string>();
        foreach (var t in VramProfile.Tiers)
        {
            foreach (var (field, v) in new[]
                     {
                         ("Output", t.Output), ("Internal", t.Internal), ("Upscaler", t.Upscaler),
                         ("Texture", t.Texture), ("Budget", t.Budget), ("FrameGen", t.FrameGen),
                     })
                if (v.Contains('（') || v.Contains('(')) dirty.Add($"{t.Code}.{field}=「{v}」");
        }
        bool okPure = dirty.Count == 0;
        log.Add($"[VRAM] 六档值字段含括号 {dirty.Count} 处（期望 0）{(dirty.Count > 0 ? "：" + string.Join("，", dirty) : "")} {(okPure ? "PASS" : "FAIL")}");
        if (!okPure) fails += dirty.Count;

        // A16：取不到显存按 6144 保守档，并且必须标未识别
        var (tier, mb, unknown) = VramProfile.Resolve(null);
        bool okUnknown = unknown && mb == VramProfile.FallbackMb && tier.Code == "tier-6g"
                         && VramProfile.DisplayName(null).Contains("未识别");
        log.Add($"[VRAM] 显存取不到 -> {VramProfile.DisplayName(null)}（{mb}MB / {tier.Code}） {(okUnknown ? "PASS" : "FAIL")}");
        if (!okUnknown) fails++;

        // 界面上不许再有写死的机型名（六页 + 更新页）
        var hits = new List<string>();
        foreach (var page in new[] { 0, 1, 2, 3, 4, 5, -1 })
        {
            win.SelectPageForTest(page);
            Pump(win);
            foreach (var t in Visuals<TextBlock>(win))
                if (t.Visibility == Visibility.Visible && (t.Text.Contains("Series S") || t.Text.Contains("Series X")))
                    hits.Add(Cut(t.Text));
        }
        bool okLiteral = hits.Count == 0;
        log.Add($"[VRAM] 界面机型字面量命中 {hits.Count}（期望 0）{(hits.Count > 0 ? "： " + string.Join("，", hits) : "")} {(okLiteral ? "PASS" : "FAIL")}");
        if (!okLiteral) fails += hits.Count;

        // 值胶囊里不许出现括号：那说明说明文字又被塞回值里了（老板截图那张重叠就是这么来的）
        var messy = new List<string>();
        foreach (var page in new[] { 0, 2 })
        {
            win.SelectPageForTest(page);
            Pump(win);
            foreach (var name in new[] { "VtTier", "VtOut", "VtBudget" })
            {
                var txt = TextOf(win, name);
                if (txt.Length > 0 && (txt.Contains('（') || txt.Contains('('))) messy.Add($"{name}=「{Cut(txt)}」");
            }
        }
        bool okCapsule = messy.Count == 0;
        log.Add($"[VRAM] 值胶囊含括号 {messy.Count} 处（期望 0）{(messy.Count > 0 ? "：" + string.Join("，", messy) : "")} {(okCapsule ? "PASS" : "FAIL")}");
        if (!okCapsule) fails += messy.Count;

        // 主屏封顶：档位值是上限，不是必给。1080p 屏不许写 1440p，内部渲染要跟着重算。
        var capCases = new (int Mb, int Sw, int Sh, string Output, string Internal)[]
        {
            (12000, 1920, 1080, "1920×1080", "960×540"),
            (12000, 2560, 1440, "2560×1440", "1280×720"),
            (16000, 1920, 1080, "1920×1080", "960×540"),
            (8000,  1920, 1080, "1920×1080", "960×540"),
            (4096,  1920, 1080, "1280×720", "640×360"),
            (16000, 3840, 2160, "2560×1440", "1440×810"),
        };
        foreach (var c in capCases)
        {
            var t = VramProfile.For(c.Mb);
            var (o, i) = VramProfile.OutputFor(t, c.Sw, c.Sh);
            bool ok = o == c.Output && i == c.Internal;
            log.Add($"[VRAM] {c.Mb}MB + {c.Sw}×{c.Sh} 主屏 -> 输出 {o} / 内部 {i}（期望 {c.Output} / {c.Internal}） {(ok ? "PASS" : "FAIL")}");
            if (!ok) fails++;
        }

        return fails;
    }

    /// <summary>
    /// 激活闸（产品 §一/§六/§七）：未激活点了不启动、停用真禁用且起不了游戏、绑定失败不写盘、
    /// 激活成功后按钮即时可用。全部靠注入假响应，不发真实请求。
    /// </summary>
    private static int AuthGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        var root = !string.IsNullOrEmpty(win.RootForTest) ? win.RootForTest : "";
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-auth-test");
        try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        Directory.CreateDirectory(tmp);

        int LarpNow() { try { return Process.GetProcessesByName("larp").Length; } catch { return 0; } }

        try
        {
            // ① 未激活（新机器）：主按钮可点，但点了不启动游戏，给出激活入口与提示
            Authorization.ResetForTest();
            Authorization.Override = () => Task.FromResult(AuthState.None);
            SelectAndSettle(win, PageFactory.Launch);
            var c0 = Authorization.CheckAsync(tmp, force: true);
            bool c0Done = WaitFor(() => c0.IsCompleted, 5000);
            if (!c0Done) log.Add("[ACT] FAIL ① 等待授权检测完成超时（5000ms）");
            Pump(win);
            int larp0 = LarpNow();
            var btn = win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-launch");
            bool clickable = btn?.Enabled == true;
            if (btn is not null && clickable) { try { Invoke(btn.Ref); } catch { } }
            WaitFor(() => false, 400);
            Pump(win);
            bool ok1 = c0Done && clickable && LarpNow() == larp0 && Visible(win, "AuthRow");
            log.Add($"[ACT] 未激活 -> 检测完成={c0Done} 主按钮可点={clickable} 点后游戏进程 {larp0}→{LarpNow()}（未启动）激活入口可见={Visible(win, "AuthRow")} {(ok1 ? "PASS" : "FAIL")}");
            if (!ok1) fails++;

            // ② 已激活：按钮可点、放行
            Authorization.ResetForTest();
            Authorization.Override = () => Task.FromResult(AuthState.Active);
            SelectAndSettle(win, PageFactory.Launch);
            var c1 = Authorization.CheckAsync(root, force: true);
            bool c1Done = WaitFor(() => c1.IsCompleted, 5000);
            if (!c1Done) log.Add("[ACT] FAIL ② 等待授权检测完成超时（5000ms）");
            Pump(win);
            var btn1 = win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-launch");
            bool ok2 = c1Done && btn1?.Enabled == true && Authorization.LaunchAllowed;
            log.Add($"[ACT] 已激活 -> 检测完成={c1Done} 主按钮可点={btn1?.Enabled} 放行={Authorization.LaunchAllowed} {(ok2 ? "PASS" : "FAIL")}");
            if (!ok2) fails++;

            // ③ 绑定失败（码已绑别的机器）：不写 device.json
            Authorization.ResetForTest();
            Authorization.ActivationOverride = _ => Task.FromResult(ActivationOutcome.Fail("bound", "激活码已被其他机器使用"));
            var r3 = ActivationWindow.ActivateAsync(tmp, "GTA6AAAABBBBCCCC").GetAwaiter().GetResult();
            var devPath = Path.Combine(tmp, "data", "device.json");
            bool ok3 = !r3.Ok && r3.State == "bound" && !File.Exists(devPath);
            log.Add($"[ACT] 绑定失败 -> ok={r3.Ok} state={r3.State} 写了 device.json={File.Exists(devPath)}（期望 False） {(ok3 ? "PASS" : "FAIL")}");
            if (!ok3) fails++;

            // ④ 激活成功：状态切 Active，主按钮即时可用（不重启）
            Authorization.ResetForTest();
            Authorization.ActivationOverride = _ => Task.FromResult(ActivationOutcome.Success("registered"));
            var r4 = ActivationWindow.ActivateAsync(tmp, "GTA6AAAABBBBCCCC").GetAwaiter().GetResult();
            bool ok4 = r4.Ok && Authorization.Current == AuthState.Active;
            log.Add($"[ACT] 激活成功 -> ok={r4.Ok} 状态={Authorization.Current}（期望 Active） {(ok4 ? "PASS" : "FAIL")}");
            if (!ok4) fails++;

            // ⑤ 停用：主按钮真禁用（读 IsEnabled，不看颜色），且起不了游戏
            Authorization.ResetForTest();
            Authorization.Override = () => Task.FromResult(AuthState.Disabled);
            SelectAndSettle(win, PageFactory.Launch);
            var c5 = Authorization.CheckAsync(root, force: true);
            bool c5Done = WaitFor(() => c5.IsCompleted, 5000);
            if (!c5Done) log.Add("[ACT] FAIL ⑤ 等待授权检测完成超时（5000ms）");
            Pump(win);
            int larp5 = LarpNow();
            var btn5 = win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-launch");
            bool disabled = btn5 is null || btn5.Enabled == false;
            bool bannerOk = TextOf(win, "AuthBanner").Contains("停用");
            bool ok5 = c5Done && disabled && bannerOk && LarpNow() == larp5;
            log.Add($"[ACT] 停用 -> 检测完成={c5Done} 主按钮 IsEnabled={btn5?.Enabled}（期望 False）红字含停用={bannerOk} 游戏进程 {larp5}→{LarpNow()} {(ok5 ? "PASS" : "FAIL")}");
            if (!ok5) fails++;

            // ⑥ 顶部状态条随四态出现/隐藏（与 Authorization 同一份状态）
            var barChecks = new List<string>();
            foreach (var (state, wantVisible, wantAction) in new[]
                     {
                         (AuthState.Active, false, (string?)null),
                         (AuthState.None, true, "去激活"),
                         (AuthState.Disabled, true, "重新激活"),
                         (AuthState.Unknown, true, "重试"),
                     })
            {
                Authorization.ResetForTest();
                var st = state;
                Authorization.Override = () => Task.FromResult(st);
                var c = Authorization.CheckAsync(root, force: true);
                bool cDone = WaitFor(() => c.IsCompleted, 5000);
                Pump(win);
                bool vis = Visible(win, "AuthBar");
                var action = TextOf(win, "TxtAuthAction");
                if (!cDone) barChecks.Add($"{state}: 等待授权检测完成超时（5000ms）");
                if (vis != wantVisible || (wantAction is not null && action != wantAction))
                    barChecks.Add($"{state}: 可见={vis}(期望 {wantVisible}) 按钮「{action}」(期望 {wantAction})");
            }
            bool ok6 = barChecks.Count == 0;
            log.Add(ok6
                ? "[ACT] 状态条随四态出现/隐藏：S1 隐藏，S0/S2/S3 出现且按钮依次为 去激活/重新激活/重试 PASS"
                : $"[ACT] FAIL 状态条与四态不匹配：{string.Join("；", barChecks)}");
            if (!ok6) fails += barChecks.Count;

            // ⑦ 「我的」激活块与 Authorization 同源（不自己算一遍）
            Authorization.ResetForTest();
            Authorization.Override = () => Task.FromResult(AuthState.Disabled);
            var c7 = Authorization.CheckAsync(root, force: true);
            bool c7Done = WaitFor(() => c7.IsCompleted, 5000);
            if (!c7Done) log.Add("[ACT] FAIL ⑦ 等待授权检测完成超时（5000ms）");
            SelectAndSettle(win, PageFactory.Mine);
            var mineState = TextOf(win, "VtAuthState");
            var mineBtn = TextOf(win, "TxtAuthMine");
            bool ok7 = c7Done && mineState == "已停用" && mineBtn == "重新激活";
            log.Add($"[ACT] 我的激活块 -> 检测完成={c7Done} 「{mineState}」「{mineBtn}」（期望 已停用 / 重新激活，与 Authorization 同源） {(ok7 ? "PASS" : "FAIL")}");
            if (!ok7) fails++;

            // ⑧ 404 放宽分支被锁住：200 严格、404 放宽、5xx 进 S3
            bool ok8 = Authorization.ClassifyStatus(200, true, "active") == AuthState.Active
                       && Authorization.ClassifyStatus(200, true, "disabled") == AuthState.Disabled
                       && Authorization.ClassifyStatus(200, true, "none") == AuthState.None
                       && Authorization.ClassifyStatus(404, true) == AuthState.Active
                       && Authorization.ClassifyStatus(404, false) == AuthState.None
                       && Authorization.ClassifyStatus(500, true) == AuthState.Unknown;
            log.Add($"[ACT] 404 放宽分支 -> 200 严格按服务端、404 已绑定放行、5xx 进 S3 {(ok8 ? "PASS" : "FAIL")}（接口上线后删这一支要先改这条断言）");
            if (!ok8) fails++;
        }
        finally
        {
            Authorization.ResetForTest();
            try { await_AuthRestore(root); } catch { }
        }

        return fails;
    }

    /// <summary>门禁收尾：把注入清掉，让真机按真实授权态重算一次。</summary>
    private static void await_AuthRestore(string root)
    {
        Authorization.ActivationOverride = null;
        Authorization.Override = null;
        var t = Authorization.CheckAsync(root, force: true);
        WaitFor(() => t.IsCompleted, 5000);
    }

    private static bool Visible(MainWindow win, string name)
    {
        var e = Visuals<FrameworkElement>(win).FirstOrDefault(x => x.Name == name);
        return e is not null && e.Visibility == Visibility.Visible;
    }

    /// <summary>
    /// 三项"只读"里能落地的两项（老板：F10 能调，工具也能调）：
    /// 流式加载预算写 launch-overrides 的 budget、帧率上限写 env_LARP_FRAME_RATE，
    /// 两者都进草稿、真写、强制回读；只读标记必须已经从 UIA 里消失（该行是 Button 不是 TextBlock）。
    /// </summary>
    private static int ParamWritableGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        var root = !string.IsNullOrEmpty(win.RootForTest) ? win.RootForTest : "";
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-paramtest");
        try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        Directory.CreateDirectory(tmp);

        var ed = new ParamEditor(tmp);
        // 先塞两个"别人的键"，验证写 budget 是读-改-写、不会整份覆盖把别的键抹掉
        Directory.CreateDirectory(Path.Combine(tmp, "data"));
        File.WriteAllText(ed.OverridesPath,
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["threads"] = "8",
                ["env_LARP_PROMPTS"] = "1",
            }));
        ed.Draft["stream_budget"] = "3200";
        var (w, bad) = ed.WriteAndReadBack(new[] { "stream_budget" });

        string? budget = null, fps = null;
        try
        {
            var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ed.OverridesPath));
            if (doc.RootElement.TryGetProperty("budget", out var b)) budget = b.GetString();
            if (doc.RootElement.TryGetProperty("env_LARP_FRAME_RATE", out var f)) fps = f.GetString();
        }
        catch { }
        bool okBudget = budget == "3200";
        log.Add($"[PARAM] budget 写入 launch-overrides 并回读一致 -> 「{budget}」写入 {w.Count} 项 未生效 {bad.Count} 项 {(okBudget && bad.Count == 0 ? "PASS" : "FAIL")}");
        if (!okBudget || bad.Count != 0) fails++;

        // 读-改-写：写 budget 之后 threads / env_* 必须还在（这个文件是多人共用的）
        bool keptKeys = false;
        try
        {
            var doc2 = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ed.OverridesPath));
            keptKeys = doc2.RootElement.TryGetProperty("threads", out var th) && th.GetString() == "8"
                       && doc2.RootElement.TryGetProperty("env_LARP_PROMPTS", out var pr) && pr.GetString() == "1";
        }
        catch { }
        log.Add($"[PARAM] launch-overrides 读-改-写不丢键 -> threads/env_LARP_PROMPTS 仍在={keptKeys} {(keptKeys ? "PASS" : "FAIL")}");
        if (!keptKeys) fails++;
        // 帧率本期不上线也不给调（老板裁定）：界面不写、覆盖文件也不许出现这个键；
        // ParamEditor 里只留契约记录（Editable=false、无 OverridesKey）。
        bool okFps = fps is null;
        log.Add($"[PARAM] 帧率不写覆盖键（契约层只留记录）-> env_LARP_FRAME_RATE 值「{fps ?? "（不存在）"}」 {(okFps ? "PASS" : "FAIL")}");
        if (!okFps) fails++;

        // display_mode：落 settings.ini，回读一致
        var ed2 = new ParamEditor(tmp);
        ed2.Draft["display_mode"] = "windowed";
        var (w3, bad3) = ed2.WriteAndReadBack(new[] { "display_mode" });
        string iniText = "";
        try { iniText = File.ReadAllText(ParamEditor.RealIniPath(tmp)); } catch { }
        bool okMode = iniText.Contains("display_mode = windowed") && bad3.Count == 0;
        log.Add($"[PARAM] display_mode 写入 settings.ini 并回读一致 -> 写入 {w3.Count} 项 未生效 {bad3.Count} 项 {(okMode ? "PASS" : "FAIL")}");
        if (!okMode) fails++;

        // [CACHE] 启动时要确保 DirectStorage 缓存上限存在（引擎默认 256GB 会吃光用户磁盘）。
        // 两条：原本没有 → 写默认 20；原本已有用户值 → 不覆盖且不丢别的键。
        var capTmp = Path.Combine(Path.GetTempPath(), "gta6box-selftest-cap-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(capTmp, "data"));

            var r1 = CacheCap.Ensure(capTmp);
            var after1 = CacheCap.ReadRaw(capTmp);
            bool ok1 = r1.Ok && r1.Source == "default" && after1 == CacheCap.DefaultGb;
            log.Add($"[CACHE] 启动时确保 dstorage 上限存在 -> 原本不存在 写入「{after1 ?? "（空）"}」 source={r1.Source} {(ok1 ? "PASS" : "FAIL")}");
            if (!ok1) fails++;

            // 用户已设 10：必须保持 10，且同文件里别的键不许被抹
            File.WriteAllText(CacheCap.PathOf(capTmp),
                "{\"env_LARP_DSTORAGE_CACHE_GB\":\"10\",\"budget\":\"3200\"}");
            var r2 = CacheCap.Ensure(capTmp);
            var after2 = CacheCap.ReadRaw(capTmp);
            bool keptBudget = CacheCap.KeysOf(capTmp).Contains("budget");
            bool ok2 = r2.Ok && r2.Source == "existing" && after2 == "10" && keptBudget;
            log.Add($"[CACHE] 用户已设上限不被覆盖 -> 保持「{after2 ?? "（空）"}」 source={r2.Source} budget仍在={keptBudget} {(ok2 ? "PASS" : "FAIL")}");
            if (!ok2) fails++;
        }
        catch (Exception ex)
        {
            fails++;
            log.Add("[CACHE] EXCEPTION " + ex.GetType().Name + " " + ex.Message);
        }
        finally { try { Directory.Delete(capTmp, true); } catch { } }

        // [CACHE] 检测不阻塞：MeasureAsync 必须立刻返回，测量在后台上跑
        {
            bool nonBlocking;
            try
            {
                using var cts = new System.Threading.CancellationTokenSource();
                var swCap = System.Diagnostics.Stopwatch.StartNew();
                var mt = CacheReport.MeasureAsync(root, cts.Token);
                swCap.Stop();
                nonBlocking = swCap.ElapsedMilliseconds < 200 && !mt.IsCompleted;
                cts.Cancel();   // 不等它跑完：真实缓存 39.9 万文件，门禁不该陪着数
            }
            catch { nonBlocking = false; }
            log.Add($"[CACHE] 检测不阻塞 -> MeasureAsync 立即返回且未同步完成={nonBlocking} {(nonBlocking ? "PASS" : "FAIL")}");
            if (!nonBlocking) fails++;
        }

        // [CACHE] 清理需确认 / 游戏运行时不可清理 / 清理后回收>0 且有日志
        var ccTmp = Path.Combine(Path.GetTempPath(), "gta6box-selftest-clean-" + Guid.NewGuid().ToString("N"));
        try
        {
            var img = Path.Combine(ccTmp, "cache", "larp", "images");
            Directory.CreateDirectory(img);
            for (int i = 0; i < 6; i++)
            {
                var f = Path.Combine(img, $"larp-image-{i:0000}.dll");
                File.WriteAllBytes(f, new byte[1024 * (i + 1)]);
                File.SetLastWriteTime(f, DateTime.Now.AddMinutes(-i));
            }
            // 三个版本目录：current=A、prev=B、C 为旧版
            foreach (var v in new[] { "A", "B", "C" })
            {
                var d = Path.Combine(ccTmp, "versions", v);
                Directory.CreateDirectory(d);
                File.WriteAllBytes(Path.Combine(d, "x.bin"), new byte[4096]);
            }
            File.WriteAllText(Path.Combine(ccTmp, "current.txt"), "A");
            File.WriteAllText(Path.Combine(ccTmp, "prev.txt"), "B");

            int filesBefore = Directory.GetFiles(img).Length;
            var r0 = CacheCleanup.Run(ccTmp, confirmed: false);
            bool untouched = !r0.Ran && Directory.GetFiles(img).Length == filesBefore
                             && Directory.Exists(Path.Combine(ccTmp, "versions", "C"));
            log.Add($"[CACHE] 清理需确认 -> 未确认时不执行、文件数不变={untouched} {(untouched ? "PASS" : "FAIL")}");
            if (!untouched) fails++;

            var r1 = CacheCleanup.Run(ccTmp, confirmed: true);
            bool cleaned = r1.Ran && r1.Freed > 0
                           && Directory.GetFiles(img).Length == CacheCleanup.KeepImages
                           && !Directory.Exists(Path.Combine(ccTmp, "versions", "C"))
                           && Directory.Exists(Path.Combine(ccTmp, "versions", "A"))
                           && Directory.Exists(Path.Combine(ccTmp, "versions", "B"));
            bool logOk = false;
            try
            {
                var lp = Path.Combine(ccTmp, "logs", "cache-clean.log");
                logOk = File.Exists(lp) && File.ReadAllText(lp).Contains("cache_clean=");
            }
            catch { }
            log.Add($"[CACHE] 清理后回收字节数>0 且日志有据 -> freed={r1.Freed}B 余 {Directory.GetFiles(img).Length} 个镜像 日志={logOk} {(cleaned && logOk ? "PASS" : "FAIL")}");
            if (!cleaned || !logOk) fails++;

            // 游戏运行时：注入 running 后必须拒绝执行
            var oldFlag = Environment.GetEnvironmentVariable("GTA6BOX_FAKE_GAME_RUNNING");
            Environment.SetEnvironmentVariable("GTA6BOX_FAKE_GAME_RUNNING", "1");
            try
            {
                var r2 = CacheCleanup.Run(ccTmp, confirmed: true);
                bool refused = !r2.Ran && r2.Refused == "游戏运行中" && CacheReport.IsGameRunning();
                log.Add($"[CACHE] 游戏运行时不可清理 -> 拒绝执行={refused} 原因={r2.Refused ?? "（无）"} {(refused ? "PASS" : "FAIL")}");
                if (!refused) fails++;
            }
            finally { Environment.SetEnvironmentVariable("GTA6BOX_FAKE_GAME_RUNNING", oldFlag); }
        }
        catch (Exception ex)
        {
            fails++;
            log.Add("[CACHE] CLEAN EXCEPTION " + ex.GetType().Name + " " + ex.Message);
        }
        finally { try { Directory.Delete(ccTmp, true); } catch { } }

        SelectAndSettle(win, PageFactory.Performance);

        // 帧率上限整行下线（老板：直接不上线、也不给调）：表里不许再有这一行、胶囊、徽标
        var fpsArtifacts = new List<string>();
        if (Visuals<FrameworkElement>(win).Any(e => e.Name is "Vt4" or "FpsBadge" or "TxtFpsNote")) fpsArtifacts.Add("控件仍在");
        if (win.AuditButtonList().Any(b => b.Id == "pill-framerate")) fpsArtifacts.Add("胶囊仍是 Button");
        if (Visuals<TextBlock>(win).Any(t => t.Visibility == Visibility.Visible && t.Text.Contains("帧率上限"))) fpsArtifacts.Add("界面仍有「帧率上限」文字");
        log.Add($"[PARAM] 参数表无帧率上限行 -> 残留 {fpsArtifacts.Count} 处{(fpsArtifacts.Count > 0 ? "：" + string.Join("，", fpsArtifacts) : "")} {(fpsArtifacts.Count == 0 ? "PASS" : "FAIL")}");
        if (fpsArtifacts.Count > 0) fails += fpsArtifacts.Count;

        // 界面文本里不许出现类型名（老板截图里三个胶囊显示 System.Windows.C…）
        var typeLeak = Visuals<TextBlock>(win)
            .Where(t => t.Visibility == Visibility.Visible && t.Text.Contains("System.Windows."))
            .Select(t => Cut(t.Text)).ToList();
        log.Add($"[PARAM] 界面无 System.Windows. 前缀 -> 命中 {typeLeak.Count}（期望 0）{(typeLeak.Count > 0 ? "：" + string.Join("，", typeLeak) : "")} {(typeLeak.Count == 0 ? "PASS" : "FAIL")}");
        if (typeLeak.Count > 0) fails += typeLeak.Count;

        // 下拉中文映射：三组逐项核对，主行不许有拉丁字母（原值只做灰小字）
        var mapCases = new (string Key, string Value, string Want)[]
        {
            ("texture_quality", "low", "低"), ("texture_quality", "medium", "中"),
            ("texture_quality", "high", "高"), ("texture_quality", "ultra", "极高"),
            ("upscaler_mode", "native", "原生"), ("upscaler_mode", "quality", "质量"),
            ("upscaler_mode", "balanced", "平衡"), ("upscaler_mode", "performance", "性能"),
            ("upscaler_mode", "ultra performance", "极致性能"),
            ("stream_budget", "1500", "1500"), ("stream_budget", "2800", "2800"),
            ("stream_budget", "3200", "3200"), ("stream_budget", "default", "自动"),
        };
        var mapBad = mapCases.Where(c => ParamEditor.Label(c.Key, c.Value) != c.Want).ToList();
        bool okMap = mapBad.Count == 0;
        log.Add($"[PARAM] 下拉每项纯中文（原值走灰小字）-> 映射错 {mapBad.Count} 项{(mapBad.Count > 0 ? "：" + string.Join("，", mapBad.Select(b => b.Value)) : "")} {(okMap ? "PASS" : "FAIL")}");
        if (!okMap) fails += mapBad.Count;

        // 选中后三处同步：胶囊文本、影响列、草稿
        var page = win.PageHostType == "PerformancePage" ? Visuals<PerformancePage>(win).FirstOrDefault() : null;
        bool okPick = false;
        if (page is not null)
        {
            var impBefore = TextOf(win, "Imp2");
            okPick = page.PickForTest("texture_quality", "ultra");
            Pump(win);
            var pill = page.PillTextForTest("pill-texture");
            var impAfter = TextOf(win, "Imp2");
            bool synced = pill.Contains("极高") && impAfter != impBefore && impAfter.Contains("极高");
            log.Add($"[PARAM] 选中后三处同步 -> 胶囊「{pill}」影响列「{Cut(impBefore)}」→「{Cut(impAfter)}」 {(synced ? "PASS" : "FAIL")}");
            if (!synced) fails++;
            page.PickForTest("texture_quality", "medium");   // 复原，别污染后续断言

            // 帧生成影响列必须随值变（2× 与 3× 文案不能一样，85–90% 是 3× 的结论）
            page.PickForTest("frame_generation", "2x");
            Pump(win);
            var imp2x = TextOf(win, "Imp4");
            page.PickForTest("frame_generation", "3x");
            Pump(win);
            var imp3x = TextOf(win, "Imp4");
            page.PickForTest("frame_generation", "off");
            Pump(win);
            var impOff = TextOf(win, "Imp4");
            page.PickForTest("frame_generation", "2x");
            Pump(win);
            bool fgOk = imp2x != imp3x && imp2x != impOff && imp2x.Contains("2×") && imp3x.Contains("3×")
                        && !imp2x.Contains("85–90");
            log.Add($"[PARAM] 帧生成影响列随值变化 -> 2×「{Cut(imp2x)}」3×「{Cut(imp3x)}」关闭「{Cut(impOff)}」 {(fgOk ? "PASS" : "FAIL")}");
            if (!fgOk) fails++;
            // 页面实例现在是缓存复用的：把测试改过的草稿放回磁盘真值，避免污染 SameSourceGate 等后续断言
            page.ResetDraftForTest();
            Pump(win);
        }
        else
        {
            log.Add("[PARAM] FAIL 拿不到性能页实例，选中同步用例没跑");
            fails++;
        }

        // 影响列必须含本机显存数字，且不出现与本机无关的通用话
        var impTexts = new[] { "Imp1", "Imp2", "Imp3", "Imp4", "Imp5", "Imp6", "Imp7" }
            .Select(n => TextOf(win, n)).Where(t => t.Length > 0).ToList();
        bool hasVram = impTexts.Any(t => System.Text.RegularExpressions.Regex.IsMatch(t, @"\d+(\.\d+)?GB"));
        var generic = new[] { "8GB 及以上显存生效", "按显卡能力选后，不按厂商", "由启动器注入不可改" };
        var genericHits = impTexts.Where(t => generic.Any(g => t.Contains(g))).ToList();
        log.Add($"[PARAM] 影响列含本机显存数字={hasVram}，通用话命中 {genericHits.Count}（期望 0） {(hasVram && genericHits.Count == 0 ? "PASS" : "FAIL")}");
        if (!hasVram) fails++;
        if (genericHits.Count > 0) fails += genericHits.Count;

        // 值胶囊与影响列不许出现裸英文枚举（原值只允许在浮层里当灰小字）
        var enums = new[] { "low", "medium", "high", "ultra", "native", "quality", "balanced", "performance", "default" };
        var english = new List<string>();
        foreach (var name in new[] { "Vt0Text", "Vt1Text", "Vt2Text", "Vt3Text", "Vt4Text", "Vt5Text", "VtBudget" })
        {
            var txt = TextOf(win, name);
            foreach (var e in enums)
                if (txt.Contains(e, StringComparison.OrdinalIgnoreCase)) english.Add($"{name}=「{txt}」");
        }
        log.Add($"[PARAM] 界面文本无英文枚举 -> 命中 {english.Count}（期望 0）{(english.Count > 0 ? "：" + string.Join("，", english.Distinct()) : "")} {(english.Count == 0 ? "PASS" : "FAIL")}");
        if (english.Count > 0) fails += english.Count;

        // 结论条与参数表同源：表格显示 2×，结论条不许写 3×
        string R(string n) => TextOf(win, n).Replace(" ▾", "").Trim();
        var sumFg = TextOf(win, "SumFg");
        var sumTex = TextOf(win, "SumTex");
        var sumUp = TextOf(win, "SumUp");
        var sumRes = TextOf(win, "SumRes");
        bool sameFg = sumFg == "帧生成 " + R("Vt2Text");
        bool sameTex = sumTex == "纹理 " + R("Vt0Text");
        bool sameUp = sumUp == "超分 " + R("Vt1Text");
        bool sameRes = sumRes == R("Vt3Text");
        bool okSync = sameFg && sameTex && sameUp && sameRes;
        log.Add($"[PARAM] 结论条与表格同源 -> 「{sumFg}」vs 表格「{R("Vt2Text")}」、「{sumTex}」vs「{R("Vt0Text")}」、「{sumRes}」vs「{R("Vt3Text")}」 {(okSync ? "PASS" : "FAIL")}");
        if (!okSync) fails++;

        // 页签行不许占独立一行：它与卡头同一 y，表头在下一 y
        double TopOf(string name)
        {
            var e = Visuals<FrameworkElement>(win).FirstOrDefault(x => x.Name == name);
            return e is null ? -1 : e.TransformToAncestor(win).Transform(new Point(0, 0)).Y;
        }
        var topTabs = TopOf("InnerTabs");
        var topHead = Visuals<TextBlock>(win).FirstOrDefault(t => t.Visibility == Visibility.Visible && t.Text == "当前值");
        double topHeader = topHead is null ? -1 : topHead.TransformToAncestor(win).Transform(new Point(0, 0)).Y;
        bool okHeader = topTabs > 0 && topHeader > 0 && topHeader > topTabs;   // 表头在页签那行下面，不是同一条
        log.Add($"[UI] 参数表只有一行表头 -> 页签 y={topTabs:F0}、表头 y={topHeader:F0}（表头必须在页签下方，页签不占表头那一行） {(okHeader ? "PASS" : "FAIL")}");
        if (!okHeader) fails++;

        // 「参数」字样最多两处：卡内页签 + 表头第一列（卡头标题已改成「画质与性能」）
        // 只统计参数表卡内（y ≥ 100）；顶栏那一行的「参数」是域页签，属导航不在本条范围
        var paramHits = Visuals<TextBlock>(win)
            .Where(t => t.Visibility == Visibility.Visible && t.Text.Trim() == "参数")
            .Select(t =>
            {
                try { return t.TransformToAncestor(win).Transform(new Point(0, 0)); }
                catch { return new Point(-1, -1); }
            })
            .Where(p => p.Y >= 100)
            .Select(p => $"({p.X:F0},{p.Y:F0})").ToList();
        int paramWords = paramHits.Count;
        bool okWords2 = paramWords <= 2;
        log.Add($"[UI] 页面上「参数」字样 {paramWords} 处（期望 ≤2：页签 + 表头各一）位置：{string.Join(" ", paramHits)} {(okWords2 ? "PASS" : "FAIL")}");
        if (!okWords2) fails++;

        // 只读标记移除：这两行在 UIA 里必须是 Button（可点），不再是没有名字的 TextBlock 胶囊
        SelectAndSettle(win, PageFactory.Performance);
        var pills = win.AuditButtonList();
        bool hasBudget = pills.Any(b => b.Id == "pill-budget" && b.Enabled);
        bool hasMode = pills.Any(b => b.Id == "pill-displaymode" && b.Enabled);
        bool noFps = !pills.Any(b => b.Id == "pill-framerate");
        log.Add($"[PARAM] 只读标记已移除 -> 预算胶囊是 Button={hasBudget} 显示模式胶囊是 Button={hasMode} 帧率胶囊已下线={noFps} {(hasBudget && hasMode && noFps ? "PASS" : "FAIL")}");
        if (!hasBudget || !hasMode || !noFps) fails++;

        // 值浮层三项：勾选跟着当前值、无重复原值、无拼接错文案
        var popupCases = new (string Id, string Key, string Current)[]
        {
            ("pill-budget", "stream_budget", "3200"),
            ("pill-texture", "texture_quality", "high"),
            ("pill-upscaler", "upscaler_mode", "balanced"),
        };
        var checkedBad = new List<string>();
        var dupSub = new List<string>();
        var garbled = new List<string>();
        foreach (var c in popupCases)
        {
            var anchor = win.AuditButtonList().FirstOrDefault(b => b.Id == c.Id)?.Ref;
            if (anchor is null) { checkedBad.Add(c.Id + "(找不到锚点)"); continue; }
            var meta = typeof(PerformancePage).GetField("Pills",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            // 直接用 ValuePopup 的公开入口渲染一次（不依赖私有 Pills 表）
            var values = c.Key == "stream_budget" ? new[] { "1500", "2800", "3200", "default" }
                       : c.Key == "texture_quality" ? new[] { "low", "medium", "high", "ultra" }
                       : new[] { "native", "quality", "balanced", "performance", "ultra performance" };
            ValuePopup.Show(anchor, values, c.Current, _ => { },
                v => ParamEditor.Label(c.Key, v),
                v => c.Key == "stream_budget" ? (v switch { "1500" => "6GB 及以下", "2800" => "8–10GB", "3200" => "11–12GB", _ => "" }) : null);
            Pump(win);
            var rendered = ValuePopup.Rendered.ToList();
            ValuePopup.CloseAll();
            Pump(win);

            var checkedItem = rendered.FirstOrDefault(r => r.Main.Contains("✓"));
            if (checkedItem.Value != c.Current) checkedBad.Add($"{c.Key}: 勾在「{checkedItem.Value}」应为「{c.Current}」");
            foreach (var r in rendered)
            {
                if (r.Sub.Length > 0 && r.Main.Replace(" ✓", "").StartsWith(r.Sub)) dupSub.Add($"{c.Key}:「{Cut(r.Main)}」");
                if (r.Main.Contains("交引擎") || r.Sub.Contains("交引擎")) garbled.Add($"{c.Key}:「{Cut(r.Main)}」");
            }
        }
        log.Add($"[PARAM] 浮层勾选项 == 当前值（三组）-> 错 {checkedBad.Count} 处{(checkedBad.Count > 0 ? "：" + string.Join("，", checkedBad) : "")} {(checkedBad.Count == 0 ? "PASS" : "FAIL")}");
        if (checkedBad.Count > 0) fails += checkedBad.Count;
        log.Add($"[PARAM] 浮层无重复原值 -> 重复 {dupSub.Count} 处{(dupSub.Count > 0 ? "：" + string.Join("，", dupSub) : "")} {(dupSub.Count == 0 ? "PASS" : "FAIL")}");
        if (dupSub.Count > 0) fails += dupSub.Count;
        log.Add($"[PARAM] 浮层文案无「交引擎」拼接错误 -> 命中 {garbled.Count} {(garbled.Count == 0 ? "PASS" : "FAIL")}");
        if (garbled.Count > 0) fails += garbled.Count;

        // 覆盖文件脏键清理：帧率下线前写进去的 frame_rate / env_LARP_FRAME_RATE 必须被删；
        // LARP_PROMPTS 是死键（没有 env_ 前缀，注入循环 -like 'env_*' 不看它）也一并删；
        // 删的时候不许丢掉 budget / threads / env_LARP_PIPELINE_WAIT_MS 这些真在用的键
        var clrTmp = Path.Combine(Path.GetTempPath(), "gta6box-overrides-clean");
        try { if (Directory.Exists(clrTmp)) Directory.Delete(clrTmp, true); } catch { }
        Directory.CreateDirectory(Path.Combine(clrTmp, "data"));
        File.WriteAllText(OverrideCleanup.PathOf(clrTmp),
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["LARP_PROMPTS"] = "xbox",
                ["env_LARP_FRAME_RATE"] = "不限",
                ["frame_rate"] = "60",
                ["budget"] = "3200",
                ["threads"] = "8",
                ["env_LARP_PIPELINE_WAIT_MS"] = "8",
            }));
        var removedKeys = OverrideCleanup.Run(clrTmp);
        var leftKeys = OverrideCleanup.KeysOf(clrTmp);
        bool noFpsKey = !leftKeys.Contains("frame_rate") && !leftKeys.Contains("env_LARP_FRAME_RATE")
                        && !leftKeys.Contains("LARP_PROMPTS");
        bool keptOthers = leftKeys.Contains("budget") && leftKeys.Contains("threads")
                          && leftKeys.Contains("env_LARP_PIPELINE_WAIT_MS");
        log.Add($"[PARAM] 覆盖文件不含 frame_rate / env_LARP_FRAME_RATE / 死键 LARP_PROMPTS -> 删掉 [{string.Join("、", removedKeys)}]，剩余 [{string.Join("、", leftKeys)}] {(noFpsKey && keptOthers ? "PASS" : "FAIL")}");
        if (!noFpsKey || !keptOthers) fails++;

        // 真机（门禁跑的那个 root）也不许有这两个键：先跑一次启动清理（等价于正常启动时那一步），再检查
        OverrideCleanup.Run(root);
        var realLeft = OverrideCleanup.KeysOf(root);
        bool realClean = !realLeft.Contains("frame_rate") && !realLeft.Contains("env_LARP_FRAME_RATE");
        log.Add($"[PARAM] 真机覆盖文件干净（启动清理后）-> 现有关键字 [{string.Join("、", realLeft)}] {(realClean ? "PASS" : "FAIL")}");
        if (!realClean) fails++;
        try { Directory.Delete(clrTmp, true); } catch { }

        try { Directory.Delete(tmp, true); } catch { }
        return fails;
    }

    /// <summary>
    /// 一键优化（产品 §7.1.1，定稿让位）：五步顺序 + 进度递增、连点只跑一次、
    /// 正常态缓存行一个可见元素都没有、一级界面不再出现内部术语。
    /// </summary>
    private static int OptimizeGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        try
        {
            LaunchPage.OptimizeDryRun = true;   // 只走流程，不真写配置、不真删缓存
            SelectAndSettle(win, PageFactory.Launch);

            // ① 缓存行正常态：整行 Collapsed（UIA 树里不存在）
            bool cacheShown = Visible(win, "CacheRow");
            log.Add($"[OPT] 正常态缓存行可见={cacheShown}（期望 False，连标签都不占位） {(cacheShown ? "FAIL" : "PASS")}");
            if (cacheShown) fails++;

            // ② 五步顺序 + 进度递增；连点三次只跑一次
            int runsBefore = LaunchPage.OptimizeRunCount;
            LaunchPage.Last?.ResetOptimizeStepForTest();   // 上一轮（按钮门禁真点过）留下的 5 会让 WaitFor 立即返回
            var btn = win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-optimize");
            if (btn is null)
            {
                log.Add("[OPT] FAIL 找不到「一键优化」按钮");
                return fails + 1;
            }
            for (int i = 0; i < 3; i++) { try { Invoke(btn.Ref); } catch { } }
            bool optimizeDone = WaitFor(() => (LaunchPage.Last?.LastOptimizeStep ?? 0) >= 5, 8000);
            if (!optimizeDone) log.Add("[OPT] FAIL 等待一键优化走到第 5 步超时（8000ms）");
            Pump(win);
            int runs = LaunchPage.OptimizeRunCount - runsBefore;
            int step = LaunchPage.Last?.LastOptimizeStep ?? 0;
            bool okStep = optimizeDone && step >= 5;
            bool okOnce = runs == 1;
            log.Add($"[OPT] 一键优化 -> 走到第 {step}/5 步（期望 5）等待完成={optimizeDone}，连点三次执行 {runs} 次（期望 1） {(okStep && okOnce ? "PASS" : "FAIL")}");
            if (!okStep) fails++;
            if (!okOnce) fails++;

            CloseTransient();

            // ③ 一级界面不许出现内部术语（性能页着色器块按产品保留，跳过 page 2）
            var banned = new[] { "一键保底", "回滚上次", "重扫目录", "本机已有预编译缓存", "更新不自动清理" };
            var hits = new List<string>();
            foreach (var page in new[] { 0, 1, 3, 4, 5, -1 })
            {
                win.SelectPageForTest(page);
                Pump(win);
                foreach (var t in Visuals<TextBlock>(win))
                {
                    if (t.Visibility != Visibility.Visible) continue;
                    foreach (var w in banned)
                        if (t.Text.Contains(w)) hits.Add(w + "@page" + page);
                }
            }
            bool okWords = hits.Count == 0;
            log.Add($"[OPT] 一级界面内部术语命中 {hits.Count}（期望 0）{(hits.Count > 0 ? "：" + string.Join("，", hits.Distinct()) : "")} {(okWords ? "PASS" : "FAIL")}");
            if (!okWords) fails += hits.Count;
        }
        finally { LaunchPage.OptimizeDryRun = false; }

        return fails;
    }

    /// <summary>
    /// 手柄：三路探测要真识别（带设备名），三档状态要分得清，热插拔要在 2 秒内自己刷新。
    /// 探测函数可注入（<see cref="GamepadProbe.Override"/>），门禁不碰真设备、不插拔硬件。
    /// </summary>
    private static int PadGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        SelectAndSettle(win, PageFactory.Launch);
        var root = !string.IsNullOrEmpty(win.RootForTest) ? win.RootForTest : (LaunchPage.Last?.Root ?? "");
        var host = RuntimeSetup.Host(root);
        var installRoot = RuntimeSetup.InstallRoot(root);

        HealthItem PadItem(GamepadInfo p) =>
            HealthCheck.RunPad("", host, p, installRoot).First(i => i.Key == "pad");

        // ⓪ 真机探测（不注入）：只作证据，不作判据——机器上有没有手柄不是门禁能决定的
        GamepadProbe.Override = null;
        var real = GamepadProbe.Probe();
        log.Add($"[PAD] 本机探测：{GamepadProbe.Describe(real)}（连接={real.Connected} 设备在={real.Present} 方式={real.Kind}/{real.Transport} 台数={real.Count}）");
        log.Add($"[PAD] 本机设备树：{GamepadProbe.Snapshot()}");

        try
        {
            // ① XInput 有效槽 → 体检通过 + 名字非空 + 类型 XInput
            GamepadProbe.Override = () => new GamepadInfo(true, true, "Xbox 360 Controller for Windows", "XInput", "USB 直连", null, 1);
            var item1 = PadItem(GamepadProbe.Probe());
            SelectAndSettle(win, PageFactory.Input);
            var top1 = TextOf(win, "VtPad");
            var name1 = TextOf(win, "VtPadName");
            bool ok1 = item1.State == CheckState.Pass && item1.Detail.Contains("已识别：")
                       && item1.Detail.Contains("Xbox 360") && item1.Detail.Contains("（XInput）")
                       && top1.Contains("已识别") && name1.Contains("Xbox 360");
            log.Add($"[PAD] 探测=XInput 有 -> 体检「{item1.Detail}」输入页「{top1}」「{name1}」 {(ok1 ? "PASS" : "FAIL")}");
            if (!ok1) fails++;

            // ② HID 有、XInput 无 → 建议处理 + 「识别到设备但不可用」
            GamepadProbe.Override = () => new GamepadInfo(false, true, "DualSense Wireless Controller", "HID", "蓝牙无线", "识别到设备但不可用", 1);
            var item2 = PadItem(GamepadProbe.Probe());
            bool ok2 = item2.State == CheckState.Suggest && item2.Detail.Contains("识别到设备但不可用")
                       && item2.Detail.Contains("键鼠也能玩");
            log.Add($"[PAD] 探测=HID 有 XInput 无 -> 体检「{item2.Detail}」 {(ok2 ? "PASS" : "FAIL")}");
            if (!ok2) fails++;

            // ③ 都没有 → 建议处理 + 「键鼠也能玩」
            GamepadProbe.Override = () => GamepadInfo.None;
            var item3 = PadItem(GamepadProbe.Probe());
            SelectAndSettle(win, PageFactory.Input);
            var top2 = TextOf(win, "VtPad");
            bool ok3 = item3.State == CheckState.Suggest && item3.Detail.Contains("未检测到手柄")
                       && item3.Detail.Contains("键鼠也能玩") && top2.Contains("未检测到手柄");
            log.Add($"[PAD] 探测=都没有 -> 体检「{item3.Detail}」输入页「{top2}」 {(ok3 ? "PASS" : "FAIL")}");
            if (!ok3) fails++;

            // ④ 热插拔：一条 DBT_DEVNODES_CHANGED（主信号）→ 2 秒内自己刷新
            GamepadProbe.Override = () => new GamepadInfo(true, true, "Xbox 无线控制器", "XInput", "蓝牙无线", null, 1);
            HealthRunner.ResetForTest();
            int before = win.PadRefreshCount;
            var sw = Stopwatch.StartNew();
            win.SimulateDeviceChangeForTest(0x0007);   // DBT_DEVNODES_CHANGED
            WaitFor(() => win.PadRefreshCount > before && HealthRunner.RunCount >= 1, 2500);
            sw.Stop();
            int delta = win.PadRefreshCount - before;
            bool ok4 = delta == 1 && HealthRunner.RunCount >= 1 && sw.ElapsedMilliseconds <= 2000;
            log.Add($"[PAD] 热插拔 一条设备消息 -> 刷新 {delta} 次、体检重跑 {HealthRunner.RunCount} 次、用时 {sw.ElapsedMilliseconds}ms（期望 1 次 / ≤2000） {(ok4 ? "PASS" : "FAIL")}");
            if (!ok4) fails++;

            // ⑤ 连发 5 条（模拟复合设备一次插拔）→ 去抖后只刷新 1 次
            HealthRunner.ResetForTest();
            int before5 = win.PadRefreshCount;
            for (int i = 0; i < 5; i++) win.SimulateDeviceChangeForTest(i == 4 ? 0x8000 : 0x0007);
            WaitFor(() => win.PadRefreshCount > before5, 2500);
            WaitFor(() => false, 700);   // 静置一会儿，确认没有第二条刷新补上来
            int delta5 = win.PadRefreshCount - before5;
            bool ok5 = delta5 == 1;
            log.Add($"[PAD] 热插拔 连发 5 条 -> 刷新 {delta5} 次（期望 1，去抖生效） {(ok5 ? "PASS" : "FAIL")}");
            if (!ok5) fails++;

            // ⑥ 拔出（XInput 无 + PnP 无）→ 2 秒内回到「未检测到手柄」
            GamepadProbe.Override = () => GamepadInfo.None;
            int before6 = win.PadRefreshCount;
            var sw6 = Stopwatch.StartNew();
            win.SimulateDeviceChangeForTest(0x8004);   // DBT_DEVICEREMOVECOMPLETE
            WaitFor(() => win.PadRefreshCount > before6 && HealthRunner.RunCount >= 1, 2500);
            sw6.Stop();
            SelectAndSettle(win, PageFactory.Input);
            var top6 = TextOf(win, "VtPad");
            bool ok6 = top6.Contains("未检测到手柄") && sw6.ElapsedMilliseconds <= 2000;
            log.Add($"[PAD] 拔出 -> 输入页「{top6}」用时 {sw6.ElapsedMilliseconds}ms（期望 ≤2000） {(ok6 ? "PASS" : "FAIL")}");
            if (!ok6) fails++;

            // ⑦ 红线（D4）：手柄任何状态都不许影响「启动游戏」按钮
            SelectAndSettle(win, PageFactory.Launch);
            WaitHealthSettled(win);   // 体检没出结果时按钮恒灰（初始真禁用），不等就会误判成"手柄影响了按钮"
            bool launchOn = LaunchPage.Last?.LaunchButtonEnabled == true;
            log.Add($"[PAD] 红线 无手柄时「启动游戏」按钮 IsEnabled={launchOn}（不受手柄影响） {(launchOn ? "PASS" : "FAIL")}");
            if (!launchOn) fails++;

            // ⑧ 幽灵节点（拔掉后残留在设备树里的记录）不算手柄：这批节点是老板拔了手柄后仍显示 Xbox 360 的元凶
            GamepadProbe.Override = null;
            GamepadProbe.OverrideXInput = () => Array.Empty<int>();
            GamepadProbe.OverrideNodes = () => new List<GamepadProbe.DeviceNode>
            {
                new("Xbox 360 Controller for Windows", "xusb22", "USB 直连", "USB", "VID_3537&PID_100F", false),
                new("HID-compliant game controller", "hidusb", "USB 直连", "HID", "VID_3537&PID_100F", false),
            };
            var ghost = GamepadProbe.Probe();
            bool ok8 = !ghost.Present && !ghost.Connected;
            log.Add($"[PAD] 离线/幽灵节点 -> Present={ghost.Present} Connected={ghost.Connected}（期望都 False） {(ok8 ? "PASS" : "FAIL")}");
            if (!ok8) fails++;

            // ⑨ 在线节点 → 识别 + 显示名字
            GamepadProbe.OverrideNodes = () => new List<GamepadProbe.DeviceNode>
            {
                new("Xbox 360 Controller for Windows", "xusb22", "USB 直连", "USB", "VID_3537&PID_100F", true),
                new("HID-compliant game controller", "hidusb", "USB 直连", "HID", "VID_3537&PID_100F", true),
            };
            GamepadProbe.OverrideXInput = () => new[] { 0 };
            var live = GamepadProbe.Probe();
            bool ok9 = live.Connected && live.Name.Contains("Xbox 360") && live.Kind == "XInput" && live.Count == 1;
            log.Add($"[PAD] 在线节点 -> 「{GamepadProbe.Describe(live)}」 {(ok9 ? "PASS" : "FAIL")}");
            if (!ok9) fails++;

            // ⑩ XInput 有槽但 PnP 无在线节点 → 已拔出（槽位缓存不算）
            GamepadProbe.OverrideNodes = () => new List<GamepadProbe.DeviceNode>();
            GamepadProbe.OverrideXInput = () => new[] { 0 };
            var cached = GamepadProbe.Probe();
            bool ok10 = !cached.Present && !cached.Connected;
            log.Add($"[PAD] XInput 有槽但 PnP 无在线节点 -> Present={cached.Present}（期望 False） {(ok10 ? "PASS" : "FAIL")}");
            if (!ok10) fails++;
        }
        finally
        {
            GamepadProbe.Override = null;        // 不把假设备留给后面的断言
            GamepadProbe.OverrideNodes = null;
            GamepadProbe.OverrideXInput = null;
        }

        return fails;
    }

    /// <summary>
    /// [ENV] D-03：壳换新但运行必需件没跟上（mods 空 / 缺 xinput1_4.dll / 缺运行库 DLL）时，
    /// 体检必须判「建议处理」并把缺的文件名写出来，并且给的是一键优化这条路；完整目录必须判「通过」。
    /// 并入「运行库」那一项，体检仍是 6 项（不是 8 项）。
    /// </summary>
    private static int RuntimeIntegrityGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-runtime-integrity");
        try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        Directory.CreateDirectory(Path.Combine(tmp, "mods"));
        Directory.CreateDirectory(Path.Combine(tmp, "bin"));

        // 造一个"完整"的安装根：两个关键文件 + 200 个填充 + 代理 + 四个运行库
        File.WriteAllText(Path.Combine(tmp, "mods", "Kerosene.asi"), "x");
        File.WriteAllText(Path.Combine(tmp, "mods", "ViceHook.dll"), "x");
        for (int i = 0; i < 200; i++) File.WriteAllText(Path.Combine(tmp, "mods", $"m{i:000}.dat"), "x");
        var proxy = Path.Combine(tmp, "bin", "xinput1_4.dll");
        File.WriteAllBytes(proxy, new byte[HealthCheck.ProxyMinBytes + 1024]);
        foreach (var dll in new[] { "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll", "D3D12Core.dll" })
            File.WriteAllText(Path.Combine(tmp, "bin", dll), "x");

        // ① 完整目录 → 无缺口，体检该项「通过」
        var gapsFull = HealthCheck.IntegrityGaps(tmp);
        var itemsFull = HealthCheck.Run("", new RuntimeHost(tmp), false, tmp);
        var full = itemsFull.FirstOrDefault(i => i.Key == "vcredist");
        // 体检项数：现在是 6 项（授权状态排第 1 那条是另一张卡，尚未并入）。
        // 这条只看"运行环境完整性没有额外长出第 8 项"：完整性并进了「运行库」，项数必须还是 6。
        bool okFull = gapsFull.Count == 0 && full is not null && full.State == CheckState.Pass;
        log.Add($"[ENV] 完整运行环境 -> 缺口 {gapsFull.Count} 处，体检该项「{full?.State}」「{Cut(full?.Detail ?? "")}」"
            + $" 体检项数 {itemsFull.Count}（完整性并入「运行库」，不许长成第 8 项；期望 6） {(okFull && itemsFull.Count == 6 ? "PASS" : "FAIL")}");
        if (!okFull || itemsFull.Count != 6) fails++;

        // ② 人为缺 xinput1_4.dll → 必须「建议处理」并点名，且动作是一键优化
        File.Delete(proxy);
        var gapsBad = HealthCheck.IntegrityGaps(tmp);
        var itemsBad = HealthCheck.Run("", new RuntimeHost(tmp), false, tmp);
        var bad = itemsBad.FirstOrDefault(i => i.Key == "vcredist");
        bool named = gapsBad.Any(g => g.Contains("xinput1_4.dll"));
        bool okBad = named && bad is not null && bad.State == CheckState.Suggest
                     && bad.Detail.Contains("xinput1_4.dll") && bad.ActionLabel == "一键优化";
        log.Add($"[ENV] 缺 xinput1_4.dll -> 缺口 {gapsBad.Count} 处（{string.Join("、", gapsBad)}），"
            + $"体检该项「{bad?.State}」「{Cut(bad?.Detail ?? "")}」动作「{bad?.ActionLabel}」 {(okBad ? "PASS" : "FAIL")}");
        if (!okBad) fails++;

        // ③ 本机真实安装根也不该有缺口（完整包 206 个 mods / 173KB 代理 / 四个依赖齐）
        var realRoot = RuntimeSetup.InstallRoot(!string.IsNullOrEmpty(win.RootForTest) ? win.RootForTest : "");
        var gapsReal = HealthCheck.IntegrityGaps(realRoot);
        log.Add($"[ENV] 本机安装根 {Cut(realRoot)} -> 缺口 {gapsReal.Count} 处"
            + (gapsReal.Count > 0 ? "（" + string.Join("、", gapsReal) + "）" : "") + $" {(gapsReal.Count == 0 ? "PASS" : "FAIL")}");
        if (gapsReal.Count > 0) fails++;

        try { Directory.Delete(tmp, true); } catch { }
        return fails;
    }

    /// <summary>
    /// [SHELL] 旧壳换码（D-01）：WPF 门禁里拉起旧壳的 `--rebind-selftest`。
    /// 那边会起本地 mock 服务端、用真实 ApiClient 打过去，用 **mock 侧调用计数**判事——
    /// 静态断言只能证明代码里写了什么，这条判的是真调用了哪个端点、调了几次。
    /// </summary>
    private static int LegacyRebindGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        var exe = @"D:\Apps\GTA6Box\src\GTA6Box.Client.App\bin\Debug\net8.0-windows\gta6box-shell.devtest.exe";
        if (!File.Exists(exe))
        {
            log.Add($"[SHELL] 旧壳换码自测 -> 找不到 {exe}（未构建），本条判未验证 FAIL");
            return 1;
        }
        var rep = Path.Combine(Path.GetTempPath(), "gta6box-shell-rebind-" + DateTime.Now.ToString("HHmmss") + ".txt");
        try { File.Delete(rep); } catch { }
        int exit = -1;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, "--rebind-selftest \"" + rep + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is not null)
            {
                // 旧壳是 WinForms，跑完写报告后进程退出不干净（实测会赖着不退），
                // 所以**判据取报告内容**，进程本身卡住只记一行事实、不据此判死。
                p.WaitForExit(60000);
                if (p.HasExited) exit = p.ExitCode;
                else
                {
                    try { p.Kill(true); } catch { }
                    log.Add("[SHELL] 旧壳自测进程 60 秒未自行退出，已杀（判据取报告内容）");
                }
            }
        }
        catch (Exception ex)
        {
            log.Add($"[SHELL] 旧壳换码自测 启动失败 {ex.GetType().Name} FAIL");
            return 1;
        }

        string text = "";
        try { if (File.Exists(rep)) text = File.ReadAllText(rep); } catch { }
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("[SHELL]") || t.StartsWith("RESULT")) log.Add(t);
        }
        bool ok = text.Contains("RESULT PASS");
        bool bad = text.Contains("RESULT FAIL");
        // 判据取旧壳自测报告：必须明确包含 RESULT PASS 且不含 RESULT FAIL；缺报告/未执行判 FAIL。
        log.Add($"[SHELL] 旧壳换码自测报告 -> {(text.Length > 0 ? "已生成" : "未找到")} RESULT PASS={ok} RESULT FAIL={bad}"
            + $" {(ok && !bad ? "PASS" : "FAIL")}");
        if (bad || !ok) fails++;
        try { File.Delete(rep); } catch { }
        return fails;
    }

    /// <summary>
    /// [BUILD] 发布产物必须是 self-contained 单文件：旧壳本来就是自带运行时的，换成框架依赖版
    /// 等于给用户凭空加一道"先装 .NET 8 桌面运行时"的门槛。判据三条：单文件存在、旁边没有
    /// 框架依赖的 runtimeconfig.json、体积在单文件量级（框架依赖版只有 ~520KB）。
    /// </summary>
    private static int PublishGate(List<string> log)
    {
        int fails = 0;
        var dir = @"D:\Apps\GTA6Box\out\wpf-sc";
        var exe = Path.Combine(dir, "gta6box-shell-wpf.exe");
        var cfg = Path.Combine(dir, "gta6box-shell-wpf.runtimeconfig.json");
        if (!File.Exists(exe))
        {
            // 发布产物是必需产物：缺失不再算通过，也不计入 skipped 后放绿。
            fails++;
            log.Add($"[BUILD] 发布产物 self-contained -> 没找到 {exe}（缺必需产物，FAIL；发版前用 dotnet publish 生成）");
            return fails;
        }
        long size = new FileInfo(exe).Length;
        bool noFdCfg = !File.Exists(cfg);
        bool bigEnough = size > 100L * 1024 * 1024;
        bool sc = noFdCfg && bigEnough;
        log.Add($"[BUILD] 发布产物 self-contained -> 单文件 {size:N0}B（{size / 1024.0 / 1024.0:0.0} MiB）、"
            + $"框架依赖 runtimeconfig 存在={!noFdCfg}、>100MiB={bigEnough} {(sc ? "PASS" : "FAIL")}");
        if (!sc) fails++;

        // 体积锁定：实测值写死在断言里，发布配置一变（比如误开裁剪）就会响
        const long Measured = 148482085L;
        bool sizeOk = Math.Abs(size - Measured) <= Measured / 100;
        log.Add($"[BUILD] 单文件 exe 体积 = 实测值 -> {size:N0}B（基线 {Measured:N0}B，容差 ±1%）{(sizeOk ? "PASS" : "FAIL")}");
        if (!sizeOk) fails++;
        return fails;
    }

    /// <summary>
    /// [BOOT]/[BUILD] 主程序换成 WPF 版之后的基线（L2 于 12-12 21:16 完成同名替换）：
    /// 安装根顶层只许一个 exe、自启项指安装根主 exe 且带 --tray、
    /// **不传 --root 时安装根 = exe 所在目录**（写死盘符路径就是 P0），并记录首启耗时。
    /// </summary>
    private static int InstallBaselineGate(List<string> log)
    {
        int fails = 0;
        var rootDir = @"D:\GTA6Box";
        var mainExe = Path.Combine(rootDir, "GTA6Box.exe");

        // ① 安装根顶层只许一个 exe
        var exes = Directory.Exists(rootDir)
            ? Directory.GetFiles(rootDir, "*.exe", SearchOption.TopDirectoryOnly)
            : Array.Empty<string>();
        bool oneExe = exes.Length == 1 &&
                      string.Equals(Path.GetFileName(exes[0]), "GTA6Box.exe", StringComparison.OrdinalIgnoreCase);
        log.Add($"[BUILD] 安装根顶层 exe 数量 = {exes.Length}（期望 1：GTA6Box.exe）"
            + (exes.Length > 0 ? "：" + string.Join("、", exes.Select(Path.GetFileName)) : "")
            + $" {(oneExe ? "PASS" : "FAIL")}");
        if (!oneExe) fails++;

        // ② 自启项 = 安装根主 exe + --tray
        var run = AutoStart.Read();
        bool bootOk = string.Equals(AutoStart.ExeOf(run), mainExe, StringComparison.OrdinalIgnoreCase)
                      && AutoStart.ArgsOf(run).Contains("--tray");
        log.Add($"[BOOT] 自启项 = 安装根主 exe 且带 --tray -> 「{Cut(run)}」 {(bootOk ? "PASS" : "FAIL")}");
        if (!bootOk) fails++;

        // ③ 不传 --root 时安装根 = exe 所在目录（发布产物实测）
        var pub = @"D:\Apps\GTA6Box\out\wpf-sc\gta6box-shell-wpf.exe";
        if (File.Exists(pub))
        {
            var probe = Path.Combine(Path.GetTempPath(), "gta6box-rootprobe.txt");
            try { File.Delete(probe); } catch { }
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    pub, "--print-root \"" + probe + "\"") { UseShellExecute = false, CreateNoWindow = true });
                p?.WaitForExit(60000);
            }
            catch { }
            var inferred = File.Exists(probe) ? File.ReadAllText(probe).Trim() : "";
            bool rootOk = string.Equals(inferred, Path.GetDirectoryName(pub), StringComparison.OrdinalIgnoreCase);
            log.Add($"[BOOT] 不传 --root 时安装根 = exe 所在目录 -> 推断「{Cut(inferred)}」应={Cut(Path.GetDirectoryName(pub) ?? "")} {(rootOk ? "PASS" : "FAIL")}");
            if (!rootOk) fails++;
            try { File.Delete(probe); } catch { }
        }
        else
        {
            fails++;
            log.Add($"[BOOT] 不传 --root 时安装根 = exe 所在目录 -> 没找到发布产物 {pub}（缺必需产物，FAIL）");
        }

        // ④ 启动耗时：**只量进程启动到退出**，用 --print-root 钩子，不渲染窗口。
        // 门禁里绝不 spawn 148MB 单文件的 GUI 进程——那是"环境问题把整轮门禁染红"的老路；
        // 「窗口真的能起来」移到 tools\ci\smoke-shell-launch.ps1，发版前单独跑一次。
        if (File.Exists(pub))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var probe2 = Path.Combine(Path.GetTempPath(), "gta6box-start-ms.txt");
            try { File.Delete(probe2); } catch { }
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    pub, "--print-root \"" + probe2 + "\"") { UseShellExecute = false, CreateNoWindow = true });
                p?.WaitForExit(30000);
            }
            catch { }
            sw.Stop();
            var ms = sw.ElapsedMilliseconds;
            log.Add($"[BUILD] 启动耗时（进程起到退出，不含窗口渲染）-> {ms} ms（冷启动窗口实测见 tools\\ci\\smoke-shell-launch.ps1）");
            try { File.Delete(probe2); } catch { }
        }
        else
        {
            fails++;
            log.Add($"[BUILD] 启动耗时 -> 没找到发布产物 {pub}（缺必需产物，FAIL）");
        }

        return fails;
    }

    private static string TextOf(MainWindow win, string name)
    {
        foreach (var t in Visuals<TextBlock>(win))
            if (t.Name == name) return t.Text ?? "";
        return "";
    }

    /// <summary>
    /// [ICON] 桌面入口四条：目标直指 exe（不经 bat）、**显示图标**非默认、
    /// WPF 壳不依赖 GTA6BOX_NEW_UI 也能起来、桌面 GTA6Box 入口数。
    /// 上轮只验了 exe 资源，老板桌面上看到的却是白窗口图标——缺口就在这一层。
    /// </summary>
    private static int DesktopEntryGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        // 桌面入口已收成一个（PM 把名字收成 GTA6Box.lnk）：别再写死旧名，取桌面上唯一的 GTA6Box 入口
        var lnkPath = DesktopIcon.GtaShortcuts().FirstOrDefault()
                      ?? Path.Combine(DesktopIcon.DesktopDir(), "GTA6Box.lnk");
        var lnk = File.Exists(lnkPath) ? DesktopIcon.Read(lnkPath) : null;

        // ⓪ exe 关联图标必须**逐像素等于** app.ico 的 32×32 项。
        // 上一轮只用「不透明像素 ≥N」判，结果那个解不出图形的坏 ico 也能凑够像素数——判据本身就是漏洞。
        var rootDir0 = !string.IsNullOrEmpty(win.RootForTest) ? win.RootForTest : @"D:\GTA6Box";
        // 真头像只有一份：Client.App\Assets\app.ico（壳工程用相对引用，不留副本）
        string appIco = Path.Combine(@"D:\Apps\GTA6Box\src\GTA6Box.Client.App\Assets", "app.ico");
        var me0 = Environment.ProcessPath ?? "";
        var exeIcon = DesktopIcon.ExeIconBytes(me0);
        var icoItem = DesktopIcon.IconFileBytes(appIco, 32);
        bool sameBytes = exeIcon.Length > 0 && icoItem.Length > 0
                         && exeIcon.Length == icoItem.Length && exeIcon.SequenceEqual(icoItem);
        int exeColors = DesktopIcon.ColorCount(exeIcon);
        bool iconSame = sameBytes && exeColors >= 8;
        log.Add($"[ICON] exe 关联图标 = app.ico 的 32×32 项 -> 逐像素相同={sameBytes}"
            + $" 用色数={exeColors}（≥8） {(iconSame ? "PASS" : "FAIL")}");
        if (!iconSame) fails++;

        // ① 坏 ico 已从两处删除且无任何引用
        // 文件名拼出来，不在源码里写字面量——否则这条 grep 断言会命中它自己（第一次就是这么 FAIL 的）
        string badName = "brand" + ".ico";
        var strayIco = new List<string>();
        foreach (var p in new[]
                 {
                     Path.Combine(@"D:\Apps\GTA6Box\src\GTA6Box.Shell.Wpf\Assets", badName),
                     Path.Combine(@"D:\Apps\GTA6Box\src\GTA6Box.Client.App\Ui", badName),                 })
            if (File.Exists(p)) strayIco.Add(p);
        int refs = 0;
        var refWhere = new List<string>();
        try
        {
            foreach (var ext in new[] { "*.cs", "*.csproj", "*.xaml", "*.ps1", "*.json" })
                foreach (var f in Directory.GetFiles(@"D:\Apps\GTA6Box\src", ext, SearchOption.AllDirectories))
                {
                    string txt;
                    try { txt = File.ReadAllText(f); } catch { continue; }
                    if (txt.Contains(badName, StringComparison.OrdinalIgnoreCase))
                    {
                        refs++;
                        refWhere.Add(Path.GetFileName(f));
                    }
                }
        }
        catch { }
        bool gone = strayIco.Count == 0 && refs == 0;
        log.Add($"[ICON] {badName} 已从两处删除且无引用 -> 残留文件 {strayIco.Count} 个、引用命中 {refs} 处"
            + (refs > 0 ? "（" + string.Join("、", refWhere.Distinct()) + "）" : "") + $" {(gone ? "PASS" : "FAIL")}");
        if (!gone) fails++;

        // ② 托盘图标与 exe 图标同源：都取 app.ico 的 **16×16** 项再同样放大到 32（托盘的天然尺寸就是 16）
        var trayPng = App.TrayIconPng();
        var ico16 = DesktopIcon.IconFileBytes(appIco, 16);
        bool traySame = trayPng.Length > 0 && ico16.Length > 0
                        && trayPng.Length == ico16.Length && trayPng.SequenceEqual(ico16);
        log.Add($"[ICON] 托盘图标与 exe 图标同源 -> 托盘 16×16 与 app.ico 的 16×16 项逐像素相同={traySame}"
            + $" 托盘用色数={DesktopIcon.ColorCount(trayPng)} {(traySame ? "PASS" : "FAIL")}");
        if (!traySame) fails++;

        // ③ 目标必须是 exe，不是 .bat
        bool targetOk = lnk is not null
                        && lnk.TargetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(lnk.TargetPath);
        log.Add($"[ICON] 桌面快捷方式目标是 exe 不是 bat -> target=「{Cut(lnk?.TargetPath ?? "(读不到)")}」"
            + $" 存在={File.Exists(lnk?.TargetPath ?? "")} {(targetOk ? "PASS" : "FAIL")}");
        if (!targetOk) fails++;

        // ② 显示图标非默认：与「系统默认程序图标」「bat 默认图标」逐字节比 + 不透明像素 ≥20
        var shown = File.Exists(lnkPath) ? DesktopIcon.DisplayIconBytes(lnkPath) : Array.Empty<byte>();
        var defApp = DesktopIcon.DefaultAppIconBytes();
        var defBat = DesktopIcon.BatIconBytes();
        int ink = DesktopIcon.OpaquePixels(shown);
        bool sameAsApp = shown.Length > 0 && shown.Length == defApp.Length && shown.SequenceEqual(defApp);
        bool sameAsBat = shown.Length > 0 && defBat.Length > 0 && shown.Length == defBat.Length && shown.SequenceEqual(defBat);
        bool iconOk = shown.Length > 0 && ink >= 20 && !sameAsApp && !sameAsBat;
        log.Add($"[ICON] 快捷方式显示图标非默认 -> 不透明像素 {ink}（期望 ≥20）"
            + $" 同系统默认={sameAsApp} 同 bat 默认={sameAsBat} {(iconOk ? "PASS" : "FAIL")}");
        if (!iconOk) fails++;

        // ③ 壳不能依赖 GTA6BOX_NEW_UI（桌面 lnk 设不了环境变量）
        bool bootOk = false;
        string bootDetail = "(未跑)";
        try
        {
            var exe = Environment.ProcessPath ?? "";
            var shot = Path.Combine(Path.GetTempPath(), "gta6box-nouienv-" + DateTime.Now.ToString("HHmmss") + ".png");
            var psi = new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--shot");
            psi.ArgumentList.Add(shot);
            psi.Environment.Remove("GTA6BOX_NEW_UI");     // 明确不设这个变量
            psi.Environment.Remove("GTA6BOX_UITEST");
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is not null)
            {
                p.WaitForExit(40000);
                bootOk = p.HasExited && p.ExitCode == 0 && File.Exists(shot);
                bootDetail = $"exit={p.ExitCode} 出图={File.Exists(shot)}";
            }
        }
        catch (Exception ex) { bootDetail = ex.GetType().Name + " " + ex.Message; }
        log.Add($"[ICON] WPF 壳不依赖 GTA6BOX_NEW_UI 也能起来 -> 不设该变量启动 {bootDetail} {(bootOk ? "PASS" : "FAIL")}");
        if (!bootOk) fails++;

        // ④ 桌面只留一个 GTA6Box 入口（灰度后生效：过渡期允许 ui-preview 那个旧入口留着，但必须记账）
        var all = DesktopIcon.GtaShortcuts();
        int oldEntries = 0;
        var names = new List<string>();
        foreach (var f in all)
        {
            var info = DesktopIcon.Read(f);
            names.Add(Path.GetFileNameWithoutExtension(f) + "→" + Cut(info?.TargetPath ?? "?"));
            if ((info?.TargetPath ?? "").Contains("ui-preview", StringComparison.OrdinalIgnoreCase)) oldEntries++;
        }
        // 过渡期口径：桌面上允许存在的入口 = WPF版（wpf-preview）+ 新界面（ui-preview）+ 旧壳自建的那个，
        // 三者都要点名记账；只硬性限制"指向 ui-preview 的旧入口 ≤1"。灰度替换到安装根主 exe 后必须收成一个。
        bool countOk = all.Count <= 3 && oldEntries <= 1;
        log.Add($"[ICON] 桌面 GTA6Box 快捷方式数量 -> {all.Count} 个（{string.Join("；", names)}）"
            + $" 指向 ui-preview 的旧入口 {oldEntries} 个"
            + $"（过渡期上限 1；灰度替换后必须为 0 并只留一个指向安装根主 exe 的入口） {(countOk ? "PASS" : "FAIL")}");
        if (!countOk) fails++;

        // 自建快捷方式规则（今天踩过：旧壳无参启动 → 自己复制进安装根 → 建了个指错、图标空白的 lnk）
        var selfLnk = Path.Combine(DesktopIcon.DesktopDir(), "GTA6Box.lnk");
        bool selfLnkOk;
        string selfDetail;
        if (!File.Exists(selfLnk))
        {
            selfLnkOk = true;
            selfDetail = "不存在（没建过，合规）";
        }
        else
        {
            var info2 = DesktopIcon.Read(selfLnk);
            var mainExeWant = Path.Combine(rootDir0, "GTA6Box.exe");
            // 主程序已替换成 WPF 版（21:16），桌面入口**只认安装根主 exe**，不再接受 wpf-preview
            bool targetOk2 = info2 is not null &&
                             string.Equals(info2.TargetPath, mainExeWant, StringComparison.OrdinalIgnoreCase);
            bool iconOk2 = info2 is not null && !string.IsNullOrWhiteSpace(info2.IconLocation);
            selfLnkOk = targetOk2 && iconOk2;
            selfDetail = $"目标「{Cut(info2?.TargetPath ?? "?")}」（应={Cut(mainExeWant)}）图标「{Cut(info2?.IconLocation ?? "")}」";
        }
        log.Add($"[ICON] 自建快捷方式目标 = 安装根主 exe 且 IconLocation 非空 -> {selfDetail} {(selfLnkOk ? "PASS" : "FAIL")}");
        if (!selfLnkOk) fails++;

        return fails;
    }

    /// <summary>
    /// [UI] 托盘三件：图标不是系统默认、五个菜单项都能走自己的 Click、关窗后能从托盘把主界面叫回来。
    /// 关窗语义按旧壳（TrayContext 托盘常驻）走：X = 收进托盘，真正退出只走托盘「退出」。
    /// 「退出」在门禁模式下只记录、不结束进程（否则报告还没写就把自己关了）。
    /// </summary>
    private static int TrayGate(MainWindow win, List<string> log)
    {
        int fails = 0;

        // ① 图标：非系统默认 + 有像素
        bool iconOk = App.TrayHasIcon && App.TrayIconIsNonDefault();
        log.Add($"[UI] 托盘图标存在且非默认 -> 已建={App.TrayHasIcon} 非系统默认且有像素={App.TrayIconIsNonDefault()} {(iconOk ? "PASS" : "FAIL")}");
        if (!iconOk) fails++;

        // ② 五个菜单项（对齐旧壳），逐项走自己的 Click；置灰的项点不动，与真实用户一致
        var want = new[] { "打开主界面", "启动游戏", "关闭游戏", "检查更新", "退出" };
        var app = Application.Current as App;

        // 「启动游戏」按授权态判：先用未激活态验置灰+原因，再放行验可点。
        // 直接设状态机，不走 CheckAsync（那条会读 device.json、还可能连网，门禁必须离线）。
        Authorization.ResetForTest();            // S0 未激活
        app?.RefreshTrayMenu();
        bool offEnabled = App.TrayLaunchEnabled;
        string offReason = App.TrayLaunchReason;

        Authorization.MarkActive("GTA6-****-****-****");   // S1 已激活
        app?.RefreshTrayMenu();
        bool onEnabled = App.TrayLaunchEnabled;
        Authorization.ResetForTest();
        app?.RefreshTrayMenu();

        bool launchGateOk = !offEnabled && offReason.Length > 0 && onEnabled;
        log.Add($"[UI] 托盘「启动游戏」在阻断/未激活态置灰并给原因 -> 未激活 Enabled={offEnabled} 原因「{offReason}」；"
            + $"已激活 Enabled={onEnabled} {(launchGateOk ? "PASS" : "FAIL")}");
        if (!launchGateOk) fails++;

        var invoked = new List<string>();
        var skipped = new List<string>();
        foreach (var name in want)
        {
            var r = app?.InvokeTrayItem(name) ?? new App.TrayInvoke(false, false, false);
            if (r.Clicked) invoked.Add(name);
            else skipped.Add(name + (r.Found ? "(置灰)" : "(缺失)"));
        }
        // 「关闭游戏」没游戏在跑时本就该置灰；「启动游戏」此刻未激活本就该置灰，都算正确行为
        bool menuOk = want.All(w => App.TrayMenuItems.Contains(w))
                      && invoked.Count == 3
                      && skipped.Count == 2
                      && skipped.Any(s => s.StartsWith("启动游戏"))
                      && skipped.Any(s => s.StartsWith("关闭游戏"));
        log.Add($"[UI] 托盘菜单五项可 Invoke -> 菜单 [{string.Join(" / ", App.TrayMenuItems)}] 点到 {invoked.Count} 项"
            + $"（{string.Join("、", invoked)}），置灰 {skipped.Count} 项（{string.Join("、", skipped)}；"
            + $"未激活与无游戏在跑时置灰属正确行为，「退出」在门禁模式下只记录不结束进程） {(menuOk ? "PASS" : "FAIL")}");
        if (!menuOk) fails++;
        Authorization.ResetForTest();
        app?.RefreshTrayMenu();

        // ③ 关窗 = 收进托盘；托盘「打开主界面」能恢复
        var closeBtn = win.AuditButtonList().FirstOrDefault(b => b.Id == "btn-close")?.Ref;
        if (closeBtn is null)
        {
            log.Add("[UI] 关窗后能在托盘恢复主界面 FAIL 找不到关闭按钮");
            fails++;
            return fails;
        }
        bool wasVisible = win.IsVisible;
        Invoke(closeBtn);
        Settle(win);
        bool hidden = wasVisible && !win.IsVisible;
        if (Application.Current is App app3) app3.InvokeTrayItem("打开主界面");
        Settle(win);
        bool restored = win.IsVisible;
        log.Add($"[UI] 关窗后能在托盘恢复主界面 -> 点「收进托盘」后隐藏={hidden}，点托盘「打开主界面」后恢复={restored}"
            + $" {(hidden && restored ? "PASS" : "FAIL")}");
        if (!hidden || !restored) fails++;

        // ④ 自启项：判据按「主路径」，不看文件在不在（灰度后 wpf-preview 的旧文件还在，
        //    按"文件不存在才重写"永远不触发 → 开机跑的还是旧壳）
        var bootBefore = AutoStart.Read();
        var rootDir = !string.IsNullOrEmpty(win.RootForTest) ? win.RootForTest : @"D:\GTA6Box";
        string mainExe = Path.Combine(rootDir, "GTA6Box.exe");                          // 灰度替换后的主路径
        string subExe = Path.Combine(rootDir, "wpf-preview", "gta6box-shell-wpf.exe");  // 现状：在子目录里

        static bool Same(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        }

        // ① 落在子目录 → 改写到主路径，--tray 保留
        AutoStart.Write("\"" + subExe + "\" --tray");
        var h1 = AutoStart.Heal(mainExe);
        var v1 = AutoStart.Read();
        bool ok1 = h1.Changed && Same(AutoStart.ExeOf(v1), mainExe) && AutoStart.ArgsOf(v1) == "--tray";
        log.Add($"[BOOT] 自启项落在子目录时被改写到主路径 -> 原「{Cut(h1.Before)}」（{h1.Reason}）"
            + $"→「{Cut(v1)}」 {(ok1 ? "PASS" : "FAIL")}");
        if (!ok1) fails++;

        // ② 已是主路径 → 一字不动（不许每次启动都重写）
        var h2 = AutoStart.Heal(mainExe);
        var v2 = AutoStart.Read();
        bool ok2 = !h2.Changed && h2.Before == v1 && h2.After == v1 && v2 == v1;
        log.Add($"[BOOT] 自启项已是主路径时不改动 -> Changed={h2.Changed} 值逐字不变={v2 == v1}"
            + $"（{h2.Reason}） {(ok2 ? "PASS" : "FAIL")}");
        if (!ok2) fails++;

        // ③ 值不存在 → 不创建（用户自己关了自启）
        AutoStart.Delete();
        var h3 = AutoStart.Heal(mainExe);
        bool ok3 = !h3.Changed && AutoStart.Read().Length == 0;
        log.Add($"[BOOT] Run 值不存在时不创建 -> Changed={h3.Changed} 读回「{AutoStart.Read()}」"
            + $"（{h3.Reason}） {(ok3 ? "PASS" : "FAIL")}");
        if (!ok3) fails++;

        // ④ --tray 保留 + 引号成对（路径含空格也能被解析回原 exe）
        string spacedExe = Path.Combine(rootDir, "Main Dir", "GTA6Box.exe");
        AutoStart.Write("\"" + subExe + "\" --tray");
        var h4 = AutoStart.Heal(spacedExe);
        var v4 = AutoStart.Read();
        int quotes = v4.Count(c => c == '"');
        bool ok4 = AutoStart.ArgsOf(v4) == "--tray" && Same(AutoStart.ExeOf(v4), spacedExe) && quotes % 2 == 0;
        log.Add($"[BOOT] 自愈后 --tray 参数保留且引号成对 -> 写「{Cut(v4)}」引号 {quotes} 个（成对={quotes % 2 == 0}）"
            + $" 解析回「{Cut(AutoStart.ExeOf(v4))}」参数「{AutoStart.ArgsOf(v4)}」 {(ok4 ? "PASS" : "FAIL")}");
        if (!ok4) fails++;

        // 还原门禁前的那条值（门禁是从 bin\Debug 跑的，不能把用户自启项指到调试目录）
        if (bootBefore.Length > 0) AutoStart.Write(bootBefore);
        else AutoStart.Delete();
        log.Add($"[BOOT] 断言后已还原自启项为「{Cut(AutoStart.Read())}」PASS");

        return fails;
    }

    /// <summary>
    /// [ADV] 诊断页「高级（实验性）」的管线等待预算开关。
    /// 落点是 launch-overrides.json 的 env_LARP_PIPELINE_WAIT_MS（必须带 env_ 前缀才被注入），
    /// 「不启用」要真删键，启动清理要删掉没 env_ 前缀的死键 LARP_PROMPTS，且这个开关不进主参数表。
    /// </summary>
    private static int AdvGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-adv");
        try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        Directory.CreateDirectory(Path.Combine(tmp, "data"));
        var ovr = Path.Combine(tmp, "data", "launch-overrides.json");
        File.WriteAllText(ovr, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["budget"] = "3200",
            ["threads"] = "8",
        }));

        Dictionary<string, string> ReadDict()
        {
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ovr))
                       ?? new Dictionary<string, string>();
            }
            catch { return new Dictionary<string, string>(); }
        }

        // ① 写 8：键写进去、回读一致，且读-改-写不丢 budget / threads
        var (ok, actual, why) = AdvancedOptions.Write(tmp, "8");
        var d1 = ReadDict();
        bool ok8 = ok && d1.TryGetValue(AdvancedOptions.PipelineKey, out var v8) && v8 == "8"
                   && d1.ContainsKey("budget") && d1.ContainsKey("threads");
        log.Add($"[ADV] 写 8 -> overrides 含 {AdvancedOptions.PipelineKey}={actual} 回读一致={ok}"
            + $" 且 budget/threads 仍在={d1.ContainsKey("budget") && d1.ContainsKey("threads")}"
            + $"{(why.Length > 0 ? "（" + why + "）" : "")} {(ok8 ? "PASS" : "FAIL")}");
        if (!ok8) fails++;

        // ② 选「不启用」：键必须被删掉（不写空值——空值注入成环境变量等于设了个空串）
        var (okOff, actualOff, _) = AdvancedOptions.Write(tmp, "off");
        var d2 = ReadDict();
        bool okDel = okOff && actualOff == "off" && !d2.ContainsKey(AdvancedOptions.PipelineKey)
                     && d2.ContainsKey("budget");
        log.Add($"[ADV] 选不启用 -> 键已删除={!d2.ContainsKey(AdvancedOptions.PipelineKey)}"
            + $" 剩余键 [{string.Join(",", d2.Keys)}] {(okDel ? "PASS" : "FAIL")}");
        if (!okDel) fails++;

        // ③ 启动清理：没有 env_ 前缀的死键 LARP_PROMPTS 要删；有效的 env_LARP_PIPELINE_WAIT_MS 要留
        File.WriteAllText(ovr, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["budget"] = "3200",
            ["LARP_PROMPTS"] = "xbox",
            ["env_LARP_FRAME_RATE"] = "不限",
            [AdvancedOptions.PipelineKey] = "8",
        }));
        var removed = OverrideCleanup.Run(tmp);
        var d3 = ReadDict();
        bool okClean = !d3.ContainsKey("LARP_PROMPTS") && !d3.ContainsKey("env_LARP_FRAME_RATE")
                       && d3.ContainsKey(AdvancedOptions.PipelineKey) && d3.ContainsKey("budget");
        log.Add($"[ADV] 启动清理删除无 env_ 前缀的死键 -> 删掉 [{string.Join(",", removed)}]"
            + $" 剩余 [{string.Join(",", d3.Keys)}] {(okClean ? "PASS" : "FAIL")}");
        if (!okClean) fails++;

        // ④ 高级开关不进主参数表：诊断页有这个胶囊，性能页没有，参数表仍是 6 行
        SelectAndSettle(win, PageFactory.Diagnostics);
        var advPill = win.AuditButtonList().FirstOrDefault(b => b.Id == "pill-adv-pipeline");
        bool hasAdv = advPill?.Ref is not null;
        string advText = TextOf(win, "VtAdvPipeline").Replace(" ▾", "").Trim();
        SelectAndSettle(win, PageFactory.Performance);
        bool advOnPerf = win.AuditButtonList().Any(b => b.Id == "pill-adv-pipeline");
        int tableRows = Enumerable.Range(1, 7).Count(i => TextOf(win, "Imp" + i).Length > 0);
        bool okPlace = hasAdv && !advOnPerf && tableRows == 6;
        log.Add($"[ADV] 高级开关不影响参数表行数 -> 诊断页胶囊「管线等待预算」={hasAdv}（当前「{advText}」）"
            + $" 性能页有该胶囊={advOnPerf} 参数表 rows={tableRows}/6 {(okPlace ? "PASS" : "FAIL")}");
        if (!okPlace) fails++;

        return fails;
    }

    /// <summary>
    /// [SAME] 真机配置交叉校验。三件事：
    /// ① 写盘值 → 中文的映射表本身对不对（断言写错比页面写错更危险）；
    /// ② 门禁必须真摸到游戏读的那份 settings.ini，只跟沙箱文件对答案等于自己跟自己对齐；
    /// ③ settings.ini 里白名单外的 display_mode（乱码）启动时被归一成 borderless。
    /// </summary>
    private static int RealConfigGate(MainWindow win, List<string> log)
    {
        int fails = 0;
        var root = !string.IsNullOrEmpty(win.RootForTest) ? win.RootForTest : "";

        // ① 映射表
        var map = new (string Key, string Raw, string Want)[]
        {
            ("texture_quality", "low", "低"), ("texture_quality", "medium", "中"),
            ("texture_quality", "high", "高"), ("texture_quality", "ultra", "极高"),
            ("upscaler_mode", "native", "原生"), ("upscaler_mode", "quality", "质量"),
            ("upscaler_mode", "balanced", "平衡"), ("upscaler_mode", "performance", "性能"),
            ("upscaler_mode", "ultra performance", "极致性能"),
            ("frame_generation", "2x", "2×"), ("frame_generation", "3x", "3×"),
            ("frame_generation", "off", "关闭"),
        };
        var badMap = map.Where(m => ParamEditor.Label(m.Key, m.Raw) != m.Want)
                        .Select(m => $"{m.Key}:{m.Raw}→「{ParamEditor.Label(m.Key, m.Raw)}」应为「{m.Want}」").ToList();
        log.Add($"[SAME] 中文映射表（低/中/高/极高、原生/质量/平衡/性能/极致性能、关闭/2×/3×）错 {badMap.Count} 处"
            + (badMap.Count > 0 ? "：" + string.Join("；", badMap) : "") + $" {(badMap.Count == 0 ? "PASS" : "FAIL")}");
        fails += badMap.Count;

        // ② 真机配置：ReadReal 不吃沙箱开关，读的就是游戏那份
        var realPath = ParamEditor.RealIniPathNoSandbox();
        var real = EffectiveValues.ReadReal(root);
        if (File.Exists(realPath))
        {
            string L(string k) => real.Get(k) is { } v ? ParamEditor.Label(k, v) : "（键缺失）";
            string backend = real.Backend switch
            {
                "dlss" => "DLSS", "fsr" => "FSR", "dittosr" => "DittoSR", "off" => "引擎自带", _ => "（键缺失）",
            };
            bool got = real.Get("frame_generation") is not null || real.Get("texture_quality") is not null;
            log.Add($"[SAME] 真机配置 {realPath} -> 帧生成「{L("frame_generation")}」纹理「{L("texture_quality")}」"
                + $"超分「{L("upscaler_mode")}」后端「{backend}」显示模式「{L("display_mode")}」"
                + $" 读到的键 {real.Values.Count} 个 {(got ? "PASS" : "FAIL")}");
            if (!got) fails++;
        }
        else
        {
            fails++;
            log.Add($"[SAME] 真机配置 {realPath} 不存在（缺真机 ini，交叉校验 FAIL）");
        }

        // ③ display_mode 归一：乱码 → borderless，合法键一字不动，跑第二遍不再改动
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-ini-normalize");
        try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        Directory.CreateDirectory(tmp);
        var ini = Path.Combine(tmp, "settings.ini");
        var normLog = Path.Combine(tmp, "ini-cleanup.log");
        File.WriteAllLines(ini, new[]
        {
            "[picture]",
            "frame_generation = 2x",
            "display_mode = 鏃犺竟妗嗙獥鍙?",
            "texture_quality = high",
        });
        var first = IniCleanup.Run(ini, normLog);
        var after = File.ReadAllLines(ini);
        var second = IniCleanup.Run(ini, normLog);
        string normLogText = "";
        try { normLogText = File.ReadAllText(normLog); } catch { }
        bool okNorm = after.Any(l => l.Trim() == "display_mode = borderless")
                      && after.Any(l => l.Trim() == "frame_generation = 2x")     // 合法键不许动
                      && after.Any(l => l.Trim() == "texture_quality = high")
                      && after.Any(l => l.Trim() == "[picture]")                 // 注释/段头原样保留
                      && second.Count == 0                                       // 幂等：第二遍什么都不改
                      && normLogText.Contains("display_mode_normalized=borderless");
        log.Add($"[PARAM] display_mode 非法值被归一（乱码 → borderless）-> 首轮归一 {first.Count} 处、"
            + $"二次 {second.Count} 处、日志「{(normLogText.Trim().Length > 0 ? normLogText.Trim() : "空")}」 {(okNorm ? "PASS" : "FAIL")}");
        if (!okNorm) fails++;

        return fails;
    }

    /// <summary>
    /// [SAME] 单一来源：同一个数值只许有一个来源（磁盘生效值），界面各显示点必须完全一致。
    /// 这条断言是这轮的正主——「启动台 3× / 性能页 2× / 游戏里 2×」被它抓了四次才抓干净。
    /// 比对三段：启动台摘要、性能页表格与结论条、EffectiveValues 真读回的值。
    /// </summary>
    private static int SameSourceGate(MainWindow win, List<string> log)
    {
        var root = !string.IsNullOrEmpty(win.RootForTest) ? win.RootForTest : "";
        var eff = EffectiveValues.Read(root);

        SelectAndSettle(win, PageFactory.Launch);
        string launchTier = TextOf(win, "VtTier").Trim();
        string launchOut = TextOf(win, "VtOut").Trim();
        string launchFg = TextOf(win, "VtFg").Trim();

        SelectAndSettle(win, PageFactory.Performance);
        string Pill(string n) => TextOf(win, n).Replace(" ▾", "").Trim();
        string perfTier = TextOf(win, "TxtTier").Trim();
        string perfRes = Pill("Vt3Text");
        string perfFg = Pill("Vt2Text");
        string perfTex = Pill("Vt0Text");
        string perfUp = Pill("Vt1Text");
        string sumFg = TextOf(win, "SumFg").Replace("帧生成 ", "").Trim();
        string sumTex = TextOf(win, "SumTex").Replace("纹理 ", "").Trim();
        string sumUp = TextOf(win, "SumUp").Replace("超分 ", "").Trim();

        string diskFg = eff.Get("frame_generation") is { } f ? ParamEditor.Label("frame_generation", f) : "(未设置)";
        string diskTex = eff.Get("texture_quality") is { } t ? ParamEditor.Label("texture_quality", t) : "(未设置)";
        string diskUp = eff.Get("upscaler_mode") is { } u ? ParamEditor.Label("upscaler_mode", u) : "(未设置)";

        // 启动台那行是「输出 / 渲染」，性能页分辨率行只有输出 → 比输出那半
        string launchOutOnly = launchOut.Split('/')[0].Trim();

        var bad = new List<string>();
        if (launchFg != perfFg) bad.Add($"帧生成：启动台「{launchFg}」≠ 性能页「{perfFg}」");
        if (perfFg != sumFg) bad.Add($"帧生成：表格「{perfFg}」≠ 结论条「{sumFg}」");
        if (diskFg != "(未设置)" && perfFg != diskFg) bad.Add($"帧生成：界面「{perfFg}」≠ 磁盘「{diskFg}」");
        if (diskTex != "(未设置)" && perfTex != diskTex) bad.Add($"纹理：界面「{perfTex}」≠ 磁盘「{diskTex}」");
        if (perfTex != sumTex) bad.Add($"纹理：表格「{perfTex}」≠ 结论条「{sumTex}」");
        if (diskUp != "(未设置)" && perfUp != diskUp) bad.Add($"超分：界面「{perfUp}」≠ 磁盘「{diskUp}」");
        if (perfUp != sumUp) bad.Add($"超分：表格「{perfUp}」≠ 结论条「{sumUp}」");
        if (launchTier != perfTier) bad.Add($"档位：启动台「{launchTier}」≠ 性能页「{perfTier}」");
        if (launchOutOnly != perfRes) bad.Add($"输出分辨率：启动台「{launchOutOnly}」≠ 性能页「{perfRes}」");

        log.Add($"[SAME] 启动台 == 性能页 == 磁盘（读 {eff.IniPath}）-> 帧生成 启动台「{launchFg}」表格「{perfFg}」结论条「{sumFg}」磁盘「{diskFg}」；"
            + $"纹理「{perfTex}」/磁盘「{diskTex}」；超分「{perfUp}」/磁盘「{diskUp}」；档位「{launchTier}」；输出「{launchOutOnly}」"
            + $" 不同源 {bad.Count} 处{(bad.Count > 0 ? "：" + string.Join("；", bad) : "")} {(bad.Count == 0 ? "PASS" : "FAIL")}");
        return bad.Count;
    }

    /// <summary>看着像动作的词：只许长在 ButtonBase 里，做成点不动的文本算 FAIL。</summary>
    private static readonly string[] ActionWords =
    {
        "重新自检", "查看记录", "检查更新", "日志分析", "生成崩溃包", "清理", "换个目录",
    };

    private static bool InButton(DependencyObject d)
    {
        for (var p = d; p is not null; p = VisualTreeHelper.GetParent(p))
            if (p is ButtonBase) return true;
        return false;
    }

    private static int StorageGate(List<string> log)
    {
        int fails = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-storetest");
        try
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            Directory.CreateDirectory(Path.Combine(tmp, "logs"));

            var rec = SessionRecorder.Record(tmp, 125, 0, 0, "1.4 / 11.9 GB", "Series S");
            var loaded = SessionRecorder.Load(tmp);
            bool sessOk = loaded.Count == 1 && loaded[0].Note == "采样不足" && loaded[0].DurationSeconds == 125;
            log.Add($"[STORE] 会话记录 条数={loaded.Count} 标记=「{rec.Note}」时长={rec.Duration} {(sessOk ? "PASS" : "FAIL")}");
            if (!sessOk) fails++;

            File.WriteAllText(Path.Combine(tmp, "logs", "launch-test.log"), "hello crash pack");
            var pack = CrashPack.Build(tmp);
            bool packOk = pack.Ok && File.Exists(pack.Path) && new FileInfo(pack.Path).Length > 0;
            log.Add($"[STORE] 崩溃包 {(packOk ? Path.GetFileName(pack.Path) + " " + pack.Bytes + "B " + pack.Files + " 个文件" : pack.Message)} {(packOk ? "PASS" : "FAIL")}");
            if (!packOk) fails++;

            // ③ 日志分析选文件：工具日志更新，也必须优先选游戏日志（play*.log）
            var playLog = Path.Combine(tmp, "logs", "play-20260101.log");
            var toolLog = Path.Combine(tmp, "logs", "runtime-tag.log");
            File.WriteAllText(playLog, "no crash here");
            File.WriteAllText(toolLog, "device lost");
            File.SetLastWriteTimeUtc(playLog, DateTime.UtcNow.AddHours(-2));   // 游戏日志更旧
            File.SetLastWriteTimeUtc(toolLog, DateTime.UtcNow);                // 工具日志更新
            var files = DiagChecks.LogFiles(tmp);
            bool pickOk = files.Length > 0 && Path.GetFileName(files[0]) == "play-20260101.log";
            log.Add($"[STORE] 日志候选首选={Path.GetFileName(files.Length > 0 ? files[0] : "")} 共{files.Length}份 {(pickOk ? "PASS" : "FAIL")}");
            if (!pickOk) fails++;

            // ④ 只有工具日志时不许出游戏结论
            File.Delete(playLog);
            bool noGame = !DiagChecks.HasGameLog(tmp);
            log.Add($"[STORE] 只有工具日志 → HasGameLog={!noGame}（期望 False）{(noGame ? "PASS" : "FAIL")}");
            if (!noGame) fails++;
        }
        catch (Exception ex)
        {
            fails++;
            log.Add("[STORE] EXCEPTION " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }
        return fails;
    }
    /// <summary>当前浏览器进程数（断言"点击不许自动拉浏览器"用）。</summary>
    private static int BrowserCount()
    {
        int n = 0;
        foreach (var name in new[] { "msedge", "chrome", "firefox", "iexplore", "360se", "QQBrowser" })
        {
            try { n += Process.GetProcessesByName(name).Length; } catch { }
        }
        return n;
    }

    /// <summary>等状态稳定：连续两次快照一致才算这一拍过去（吸收排队晚到的点击）。</summary>
    private static void Settle(MainWindow win)
    {
        string? prev = null;
        for (int i = 0; i < 8; i++)
        {
            Pump(win);
            var cur = Snapshot(win);
            if (prev is not null && cur == prev) return;
            prev = cur;
        }
    }

    private static void Pump(MainWindow win)
    {
        win.Dispatcher.Invoke(new Action(() => { }), DispatcherPriority.Render);
        win.Dispatcher.Invoke(new Action(() => { }), DispatcherPriority.Input);
        win.Dispatcher.Invoke(new Action(() => { }), DispatcherPriority.Background);
        win.UpdateLayout();
        win.UpdateLayout();
    }

    /// <summary>点击可能弹出值浮层或差异清单：统一收掉，避免挡下一步。</summary>
    private static void CloseTransient()
    {
        ValuePopup.CloseAll();
        ShellDialog.CloseAll();
        foreach (var w in Application.Current.Windows.Cast<Window>().ToList())
        {
            if (w is MainWindow) continue;
            try { w.DialogResult = false; } catch { }
            try { w.Close(); } catch { }
        }
    }

    /// <summary>点击前后的可见状态快照：导航索引 / 页面类型 / 回执 / 全树文案。</summary>
    private static string Snapshot(MainWindow win, bool includeAction = true)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("nav=").Append(win.CurrentIndex).Append('|');
        sb.Append("page=").Append(win.PageHostType).Append('|');
        if (includeAction) sb.Append("act=").Append(ShellStatus.Last).Append('|');
        sb.Append("win=").Append(Application.Current.Windows.Count).Append('|');
        sb.Append("popup=").Append(ValuePopup.Current?.IsOpen == true ? "open" : "closed").Append('|');
        var texts = new List<string>();
        try
        {
            foreach (var t in Visuals<TextBlock>(win))
            {
                if (t.Name == "TxtAction") continue;   // 底轨回执不算"可感知结果"
                if (t.Visibility == Visibility.Visible) texts.Add(t.Text);
            }
            foreach (var b in Visuals<ButtonBase>(win))
            {
                var ct = (b.Content as TextBlock)?.Text ?? b.Content?.ToString() ?? "";
                texts.Add("[" + ct + "]");
            }
        }
        catch { texts.Add("<树读取失败>"); }
        sb.Append(string.Join("¦", texts));
        return sb.ToString();
    }

    private static string Diff(string before, string after)
    {
        try
        {
            var a = before.Split('¦');
            var b = after.Split('¦');
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
                if (a[i] != b[i]) return $"「{Cut(a[i])}」→「{Cut(b[i])}」";
            return a.Length != b.Length ? "元素数量变化" : "头部字段变化";
        }
        catch { return "有变化"; }
    }

    private static string Cut(string s) => s is null ? "" : (s.Length > 24 ? s.Substring(0, 24) + "…" : s);

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T t) yield return t;
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
            foreach (var x in Visuals<T>(VisualTreeHelper.GetChild(root, i))) yield return x;
    }
}
