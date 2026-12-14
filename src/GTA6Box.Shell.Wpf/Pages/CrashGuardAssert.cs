using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [UI] 门禁壳崩溃时**不许冒到 Windows**。
///
/// PM 从事件日志查到：23:31 两次 `XamlParseException`（"B.Ok" 资源名写错）冒到 Windows，
/// `WerFault.exe` 在屏幕正中弹「应用程序错误」并抢焦点——`Opacity=0` / `Left=-20000` 全挡不住它。
/// 这条断言就是钉死："崩了可以，但只能写报告 + 非零退出，屏幕上不许出现任何对话框"。
///
/// 判法：带 `--crash-probe` 起一次 devtest 壳（故意抛异常），要求
/// ①退出码非 0；②报告里有异常详情；③该时间段 Windows 应用日志里**没有**新增它的错误事件。
/// </summary>
internal static class CrashGuardAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;
        var exe = Path.Combine(AppContext.BaseDirectory, "gta6box-shell-wpf.devtest.exe");
        if (!File.Exists(exe))
        {
            log.Add($"[UI] 崩溃兜底 -> 找不到 {exe}（缺 devtest 壳，本条 FAIL）");
            return 1;
        }

        var rep = Path.Combine(Path.GetTempPath(), "gta6box-crashprobe-" + DateTime.Now.ToString("HHmmss") + ".txt");
        try { File.Delete(rep); } catch { }
        var since = DateTime.Now.AddSeconds(-2);

        int exit = -1;
        try
        {
            var psi = new ProcessStartInfo(exe, "--crash-probe --root \"" + @"D:\GTA6Box" + "\"")
            { UseShellExecute = false, CreateNoWindow = true };
            psi.Environment["GTA6BOX_UITEST"] = rep;
            psi.Environment["GTA6BOX_NEW_UI"] = "1";
            using var p = Process.Start(psi);
            if (p is not null)
            {
                p.WaitForExit(30000);
                if (p.HasExited) exit = p.ExitCode;
                else { try { p.Kill(true); } catch { } }
            }
        }
        catch (Exception ex)
        {
            log.Add($"[UI] 崩溃兜底 启动失败 {ex.GetType().Name} FAIL");
            return 1;
        }

        string text = "";
        try { if (File.Exists(rep)) text = File.ReadAllText(rep); } catch { }
        bool nonZero = exit != 0 && exit != -1;
        bool hasDetail = text.Contains("crash-probe") || text.Contains("崩溃");
        log.Add($"[UI] 崩溃被兜底 -> exit={exit}（期望非 0）报告有异常详情={hasDetail} {(nonZero && hasDetail ? "PASS" : "FAIL")}");
        if (!nonZero || !hasDetail) fails++;

        // Windows 事件日志：这段时间内不许新增 devtest 的错误事件（新增即说明冒到了 WerFault）
        int werEvents = 0;
        try
        {
            var evts = EventLog.GetEventLogs().FirstOrDefault(l => l.LogDisplayName == "Application");
            if (evts is not null)
                werEvents = evts.Entries.Cast<EventLogEntry>()
                    .Where(e => e.TimeGenerated >= since && e.EntryType == EventLogEntryType.Error
                                && (e.Source.Contains("Application Error", StringComparison.OrdinalIgnoreCase)
                                    || e.Source.Contains(".NET Runtime", StringComparison.OrdinalIgnoreCase))
                                && (e.Message.Contains("gta6box-shell-wpf.devtest", StringComparison.OrdinalIgnoreCase)))
                    .Count();
        }
        catch { }
        log.Add($"[UI] 崩到 Windows 的痕迹 -> 事件日志新增 devtest 错误事件 {werEvents} 条（期望 0） {(werEvents == 0 ? "PASS" : "FAIL")}");
        if (werEvents != 0) fails++;

        try { File.Delete(rep); } catch { }
        return fails;
    }
}
