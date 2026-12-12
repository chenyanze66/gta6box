using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 启动时把兼容层 settings.ini 里的**非法值**归一成合法值（与覆盖文件脏键清理同一套机制）。
///
/// 背景：display_mode 曾被按 UTF-8 写、按 GBK 读，落盘成了乱码「鏃犺竟妗嗙獥鍙」。
/// 引擎读到白名单外的值是**忽略**，等于用户设的显示模式从来没生效过，界面还显示得好好的。
/// 所以不能只在界面挡（那只挡住显示），必须把文件改回合法值。
///
/// 规则：
/// 1. 只碰白名单外的键，合法值一字不动；
/// 2. 读-改-写，只替换那一行，注释与其他键原样保留；
/// 3. 日志全 ASCII（记事本按 GBK 读中文会成乱码）：display_mode_normalized=borderless。
/// </summary>
public static class IniCleanup
{
    /// <summary>display_mode 的合法值（引擎白名单）。</summary>
    private static readonly string[] DisplayModes = { "windowed", "borderless" };

    /// <summary>按安装根跑一次：改的是 RealIniPath（真实落点，沙箱开关下才是 root\data）。</summary>
    public static List<string> Run(string root)
    {
        var log = "";
        try { log = Path.Combine(root ?? "", "logs", "ini-cleanup.log"); } catch { }
        var ini = "";
        try { ini = ParamEditor.RealIniPath(root); } catch { return new List<string>(); }
        return Run(ini, log);
    }

    /// <summary>对指定 ini 跑一次，返回被归一的键（空表示本来就干净）。</summary>
    public static List<string> Run(string iniPath, string? logPath)
    {
        var fixedKeys = new List<string>();
        try
        {
            if (string.IsNullOrEmpty(iniPath) || !File.Exists(iniPath)) return fixedKeys;

            var lines = new List<string>(File.ReadAllLines(iniPath));
            bool touched = false;

            for (int i = 0; i < lines.Count; i++)
            {
                var m = Regex.Match(lines[i], @"^\s*([A-Za-z0-9_]+)\s*=\s*(.*)$");
                if (!m.Success) continue;
                var key = m.Groups[1].Value;
                var val = m.Groups[2].Value.Trim();
                if (key != "display_mode") continue;
                if (Array.IndexOf(DisplayModes, val) >= 0) continue;

                lines[i] = key + " = borderless";
                fixedKeys.Add(key);
                touched = true;
            }

            if (!touched) return fixedKeys;

            // 归一前的旧文件留一份，别让人改坏了没处退
            try
            {
                var snapDir = Path.Combine(Path.GetDirectoryName(iniPath)!, "snapshots");
                Directory.CreateDirectory(snapDir);
                File.Copy(iniPath, Path.Combine(snapDir, "settings-before-normalize-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".ini"), true);
            }
            catch { }

            File.WriteAllLines(iniPath, lines);   // UTF-8 无 BOM，与原文件一致
            AppendLog(logPath, "display_mode_normalized=borderless");
        }
        catch (Exception ex)
        {
            AppendLog(logPath, "normalize_failed=" + ex.GetType().Name);
        }
        return fixedKeys;
    }

    private static void AppendLog(string? logPath, string line)
    {
        if (string.IsNullOrEmpty(logPath)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") + " " + line + Environment.NewLine);
        }
        catch { }
    }
}
