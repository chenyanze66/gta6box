using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [UPD] 自动检查更新的断言（P0：新壳把这条路整条丢了）。
///
/// 判据：
///   ① 启动后**不点按钮也会查一次**（首查定时器真的触发，走的是 ShellUpdateCheck 这条入口）；
///   ② 周期就是 5 分钟、首查 30 秒（常量 + 定时器实际 Interval 双验）；
///   ③ 游戏运行中不检查（计数不增、日志有 game_running 留痕）；
///   ④ 检查失败（抛异常）不弹窗、不阻塞、不把壳搞崩。
/// </summary>
internal static class UpdateScheduleAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gta6box-updsched");
        try { if (System.IO.Directory.Exists(root)) System.IO.Directory.Delete(root, true); } catch { }
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "data"));

        int hit = 0;
        var prevOverride = ShellUpdateCheck.Override;
        var prevRunning = ShellUpdateCheck.GameRunningForTest;
        try
        {
            // ① 首查真的会触发：周期注入成 150ms / 周期 10 分钟，等 1.5 秒看有没有跑
            ShellUpdateCheck.GameRunningForTest = false;
            ShellUpdateCheck.Override = _ => { hit++; return Task.FromResult(false); };
            UpdateScheduler.Start(root, firstMs: 150, intervalMs: 600_000);
            bool firstFired = WaitFor(() => hit >= 1, 3000);
            UpdateScheduler.Stop();
            if (!firstFired) log.Add("[UPD] FAIL 等待启动后自动检查超时（3000ms）");
            bool scheduled = firstFired && hit >= 1;
            log.Add($"[UPD] ① 启动后自动检查一次（不点按钮）-> 等待完成={firstFired} 触发次数={hit} {(scheduled ? "PASS" : "FAIL")}");
            if (!scheduled) fails++;

            // ② 周期与首查时长
            UpdateScheduler.Start(root, UpdateScheduler.FirstCheckMs, UpdateScheduler.IntervalMs);
            int first = UpdateScheduler.FirstIntervalForTest;
            int loop = UpdateScheduler.LoopIntervalForTest;
            UpdateScheduler.Stop();
            bool periods = UpdateScheduler.FirstCheckMs == 30_000 && UpdateScheduler.IntervalMs == 300_000
                           && first == 30_000 && loop == 300_000;
            log.Add($"[UPD] ② 首查={first}ms 周期={loop}ms（期望 30000 / 300000） {(periods ? "PASS" : "FAIL")}");
            if (!periods) fails++;

            // ③ 游戏运行中不检查
            int before = hit;
            ShellUpdateCheck.GameRunningForTest = true;
            ShellUpdateCheck.RunOnceAsync(root, "assert_running").GetAwaiter().GetResult();
            bool noCheck = hit == before;
            bool logged = ShellUpdater.LogTailForTest(root).Any(l => l.Contains("shell_check_skip=game_running"));
            log.Add($"[UPD] ③ 游戏运行中不检查 -> 次数不变={noCheck} 留痕={logged} {(noCheck && logged ? "PASS" : "FAIL")}");
            if (!(noCheck && logged)) fails++;

            // ④ 检查失败不抛、不阻塞
            ShellUpdateCheck.GameRunningForTest = false;
            ShellUpdateCheck.Override = _ => throw new InvalidOperationException("mock network down");
            bool noThrow = true;
            try
            {
                var t = ShellUpdateCheck.RunOnceAsync(root, "assert_fail");
                if (!t.Wait(5000)) noThrow = false;            // 不许挂住
                if (t.IsCompletedSuccessfully && t.Result) noThrow = false;
            }
            catch { noThrow = false; }
            log.Add($"[UPD] ④ 检查失败不抛不阻塞 -> 未抛={noThrow} {(noThrow ? "PASS" : "FAIL")}");
            if (!noThrow) fails++;
        }
        catch (Exception ex)
        {
            fails++;
            log.Add($"[UPD] EXCEPTION {ex.GetType().Name} {ex.Message} FAIL");
        }
        finally
        {
            UpdateScheduler.Stop();
            ShellUpdateCheck.Override = prevOverride;
            ShellUpdateCheck.GameRunningForTest = prevRunning;
            try { System.IO.Directory.Delete(root, true); } catch { }
        }
        return fails;
    }

    private static bool WaitFor(Func<bool> cond, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (cond()) return true;
            try
            {
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                    () => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            catch { }
            System.Threading.Thread.Sleep(20);
        }
        return cond();
    }
}
