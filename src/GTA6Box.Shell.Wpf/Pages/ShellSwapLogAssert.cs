using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [SWAPLOG] 真机端到端抓到的两个 P1：
///   A. `gtaswap.log` 一行都没出来（bat 跑了，备份与替换都成功，日志全空）——`set LOG="%TEMP%\..."` 那种
///      写法丢日志，`CleanupOnStart` 永远读不到末行，`boot_timeout`/`crash` 上报是死的。
///   B. `CleanupOnStart` 无条件 `ClearPending`，会吞掉"已下载好、等用户退出"的更新。
///
/// 判据（全部真跑，不靠读代码猜）：
///   ① 生成的 bat 不含 `set LOG`，每条 echo 直写绝对路径，且 **`@echo off` 后第一行自建父目录**；
///   ② 真跑一次替换 → 日志存在、末行 `RESULT OK`、三步齐全、旧壳被换掉、备份是替换前的字节；
///   ③ **再启动两次壳（CleanupOnStart 跑两次）后日志仍在且末行仍是 RESULT OK**——不许被"清理"擦掉；
///   ④ 没有日志 → pending 必须保留；有 `RESULT OK` 日志 → pending 才清，且第二次不重复上报。
///
/// 全程用独立 `TempDirOverride`，不和生产共用 `%TEMP%\gta6box-shell`（并发会互相踩）。
/// </summary>
internal static class ShellSwapLogAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;
        var swapDir = Path.Combine(Path.GetTempPath(), "gta6box-swapbat-swapdir");
        var oldTemp = ShellUpdater.TempDirOverride;
        ShellUpdater.TempDirOverride = swapDir;
        try
        {
            // 起点故意**不建目录**：bat 的第一行必须自己把它建出来（P1-A 的兜底）
            try { if (Directory.Exists(swapDir)) Directory.Delete(swapDir, true); } catch { }

            var root = Path.Combine(Path.GetTempPath(), "gta6box-swapbat");
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            Directory.CreateDirectory(Path.Combine(root, "data"));

            var target = Path.Combine(root, "GTA6Box.exe");
            var newShell = Path.Combine(Path.GetTempPath(), "gta6box-swapbat-new.bin");
            File.WriteAllText(target, "OLD-SHELL-BYTES");
            File.WriteAllText(newShell, "NEW-SHELL-BYTES-WITH-MORE-LENGTH");
            var sha = ShellUpdater.Sha256Of(newShell);
            File.WriteAllText(ShellUpdater.PendingPath(root),
                JsonSerializer.Serialize(new ShellUpdater.Pending(newShell, sha, "test", DateTime.Now.ToString("s"))));

            bool generated = ShellUpdater.LaunchSwapper(root, target, launchShell: false);
            var batText = ShellUpdater.SwapBatText();
            bool noSetVar = batText.Length > 0 && !batText.Contains("set LOG", StringComparison.OrdinalIgnoreCase);
            bool absEvery = batText.Split('\n')
                .Where(l => l.TrimStart().StartsWith("echo ", StringComparison.OrdinalIgnoreCase))
                .All(l => l.Contains(ShellUpdater.SwapLogFileForTest, StringComparison.OrdinalIgnoreCase));
            bool selfMkdir = batText.Contains("if not exist \"" + swapDir + "\" mkdir", StringComparison.OrdinalIgnoreCase);
            bool hasBackupCopy = batText.Contains("shell-pending-swap.exe", StringComparison.OrdinalIgnoreCase);
            bool noStart = !batText.Contains("start \"\"", StringComparison.OrdinalIgnoreCase);
            bool genOk = generated && noSetVar && absEvery && selfMkdir && hasBackupCopy && noStart;
            log.Add($"[SWAPLOG] ① bat 生成 -> 未用 set LOG={noSetVar} 每条 echo 直写绝对路径={absEvery}"
                + $" 自建父目录={selfMkdir} 含备份步={hasBackupCopy} launchShell:false 不含 start={noStart} {(genOk ? "PASS" : "FAIL")}");
            if (!genOk) fails++;

            fails += RunRealSwap(root, target, newShell, sha, log);
            fails += LogSurvivesRestart(log);
            fails += CleanupGate(log);

            try { File.Delete(newShell); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
        finally
        {
            ShellUpdater.TempDirOverride = oldTemp;
            try { Directory.Delete(swapDir, true); } catch { }
        }
        return fails;
    }

    private static int RunRealSwap(string root, string target, string newShell, string sha, List<string> log)
    {
        int fails = 0;
        // bat 里会 taskkill GTA6Box.exe：真机上有人开着客户端时不许为了验日志去杀它
        var alive = new[] { "GTA6Box", "gta6box-shell", "gta6box-shell-wpf" }
            .SelectMany(n => Process.GetProcessesByName(n)).Count();
        if (alive > 0)
        {
            log.Add($"[SWAPLOG] ② 真跑替换 -> 全机有 {alive} 个壳进程在跑，本条跳过（不为验日志杀用户进程）");
            return 0;
        }

        File.WriteAllText(target, "OLD-SHELL-BYTES");
        File.WriteAllText(newShell, "NEW-SHELL-BYTES-WITH-MORE-LENGTH");
        File.WriteAllText(ShellUpdater.PendingPath(root),
            JsonSerializer.Serialize(new ShellUpdater.Pending(newShell, sha, "test", DateTime.Now.ToString("s"))));
        ShellUpdater.ResetSwapLogForTest();

        if (!ShellUpdater.LaunchSwapper(root, target, launchShell: false))
        {
            log.Add("[SWAPLOG] ② 真跑替换 -> LaunchSwapper 返回 false FAIL");
            return 1;
        }

        var sw = Stopwatch.StartNew();
        string last = "";
        while (sw.ElapsedMilliseconds < 15000)
        {
            if (File.Exists(ShellUpdater.SwapLogFileForTest))
            {
                var lines = File.ReadAllLines(ShellUpdater.SwapLogFileForTest);
                last = lines.LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
                if (last.StartsWith("RESULT", StringComparison.OrdinalIgnoreCase)) break;
            }
            System.Threading.Thread.Sleep(200);
        }

        var all = File.Exists(ShellUpdater.SwapLogFileForTest)
            ? File.ReadAllLines(ShellUpdater.SwapLogFileForTest) : Array.Empty<string>();
        bool logExists = all.Length > 0;
        bool lastOk = last == "RESULT OK";
        bool steps = all.Any(l => l.Contains("STEP start")) && all.Any(l => l.Contains("STEP backup_done"))
                     && all.Any(l => l.Contains("STEP move_done"));
        bool swapped = File.ReadAllText(target) == "NEW-SHELL-BYTES-WITH-MORE-LENGTH";
        var backupFile = Path.Combine(root, "backup", "shell-pending-swap.exe");
        bool backupOk = File.Exists(backupFile) && File.ReadAllText(backupFile) == "OLD-SHELL-BYTES";
        bool ok = logExists && lastOk && steps && swapped && backupOk;
        log.Add($"[SWAPLOG] ② 真跑一次替换 -> 日志存在={logExists} 末行「{last}」三步齐全={steps}"
            + $" 主程序已换={swapped} 备份=替换前字节={backupOk} {(ok ? "PASS" : "FAIL")}");
        if (!ok) fails++;
        return fails;
    }

    /// <summary>③ 换壳完成后再启动两次壳：日志必须还在、末行仍是 RESULT OK（不许被清理擦掉）。</summary>
    private static int LogSurvivesRestart(List<string> log)
    {
        var root = Path.Combine(Path.GetTempPath(), "gta6box-swapbat-restart");
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        Directory.CreateDirectory(Path.Combine(root, "data"));

        // ② 可能因为"用户正开着客户端"被跳过（不为验日志杀用户进程），那就自己造一份等价的换壳日志——
        // 这里验的是"清理会不会把日志擦掉"，与日志是谁写的关系不大。
        bool realLog = false;
        if (File.Exists(ShellUpdater.SwapLogFileForTest))
        {
            var ln = File.ReadAllLines(ShellUpdater.SwapLogFileForTest).LastOrDefault(l => l.Trim().Length > 0)?.Trim();
            realLog = ln == "RESULT OK";
        }
        if (!realLog)
        {
            ShellUpdater.ResetSwapLogForTest();
            Directory.CreateDirectory(Path.GetDirectoryName(ShellUpdater.SwapLogFileForTest)!);
            File.WriteAllText(ShellUpdater.SwapLogFileForTest,
                "STEP start" + Environment.NewLine + "RESULT OK" + Environment.NewLine);
        }

        ShellUpdater.CleanupOnStart(root);
        ShellUpdater.CleanupOnStart(root);

        bool exists = File.Exists(ShellUpdater.SwapLogFileForTest);
        var lines = exists ? File.ReadAllLines(ShellUpdater.SwapLogFileForTest) : Array.Empty<string>();
        var last = lines.LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        bool handledOnce = ShellUpdater.LogTailForTest(root).Count(l => l.Contains("swap_log_handled")) == 1;
        bool ok = exists && last == "RESULT OK" && handledOnce;
        log.Add($"[SWAPLOG] ③ 再启动两次壳 -> 来源={(realLog ? "真实换壳日志" : "等价日志")}"
            + $" 日志仍在={exists} 末行「{last}」只上报一次={handledOnce} {(ok ? "PASS" : "FAIL")}");
        try { Directory.Delete(root, true); } catch { }
        return ok ? 0 : 1;
    }

    private static int CleanupGate(List<string> log)
    {
        int fails = 0;
        var root = Path.Combine(Path.GetTempPath(), "gta6box-swapclean");
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        Directory.CreateDirectory(Path.Combine(root, "data"));
        var shell = Path.Combine(Path.GetTempPath(), "gta6box-swapclean-new.bin");
        File.WriteAllText(shell, "PENDING-SHELL");
        var sha = ShellUpdater.Sha256Of(shell);

        void WritePending() => File.WriteAllText(ShellUpdater.PendingPath(root),
            JsonSerializer.Serialize(new ShellUpdater.Pending(shell, sha, "test", DateTime.Now.ToString("s"))));

        // a) 没有 swap 日志（这次没换过壳）→ pending 必须留
        WritePending();
        ShellUpdater.ResetSwapLogForTest();
        ShellUpdater.CleanupOnStart(root);
        bool keptPending = File.Exists(ShellUpdater.PendingPath(root));
        bool logged = ShellUpdater.LogTailForTest(root).Any(l => l.Contains("cleanup_keep_pending=no_swap_log"));
        log.Add($"[SWAPLOG] ④ 无替换日志 -> pending 保留={keptPending} 留痕={logged} {(keptPending && logged ? "PASS" : "FAIL")}");
        if (!(keptPending && logged)) fails++;

        // b) 有 RESULT OK 日志（换过了）→ pending 才清；再启动一次不重复处理
        WritePending();
        Directory.CreateDirectory(Path.GetDirectoryName(ShellUpdater.SwapLogFileForTest)!);
        File.WriteAllText(ShellUpdater.SwapLogFileForTest,
            "STEP start" + Environment.NewLine + "RESULT OK" + Environment.NewLine);
        ShellUpdater.CleanupOnStart(root);
        bool cleared = !File.Exists(ShellUpdater.PendingPath(root));
        ShellUpdater.CleanupOnStart(root);
        bool noRepeat = ShellUpdater.LogTailForTest(root).Count(l => l.Contains("swap_log_handled")) == 1;
        log.Add($"[SWAPLOG] ⑤ 有 RESULT OK 日志 -> pending 已清={cleared} 第二次不重复上报={noRepeat} {(cleared && noRepeat ? "PASS" : "FAIL")}");
        if (!(cleared && noRepeat)) fails++;

        try { File.Delete(shell); } catch { }
        try { Directory.Delete(root, true); } catch { }
        return fails;
    }
}
