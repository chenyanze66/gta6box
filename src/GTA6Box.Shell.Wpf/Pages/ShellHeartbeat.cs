using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 壳心跳：**旧壳有、WPF 壳一直没有**——升到新壳的用户会从后台彻底消失
/// （在线设备数、覆盖率、shell_split、shell_fallback 全部失真，"排队"这类僵尸状态也永远刷不掉）。
///
/// 三处时机，缺一不可（旧壳同口径）：
///   ① 启动即报一次 running=true；
///   ② 每 60 秒一次（挂在 App 级，不挂在某个页面——用户停在诊断页也得报）；
///   ③ 退出报一次 running=false（OnExit 里同步等 1.5 秒，发不出去也不拦退出）。
///
/// 全包 try/catch：网络失败静默留痕、等下一次重试，不弹窗、不阻塞界面、不许把壳搞崩。
/// 复用 `ApiClient.HeartbeatAsync`，不另起一套协议。
/// </summary>
internal static class ShellHeartbeat
{
    /// <summary>心跳间隔（旧壳同值）。</summary>
    public const int IntervalMs = 60_000;

    private static DispatcherTimer? _timer;
    private static string _root = "";

    /// <summary>测试用：注入上报实现（mock 计数 / 返回失败），不注入就走真实 ApiClient。</summary>
    internal static Func<bool, Task<bool>>? SenderForTest;
    /// <summary>测试用：已上报次数与最后一次的 running 值（-1 = 还没发过）。</summary>
    internal static int SentCount;
    internal static int LastSentRunning = -1;
    /// <summary>测试用：定时器实际间隔，用来断言"就是 60 秒"。</summary>
    internal static int TimerIntervalForTest => (int)(_timer?.Interval.TotalMilliseconds ?? 0);

    public static void Start(string root)
    {
        _root = root;
        SentCount = 0;
        LastSentRunning = -1;
        try { _timer?.Stop(); } catch { }

        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(IntervalMs) };
        t.Tick += async (_, _) => await SendOnce(true).ConfigureAwait(false);
        _timer = t;
        t.Start();

        _ = SendOnce(true);       // ① 启动即报，不等第一个 Tick
    }

    /// <summary>退出时调用：停表 + 同步尽力发出 running=false。</summary>
    public static void StopAndReportExit()
    {
        try { _timer?.Stop(); } catch { }
        try { _timer = null; } catch { }
        try { Task.Run(() => SendOnce(false)).Wait(1500); } catch { }
    }

    public static async Task<bool> SendOnce(bool running)
    {
        try
        {
            if (SenderForTest is not null)
            {
                var okTest = await SenderForTest(running).ConfigureAwait(false);
                if (okTest) { SentCount++; LastSentRunning = running ? 1 : 0; }
                return okTest;
            }
            if (string.IsNullOrEmpty(_root)) return false;

            var paths = new AppPaths(_root);
            var id = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
            // 未激活/未绑定设备不报：后台没有这个 device_id 的任何记录，报了也只会制造噪声
            if (string.IsNullOrEmpty(id.DeviceId) || string.IsNullOrEmpty(id.Token)) return false;

            var cfg = AppConfig.Load(_root);
            using var api = new ApiClient(cfg.Server, TimeSpan.FromSeconds(8));
            await api.HeartbeatAsync(id.DeviceId, id.Token, running,
                UpdateClient.ClientVersion, paths.ReadCurrent(), CancellationToken.None).ConfigureAwait(false);
            SentCount++;
            LastSentRunning = running ? 1 : 0;
            return true;
        }
        catch (Exception ex)
        {
            // 失败必须留痕但不能打扰用户：写 client.log，界面一个字都不显示
            try { ClientLog.Append(_root, "heartbeat_failed running=" + running + " " + ex.GetType().Name); } catch { }
            return false;
        }
    }
}
