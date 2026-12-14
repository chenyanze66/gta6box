using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 后台运行环境（payload）更新检查：壳检查之后由 UpdateScheduler 驱动。
/// 只更新运行环境（UpdateClient），不重复壳检查；失败静默，只写 ASCII 日志。
/// </summary>
internal static class PayloadUpdateCheck
{
    private static int _busy;

    /// <summary>检查一次；返回是否真正更新了运行环境。跳过、已最新、失败都返回 false。</summary>
    internal static async Task<bool> RunOnceAsync(string root, string reason = "scheduler")
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        var tag = Ascii(reason);
        // 后台自己的单飞：上一轮还在下载/更新时，本轮直接让路。
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            ShellUpdater.Log(root, "payload_update_skip=busy reason=" + tag);
            return false;
        }
        try
        {
            // ① 门禁/自测离线短路，绝不碰网络。
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GTA6BOX_UITEST")))
            {
                ShellUpdater.Log(root, "payload_update_skip=uitest reason=" + tag);
                return false;
            }
            // ② 游戏运行中不更新，跟壳检查同口径。
            if (ShellUpdateCheck.IsGameRunning())
            {
                ShellUpdater.Log(root, "payload_check_skip=game_running reason=" + tag);
                return false;
            }

            var paths = new AppPaths(root);
            var id = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
            if (!id.Registered)
            {
                ShellUpdater.Log(root, "payload_update_skip=not_registered reason=" + tag);
                return false;
            }

            // ③ 跨入口单飞：手动更新正在进行时直接放弃，不并发跑 UpdateClient。
            if (!await UpdateGate.TryEnterAsync().ConfigureAwait(false))
            {
                ShellUpdater.Log(root, "payload_update_skip=gate_busy msg=update_in_progress reason=" + tag);
                return false;
            }
            try
            {
                paths.EnsureLayout();
                var cfg = AppConfig.Load(root);
                var current = paths.ReadCurrent();
                using var api = new ApiClient(cfg.Server, TimeSpan.FromSeconds(10));
                var m = await api.LatestAsync(CancellationToken.None).ConfigureAwait(false);
                var latest = m?.Latest;
                if (string.IsNullOrWhiteSpace(latest))
                {
                    ShellUpdater.Log(root, "payload_latest_missing reason=" + tag);
                    return false;
                }
                var upToDate = !string.IsNullOrWhiteSpace(current) &&
                    string.Equals(current!.Trim(), latest.Trim(), StringComparison.OrdinalIgnoreCase);
                ShellUpdater.Log(root, "payload_compare current=" + Ascii(current) + " latest=" + Ascii(latest)
                    + " up_to_date=" + upToDate + " reason=" + tag);
                if (upToDate) return false;

                ShellUpdater.Log(root, "payload_update_begin current=" + Ascii(current) + " latest=" + Ascii(latest) + " reason=" + tag);
                // UpdateClient 自己会把逐文件进度写进 logs/client.log；这里只把状态类消息留成 ASCII 摘要，
                // 逐文件进度行（以两个空格开头）不再重复灌进 shell-update.log。
                var client = new UpdateClient(paths, cfg, id, msg =>
                {
                    if (msg.StartsWith("  ", StringComparison.Ordinal)) return;
                    ShellUpdater.Log(root, "payload_client " + Ascii(msg));
                });
                var run = await client.RunOnceAsync(false, CancellationToken.None).ConfigureAwait(false);
                ShellUpdater.Log(root, "payload_update_done updated=" + run.Updated + " up_to_date=" + run.UpToDate
                    + " retry_after=" + run.RetryAfter + " bytes=" + run.BytesFetched
                    + " error=" + Ascii(run.Error) + " reason=" + tag);
                return run.Updated;
            }
            finally
            {
                UpdateGate.Exit();
            }
        }
        catch (Exception ex)
        {
            ShellUpdater.Log(root, "payload_check_error=" + ex.GetType().Name + " reason=" + tag);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>日志保持纯 ASCII：不可打印/非 ASCII 字符统一替换成问号，避免拆行。</summary>
    private static string Ascii(string? s)
    {
        if (s is null) return "(null)";
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (c < 0x20 || c > 0x7E) chars[i] = '?';
        }
        return new string(chars);
    }
}
