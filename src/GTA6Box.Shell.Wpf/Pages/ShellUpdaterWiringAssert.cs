using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [UPD] **接线断言**（PM 点名的形状问题）：
/// 之前五条断言都是直接调 `ShellUpdater.StagePending`，绕过了真实调用路径——所以"库写好了但没接线"
/// 这种事故测不出来。这条**从真实入口走**：起一个壳进程（启动路径）→ 它自己把 pending 落下 → 退出，
/// 断言只读文件结果。
///
/// 判据：`data\shell-pending.json` 存在且 sha256 与注入值一致；不同命（sha 不符）时文件必须不存在。
/// </summary>
internal static class ShellUpdaterWiringAssert
{
    public static int Run(List<string> log)
    {
        try { return RunCore(log); }
        finally
        {
            // 这条断言走的 seam 是**生产代码**，下载目标就落在 %TEMP%\gta6box-shell\GTA6Box.exe.new。
            // 只擦这一个下载中间件：绝不碰 gtaswap.log（熔断唯一的输入），也绝不删该目录。
            try { File.Delete(Path.Combine(Path.GetTempPath(), "gta6box-shell", "GTA6Box.exe.new")); } catch { }
        }
    }

    private static int RunCore(List<string> log)
    {
        int fails = 0;
        var root = Path.Combine(Path.GetTempPath(), "gta6box-upd-wiring");
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        Directory.CreateDirectory(Path.Combine(root, "data"));

        // 不能叫 *.new：壳启动期的残留清理会把 *.new/*.part 删掉（第一版就是这么被自己清掉的）
        var fakeNew = Path.Combine(root, "incoming-shell.bin");
        File.WriteAllText(fakeNew, "NEW-SHELL-WIRING");
        var sha = ShellUpdater.Sha256Of(fakeNew);
        var exe = Path.Combine(AppContext.BaseDirectory, "gta6box-shell-wpf.devtest.exe");
        if (!File.Exists(exe))
        {
            log.Add($"[UPD] 接线（真实入口）-> 找不到 {exe}（缺 devtest 壳，本条 FAIL）");
            try { Directory.Delete(root, true); } catch { }
            return 1;
        }

        // ① 真入口：起壳 → 启动路径落 pending → 退出
        var ok = RunShell(exe, root, fakeNew + "|" + sha + "|wiring-test");
        var pending = ShellUpdater.ReadPending(root);
        bool wired = ok && pending is not null && pending.Sha256 == sha;
        log.Add($"[UPD] 接线（真实入口：起壳走启动路径落 pending）-> 进程退出={ok} pending 存在={pending is not null}"
            + $" sha 匹配={pending?.Sha256 == sha} {(wired ? "PASS" : "FAIL")}");
        if (!wired) fails++;

        // ② 同入口注入错误 sha → 不许落 pending（入口把校验交给 StagePending，别处不许自己判断）
        try { File.Delete(ShellUpdater.PendingPath(root)); } catch { }
        RunShell(exe, root, fakeNew + "|deadbeef|wiring-test");
        bool rejected = ShellUpdater.ReadPending(root) is null;
        log.Add($"[UPD] 接线（错误 sha 经同一入口被拒）-> pending 不存在={rejected} {(rejected ? "PASS" : "FAIL")}");
        if (!rejected) fails++;

        try { Directory.Delete(root, true); } catch { }
        return fails;
    }

    /// <summary>起一次壳（--shot 让它快速退出），只为了走一遍启动路径。</summary>
    private static bool RunShell(string exe, string root, string stageSpec)
    {
        var png = Path.Combine(Path.GetTempPath(), "gta6box-wire-" + DateTime.Now.ToString("HHmmssfff") + ".png");
        try
        {
            var psi = new ProcessStartInfo(exe, "--root \"" + root + "\" --shot \"" + png + "\" --size 1280x760")
            { UseShellExecute = false, CreateNoWindow = true };
            psi.Environment["GTA6BOX_NEW_UI"] = "1";
            psi.Environment["GTA6BOX_SHELL_UPDATE_STAGE"] = stageSpec;
            // --shot 默认不处理更新暂存注入（防冒烟误触发）；本条接线断言显式放行。
            psi.Environment["GTA6BOX_SHOT_STAGE_ALLOW"] = "1";
            // 这个子进程走普通启动路径：必须关掉自启项自愈，否则它会把用户机器上的 Run 项改成调试产物路径
            psi.Environment["GTA6BOX_NO_AUTOSTART_HEAL"] = "1";
            psi.Environment.Remove("GTA6BOX_UITEST");   // 走普通启动路径，才叫"真入口"
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(90000);
            if (!p.HasExited) { try { p.Kill(true); } catch { } return false; }
            return true;
        }
        catch { return false; }
        finally { try { File.Delete(png); } catch { } }
    }
}
