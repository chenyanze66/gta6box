using System;
using System.Collections.Generic;
using System.IO;
using GTA6Box.Core;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [LAUNCH] 启动失败自动取证（P0：老板那台报 -2005270523，我们只能靠推断，推断错了两次）。
///
/// 判据：
///   ① kind 就是 `launch_fail`；
///   ② 取证正文含退出码、关键环境（gpu_pci / gpu_name_mismatch / vram_mb / tier / output /
///      env_LARP_MFG_UNLOCKER / 三个组件 dll 版本 / driver）、以及 play.log 尾部；
///   ③ 门禁态不上报（门禁会故意走失败分支，不许把假数据打进生产后台），只留 ASCII 痕。
/// </summary>
internal static class LaunchFailReportAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;

        // ① kind
        bool kindOk = LaunchFailReport.Kind == "launch_fail";
        log.Add($"[LAUNCH] ① 上报 kind=「{LaunchFailReport.Kind}」 {(kindOk ? "PASS" : "FAIL")}");
        if (!kindOk) fails++;

        // ② 取证正文（沙箱造一份 play.log）
        var root = Path.Combine(Path.GetTempPath(), "gta6box-launchfail");
        try
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            Directory.CreateDirectory(Path.Combine(root, "data"));
            Directory.CreateDirectory(Path.Combine(root, "logs"));

            var paths = new AppPaths(root);
            var ver = paths.ReadCurrent();
            var logDir = (ver is { Length: > 0 })
                ? Path.Combine(root, "versions", ver, "logs")
                : Path.Combine(root, "logs");
            Directory.CreateDirectory(logDir);
            File.WriteAllLines(Path.Combine(logDir, "play.log"), new[]
            {
                "[17:15:53] play.ps1  = play.ps1",
                "[19:10:32] END: Failed launcher_return -2005270523",
            });

            var text = LaunchFailReport.BuildSummary(root, paths, -2005270523, "launcher_return");
            bool hasExit = text.Contains("exit=-2005270523");
            bool hasEnv = text.Contains("==== env ====");
            bool hasGpu = text.Contains("gpu_pci=") && text.Contains("gpu_arch=");
            bool hasVram = text.Contains("vram_mb=") && text.Contains("tier=") && text.Contains("output=");
            bool hasMfg = text.Contains("env_LARP_MFG_UNLOCKER=");
            bool hasDll = text.Contains("dll_dlss=") && text.Contains("dll_streamline=") && text.Contains("dll_d3d12core=");
            bool hasDriver = text.Contains("driver=");
            bool hasLog = text.Contains("play.log (tail 200)") && text.Contains("-2005270523");
            bool all = hasExit && hasEnv && hasGpu && hasVram && hasMfg && hasDll && hasDriver && hasLog;
            log.Add($"[LAUNCH] ② 取证正文 -> 退出码={hasExit} 环境段={hasEnv} GPU={hasGpu} 显存档位={hasVram}"
                + $" MFG实际值={hasMfg} 组件版本={hasDll} 驱动={hasDriver} play.log尾部={hasLog} {(all ? "PASS" : "FAIL")}");
            if (!all) fails++;

            // ④ host-env.log 全文必须进来（hags 那行是判断"帧生成失败是不是 HAGS 没开"的唯一直接证据）
            File.WriteAllLines(Path.Combine(logDir, "host-env.log"), new[]
            {
                "hags=off (HwSchMode=1)",
                "tdr_delay=2 (default)",
                "gpu_cache path=<root>\\cache\\larp match=True",
            });
            var text2 = LaunchFailReport.BuildSummary(root, paths, -2005270523, "launcher_return");
            bool hagsLine = text2.Contains("hags=off (HwSchMode=1)");
            bool tdrLine = text2.Contains("tdr_delay=2");
            bool cacheLine = text2.Contains("gpu_cache path=");
            bool section = text2.Contains("===== host-env.log =====");
            bool order = section && text2.IndexOf("===== host-env.log =====", StringComparison.Ordinal)
                                  < text2.IndexOf("===== play.log (tail 200) =====", StringComparison.Ordinal);
            bool ok4 = hagsLine && tdrLine && cacheLine && section && order;
            log.Add($"[LAUNCH] ④ 带 host-env.log 全文 -> 段落={section} 顺序在前={order}"
                + $" hags={hagsLine} tdr_delay={tdrLine} gpu_cache={cacheLine} {(ok4 ? "PASS" : "FAIL")}");
            if (!ok4) fails++;

            // ⑤ 文件缺失必须留 (missing)，且 play.log 段仍在（"没这个文件"与"读失败"要能区分）
            File.Delete(Path.Combine(logDir, "host-env.log"));
            var text3 = LaunchFailReport.BuildSummary(root, paths, -2005270523, "launcher_return");
            bool missing = text3.Contains("host-env.log=(missing)");
            bool logStill = text3.Contains("play.log (tail 200)");
            log.Add($"[LAUNCH] ⑤ host-env 缺失 -> 正文含(missing)={missing} play.log 段仍在={logStill}"
                + $" {(missing && logStill ? "PASS" : "FAIL")}");
            if (!(missing && logStill)) fails++;

            // ③ 门禁态不上报：调 Send 后本地只该留 launch_fail_skip=uitest，不许发网络
            var prevUi = Environment.GetEnvironmentVariable("GTA6BOX_UITEST");
            var prevAllow = Environment.GetEnvironmentVariable("GTA6BOX_SHELL_STAGE_ALLOW");
            try
            {
                Environment.SetEnvironmentVariable("GTA6BOX_UITEST", "1");
                Environment.SetEnvironmentVariable("GTA6BOX_SHELL_STAGE_ALLOW", null);
                var before = ClientLogTail(root).Length;
                LaunchFailReport.Send(root, 5, "assert");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool skipped = false;
                while (sw.ElapsedMilliseconds < 3000)
                {
                    if (File.Exists(ClientLog.FileFor(root)) &&
                        string.Join("\n", ClientLogTail(root)).Contains("launch_fail_skip=uitest")) { skipped = true; break; }
                    System.Threading.Thread.Sleep(50);
                }
                bool sent = File.Exists(ClientLog.FileFor(root)) &&
                            string.Join("\n", ClientLogTail(root)).Contains("launch_fail_sent");
                log.Add($"[LAUNCH] ③ 门禁态不上报 -> 留痕 skip={skipped} 未发送={!sent} {(skipped && !sent ? "PASS" : "FAIL")}");
                if (!(skipped && !sent)) fails++;
            }
            finally
            {
                Environment.SetEnvironmentVariable("GTA6BOX_UITEST", prevUi);
                Environment.SetEnvironmentVariable("GTA6BOX_SHELL_STAGE_ALLOW", prevAllow);
            }
        }
        catch (Exception ex)
        {
            fails++;
            log.Add($"[LAUNCH] EXCEPTION {ex.GetType().Name} {ex.Message} FAIL");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
        return fails;
    }

    private static string[] ClientLogTail(string root) => ClientLog.Tail(ClientLog.FileFor(root), 50);
}
