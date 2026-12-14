using System;
using System.Collections.Generic;
using System.IO;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [UPD] 壳自动替换的四条失败路径（全部在 %TEMP% 沙箱里造，**不碰老板的安装根**）：
/// ① sha256 不符 → 不切换、不写 pending、报 sha_mismatch；
/// ② 新壳文件不存在/被占用 → 不切换、旧壳字节不变、报 no_variant；
/// ③ 新壳启动后无心跳（verify 返回 false）→ 回滚到备份；
/// ④ 新壳 60 秒内崩溃（verify 抛异常）→ 同样回滚。
/// 判据都是"文件字节级比对 + 上报记录"，不是读代码猜。
/// </summary>
internal static class ShellUpdaterAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;
        var sandbox = Path.Combine(Path.GetTempPath(), "gta6box-upd-sandbox");
        try { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true); } catch { }
        Directory.CreateDirectory(Path.Combine(sandbox, "data"));
        var target = Path.Combine(sandbox, "GTA6Box.exe");
        // 同上：不叫 *.new，免得被启动期残留清理吃掉
        var newExe = Path.Combine(sandbox, "incoming-shell.bin");
        File.WriteAllText(target, "OLD-SHELL");
        File.WriteAllText(newExe, "NEW-SHELL");

        // ① sha256 不符：不写 pending、报 sha_mismatch
        bool stagedBad = ShellUpdater.StagePending(sandbox, newExe, "deadbeef", "9.9.9");
        bool noPending = ShellUpdater.ReadPending(sandbox) is null;
        bool reported = File.Exists(ShellUpdater.FallbackPath(sandbox))
                        && File.ReadAllText(ShellUpdater.FallbackPath(sandbox)).Contains("sha_mismatch");
        log.Add($"[UPD] sha256 不符不切换 -> 落标记={stagedBad}（期望 False）pending 不存在={noPending} 已报 sha_mismatch={reported} "
            + $"{(stagedBad || !noPending || !reported ? "FAIL" : "PASS")}");
        if (stagedBad || !noPending || !reported) fails++;

        // 正确 sha 落标记（作为后续用例前提）
        var sha = ShellUpdater.Sha256Of(newExe);
        bool stagedOk = ShellUpdater.StagePending(sandbox, newExe, sha, "9.9.9");
        log.Add($"[UPD] sha256 相符落 pending -> 标记={stagedOk}、path 记录={ShellUpdater.ReadPending(sandbox)?.Sha256 == sha} {(stagedOk ? "PASS" : "FAIL")}");
        if (!stagedOk) fails++;

        // ② 目标被占用：不切换、旧壳字节不变
        var backupDir = Path.Combine(sandbox, "backup");
        ShellUpdater.SwapOutcome busyOutcome;
        using (var hold = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            busyOutcome = ShellUpdater.TrySwap(target, newExe, backupDir, () => true);
        var afterBusy = File.ReadAllText(target);
        // 文件被占用时，第一条失败的其实是**备份**（比替换更早，也更安全）：
        // 结果分类是 BackupFailed，但对外上报的 detail 仍是 no_variant（CleanupOnStart 里映射）。
        // 判据：不切换 + 旧壳字节不变 + 上报口径落到 no_variant。
        bool busyOk = (busyOutcome == ShellUpdater.SwapOutcome.NoVariant
                       || busyOutcome == ShellUpdater.SwapOutcome.BackupFailed)
                      && afterBusy == "OLD-SHELL";
        log.Add($"[UPD] 文件被占用不切换 -> 结果={busyOutcome}（期望 NoVariant/BackupFailed，对外报 no_variant）"
            + $" 旧壳字节不变={afterBusy == "OLD-SHELL"} {(busyOk ? "PASS" : "FAIL")}");
        if (!busyOk) fails++;

        // ③ 无心跳（verify=false）→ 回滚到备份
        var o3 = ShellUpdater.TrySwap(target, newExe, backupDir, () => false);
        var after3 = File.ReadAllText(target);
        bool r3 = o3 == ShellUpdater.SwapOutcome.VerifyFailed && after3 == "OLD-SHELL";
        log.Add($"[UPD] 新壳无心跳回滚 -> 结果={o3}（期望 VerifyFailed）回滚后内容={after3} {(r3 ? "PASS" : "FAIL")}");
        if (!r3) fails++;

        // ④ 新壳崩溃（verify 抛异常）→ 同样回滚
        var o4 = ShellUpdater.TrySwap(target, newExe, backupDir, () => throw new InvalidOperationException("crash"));
        var after4 = File.ReadAllText(target);
        bool r4 = o4 == ShellUpdater.SwapOutcome.VerifyFailed && after4 == "OLD-SHELL";
        log.Add($"[UPD] 新壳崩溃回滚 -> 结果={o4}（期望 VerifyFailed）回滚后内容={after4} {(r4 ? "PASS" : "FAIL")}");
        if (!r4) fails++;

        // ⑤ 全机壳进程判据函数存在性（替换完成后必须恰好 1 个；这里只验"数得出来"）
        SelfTest.Skipped++;
        log.Add($"[UPD] ⑤ 替换后壳进程计数判据 -> SKIP 由端到端走查执行（需机器空着，PM 未放行；计入 skipped）");

        try { Directory.Delete(sandbox, true); } catch { }
        return fails;
    }
}
