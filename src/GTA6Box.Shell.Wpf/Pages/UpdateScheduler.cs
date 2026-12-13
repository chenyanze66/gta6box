using System;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 后台自动检查更新（**新壳之前完全没有这个**，是相对旧壳的功能退化）：
/// 装上新壳的用户只要不手动点按钮，就永远拿不到后续任何更新——后面所有发版都送不出去。
///
/// 口径沿用旧壳（`TrayContext.cs`：启动 30 秒后先跑一次 + 每 5 分钟一次）：
///   ① 启动 30 秒后检查一次（等 UI 起来，别跟启动抢磁盘）；
///   ② 之后每 5 分钟一次；
///   ③ 游戏运行中跳过（判在 ShellUpdateCheck 里）；
///   ④ 失败静默（ShellUpdateCheck 里 try/catch + 一行 ASCII 日志）。
///
/// 检查本身是同步下载（`TryFromLatest`），**必须在后台线程跑**，不许压 UI 线程。
/// </summary>
internal static class UpdateScheduler
{
    /// <summary>启动后首次检查延时（旧壳 30 秒）。</summary>
    public const int FirstCheckMs = 30_000;
    /// <summary>周期（旧壳 5 分钟）。</summary>
    public const int IntervalMs = 5 * 60_000;

    private static DispatcherTimer? _first;
    private static DispatcherTimer? _loop;
    private static string _root = "";

    internal static int FirstIntervalForTest => (int)(_first?.Interval.TotalMilliseconds ?? 0);
    internal static int LoopIntervalForTest => (int)(_loop?.Interval.TotalMilliseconds ?? 0);

    public static void Start(string root) => Start(root, FirstCheckMs, IntervalMs);

    /// <summary>周期可注入：断言用短周期验"真的会触发"，生产恒用 30s / 5min。</summary>
    public static void Start(string root, int firstMs, int intervalMs)
    {
        _root = root;
        Stop();

        var f = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(firstMs) };
        f.Tick += async (_, _) => { f.Stop(); await RunAsync("startup").ConfigureAwait(false); };
        _first = f;
        f.Start();

        var l = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
        l.Tick += async (_, _) => await RunAsync("timer").ConfigureAwait(false);
        _loop = l;
        l.Start();
    }

    public static void Stop()
    {
        try { _first?.Stop(); } catch { }
        try { _loop?.Stop(); } catch { }
        _first = null;
        _loop = null;
    }

    internal static async Task RunAsync(string reason)
    {
        try
        {
            var root = _root;
            if (string.IsNullOrEmpty(root)) return;
            await Task.Run(() => ShellUpdateCheck.RunOnceAsync(root, reason)).ConfigureAwait(false);
        }
        catch { /* 后台任务永不许把壳搞崩 */ }
    }
}
