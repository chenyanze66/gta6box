using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 「检查一次壳更新」的**唯一实现**：更新页路径与后台定时器都走这里，不新写第二套。
///
/// 命中规则 = 服务端 `client.wpf_rollout` 命中 **AND** 本地开关开；命中才下载并落 pending，
/// 界面照常用，用户正常退出时才换壳。
///
/// 三条纪律：
///   ① 游戏运行中**不检查**（别跟游戏抢 IO 和带宽，旧壳同口径）；
///   ② 门禁/自测彻底离线（GTA6BOX_UITEST 下短路由，除非断言显式用 SHELL_STAGE_ALLOW 指 mock）；
///   ③ 失败一律静默——只写 `logs\shell-update.log` 一行 ASCII，不弹窗、不阻塞界面、不许把壳搞崩。
/// </summary>
internal static class ShellUpdateCheck
{
    /// <summary>测试注入：非 null 时替代整条网络链路（mock 服务端/Mock 计数）。</summary>
    internal static Func<string, Task<bool>>? Override;
    /// <summary>测试注入：非 null 时替代游戏运行状态。</summary>
    internal static bool? GameRunningForTest;
    /// <summary>真正发起过多少次检查（被跳过的不算）。</summary>
    internal static int Runs;

    public static bool IsGameRunning()
    {
        if (GameRunningForTest is { } forced) return forced;
        try { return GTA6Box.Client.Core.GameLauncher.IsRunning(); } catch { return false; }
    }

    /// <summary>检查一次。返回是否落了 pending；跳过与失败都返回 false，且都留痕。</summary>
    public static async Task<bool> RunOnceAsync(string root, string reason = "manual")
    {
        // 单飞：首查还在下 148MB 时，第 5 分钟的 tick 不许再起一份下载
        if (System.Threading.Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            ShellUpdater.Log(root, "shell_stage_skip=busy reason=" + reason);
            return false;
        }
        try
        {
            return await RunCoreAsync(root, reason).ConfigureAwait(false);
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _busy, 0);
        }
    }

    private static int _busy;

    private static async Task<bool> RunCoreAsync(string root, string reason)
    {
        try
        {
            ShellUpdater.Log(root, "check_enter reason=" + reason + " thread=" + Environment.CurrentManagedThreadId);
            // ① 门禁/自测彻底离线（最先判，任何情况都不碰网络）。
            //    Override 非空说明断言注入了自己的实现（本身就是离线 mock），不受这条短路影响。
            var uiTest = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GTA6BOX_UITEST"));
            var allowed = Environment.GetEnvironmentVariable("GTA6BOX_SHELL_STAGE_ALLOW") == "1";
            if (uiTest && !allowed && Override is null)
            {
                ShellUpdater.Log(root, "shell_stage_skip=uitest reason=" + reason);
                return false;
            }

            // ② 游戏运行中不检查：不跟游戏抢 IO / 带宽
            if (IsGameRunning())
            {
                ShellUpdater.Log(root, "shell_check_skip=game_running reason=" + reason);
                return false;
            }

            if (Override is not null) { Runs++; return await Override(root).ConfigureAwait(false); }

            Runs++;
            ShellUpdater.Log(root, "check_step=config");
            var cfg = AppConfig.Load(root);
            ShellUpdater.Log(root, "check_step=api_new server=" + cfg.Server);
            using var api = new ApiClient(cfg.Server, TimeSpan.FromSeconds(10));
            ShellUpdater.Log(root, "check_step=latest_begin");
            var m = await api.LatestAsync(CancellationToken.None).ConfigureAwait(false);
            ShellUpdater.Log(root, "check_step=latest_done has_client=" + (m?.Client is not null));
            var client = m?.Client;
            if (client is null)
            {
                // 服务端明确没有新壳目标：旧 pending 的期望已经失效，一并作废。
                ShellUpdater.InvalidatePending(root, "no_client");
                ShellUpdater.Log(root, "shell_stage_skip=no_client reason=" + reason);
                return false;
            }

            var deviceId = DeviceIdentity.Load(Path.Combine(root, "data", "device.json")).DeviceId;
            var hit = ShellUpdater.WpfRolloutHit(client.WpfRollout, deviceId);
            var localOn = Environment.GetEnvironmentVariable("GTA6BOX_NEW_UI") != "0";
            var url = ShellUpdater.AbsUrl(cfg.Server, client.Url);
            var ok = ShellUpdater.TryFromLatest(root, hit, localOn, url, client.Sha256, client.Version);
            ShellUpdater.Log(root,
                $"shell_stage hit={hit} bucket={ShellUpdater.BucketOf(deviceId)} local={localOn} ok={ok} ver={client.Version} reason={reason}");
            return ok;
        }
        catch (Exception ex)
        {
            ShellUpdater.Log(root, "shell_check_error=" + ex.GetType().Name + " reason=" + reason);
            return false;
        }
    }
}
