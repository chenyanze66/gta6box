using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [NET] 壳心跳断言（P0：新壳没有心跳 → 用户升级后从后台消失）。
///
/// 判据是一个"假的发送器"数出来的人头，不是读代码：
///   ① 启动即报一次 running=true（不等第一个 60 秒）；
///   ② 定时器间隔就是 60000ms；
///   ③ 退出时补报 running=false；
///   ④ 发送失败（网络错/500）不抛、不影响界面运行；
///   ⑤ client_ver 不是空串也不是 0.0.0.0000（否则后台永远分不清谁是谁）。
/// </summary>
internal static class ShellHeartbeatAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;
        var sent = new List<bool>();
        Func<bool, Task<bool>> recorder = r => { lock (sent) sent.Add(r); return Task.FromResult(true); };

        try
        {
            // ① 启动即报 + ② 间隔 60 秒
            ShellHeartbeat.SenderForTest = recorder;
            lock (sent) sent.Clear();
            ShellHeartbeat.Start("");
            WaitFor(() => { lock (sent) return sent.Count >= 1; }, 3000);
            bool started;
            int firstCount;
            lock (sent) { firstCount = sent.Count; started = sent.Count >= 1 && sent[0]; }
            int interval = ShellHeartbeat.TimerIntervalForTest;
            log.Add($"[NET] ① 启动即报 running=true -> 次数={firstCount} 间隔={interval}ms"
                + $" {(started && interval == ShellHeartbeat.IntervalMs ? "PASS" : "FAIL")}");
            if (!(started && interval == ShellHeartbeat.IntervalMs)) fails++;

            // ③ 退出补报 running=false
            lock (sent) sent.Clear();
            ShellHeartbeat.StopAndReportExit();
            bool exitSent;
            int exitCount;
            lock (sent) { exitCount = sent.Count; exitSent = sent.Count >= 1 && sent[^1] == false; }
            log.Add($"[NET] ② 退出上报 running=false -> 次数={exitCount} {(exitSent ? "PASS" : "FAIL")}");
            if (!exitSent) fails++;

            // ④ 发送失败不许抛、不许把壳搞崩
            ShellHeartbeat.SenderForTest = _ => Task.FromResult(false);
            bool noThrow = true;
            try { var ok = ShellHeartbeat.SendOnce(true).GetAwaiter().GetResult(); noThrow = !ok; }
            catch { noThrow = false; }
            ShellHeartbeat.SenderForTest = _ => throw new InvalidOperationException("mock network down");
            try { ShellHeartbeat.SendOnce(true).GetAwaiter().GetResult(); }
            catch { noThrow = false; }   // 抛出来就算失败：容错必须在 ShellHeartbeat 内部吃掉
            log.Add($"[NET] ③ 心跳失败（返回 false / 抛异常）不影响界面 -> 未抛={noThrow} {(noThrow ? "PASS" : "FAIL")}");
            if (!noThrow) fails++;

            // ⑤ 版本号必须是真版本，不是占位
            var ver = GTA6Box.Client.Core.UpdateClient.ClientVersion;
            bool verOk = !string.IsNullOrWhiteSpace(ver) && ver != "0.0.0.0000";
            log.Add($"[NET] ④ client_ver=\"{ver}\" 非占位 {(verOk ? "PASS" : "FAIL")}");
            if (!verOk) fails++;
        }
        catch (Exception ex)
        {
            fails++;
            log.Add($"[NET] EXCEPTION {ex.GetType().Name} {ex.Message} FAIL");
        }
        finally
        {
            ShellHeartbeat.StopAndReportExit();
            ShellHeartbeat.SenderForTest = null;
        }
        return fails;
    }

    private static void WaitFor(Func<bool> cond, int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (cond()) return;
            try
            {
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                    () => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            catch { }
            System.Threading.Thread.Sleep(20);
        }
    }
}
