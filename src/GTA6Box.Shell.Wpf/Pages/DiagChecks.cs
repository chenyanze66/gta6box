using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 组件与运行库、闪退记录、日志分析三块的数据来源。
/// 组件检测走注册表 + 文件版本（不碰 WMI，避免慢与权限问题）；日志只解析已有文件，不编造。
/// </summary>
public static class DiagChecks
{
    public sealed record Component(string Name, string Version, string Required, string State, string Url)
    {
        public bool Ok => State == "已就绪";
        public bool Block => State == "缺失";
    }

    /// <summary>三项运行时组件：VC++ 2015-2022 x64 / DirectX / WebView2。</summary>
    public static List<Component> Components()
    {
        var list = new List<Component>
        {
            CheckVC(),
            CheckDx(),
            CheckWebView2(),
        };
        return list;
    }

    private static Component CheckVC()
    {
        string ver = "";
        try
        {
            foreach (var key in new[]
                     {
                         @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64",
                         @"SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x64",
                     })
            {
                using var k = Registry.LocalMachine.OpenSubKey(key);
                if (k is null) continue;
                ver = (k.GetValue("Version") as string ?? "").Trim();
                if (ver.Length > 0) break;
            }
        }
        catch { }
        if (ver.Length == 0) return new Component("VC++ 2015-2022 x64", "", "14.x", "缺失", "https://aka.ms/vs/17/release/vc_redist.x64.exe");
        var major = ver.TrimStart('v', 'V');
        return new Component("VC++ 2015-2022 x64", ver, "14.x", major.StartsWith("14") ? "已就绪" : "版本过低",
            "https://aka.ms/vs/17/release/vc_redist.x64.exe");
    }

    private static Component CheckDx()
    {
        string ver = "";
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\DirectX");
            ver = (k?.GetValue("Version") as string ?? "").Trim();
        }
        catch { }
        if (ver.Length == 0) return new Component("DirectX 运行库", "", "4.09 及以上", "缺失", "https://www.microsoft.com/download/details.aspx?id=35");
        return new Component("DirectX 运行库", ver, "4.09 及以上", "已就绪", "https://www.microsoft.com/download/details.aspx?id=35");
    }

    private static Component CheckWebView2()
    {
        string ver = "";
        try
        {
            const string guid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
            foreach (var root in new[] { @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\" + guid, @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" + guid })
            {
                using var k = Registry.LocalMachine.OpenSubKey(root);
                ver = (k?.GetValue("pv") as string ?? "").Trim();
                if (ver.Length > 0) break;
            }
        }
        catch { }
        if (ver.Length == 0) return new Component("WebView2 运行时", "", "任意稳定版", "缺失", "https://developer.microsoft.com/microsoft-edge/webview2/");
        return new Component("WebView2 运行时", ver, "任意稳定版", "已就绪", "https://developer.microsoft.com/microsoft-edge/webview2/");
    }

    // ── 闪退记录 ───────────────────────────────────────────────
    public sealed record Crash(string When, string Kind, string Advice);

    private static readonly (string Key, string Kind, string Advice)[] CrashRules =
    {
        ("out of memory", "内存分配失败", "关掉后台程序，把分页文件调到 16GB 以上再试。"),
        ("device lost", "图形设备丢失", "把画质降一档、关掉超分再启动；驱动更新到稳定版。"),
        ("0x80000003", "启动期被拦", "安全软件把启动器当可疑程序了，加白名单后重试。"),
        ("shader", "着色器不兼容", "清理着色器缓存后重进一次，让游戏重新编译。"),
        ("streamed memory refusals", "流送预算耗尽", "把流式加载预算降到默认档，别手动调高。"),
        ("component", "组件加载失败", "运行库可能不全，去「资源 → 组件与运行库」补齐后重试。"),
    };

    /// <summary>扫日志与崩溃包，按六条线归类。返回最近若干条，空则返回空表。</summary>
    public static List<Crash> Crashes(string root)
    {
        var list = new List<Crash>();
        try
        {
            var logs = new DirectoryInfo(Path.Combine(root, "logs"));
            var files = logs.Exists
                ? logs.GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(12).ToList()
                : new List<FileInfo>();

            foreach (var f in files)
            {
                string text;
                try { text = File.ReadAllText(f.FullName); } catch { continue; }
                var low = text.ToLowerInvariant();
                foreach (var (key, kind, advice) in CrashRules)
                {
                    if (!low.Contains(key)) continue;
                    list.Add(new Crash(f.LastWriteTime.ToString("MM-dd HH:mm"), kind, advice));
                    break;
                }
            }

            // 崩溃包本身就是一次异常退出
            var crashes = new DirectoryInfo(Path.Combine(root, "crashes"));
            if (crashes.Exists)
            {
                foreach (var z in crashes.GetFiles("*.zip").OrderByDescending(f => f.LastWriteTimeUtc).Take(5))
                    list.Add(new Crash(z.LastWriteTime.ToString("MM-dd HH:mm"), "已生成崩溃包", "把这个 zip 发给技术支持，里面有日志与环境摘要。"));
            }
        }
        catch { }
        return list;
    }

    // ── 日志分析 ───────────────────────────────────────────────
    public sealed record LogInsight(string File, string Conclusion, string Evidence, string Action, bool HasData);

    /// <summary>
    /// 候选日志：游戏运行日志优先（play*.log），其次启动日志（launch-*.log），最后其它工具日志。
    /// 同优先级按修改时间倒序。否则会拿 runtime-tag.log 这种工具日志去"分析游戏问题"。
    /// </summary>
    public static string[] LogFiles(string root)
    {
        try
        {
            var dir = Path.Combine(root, "logs");
            if (!Directory.Exists(dir)) return Array.Empty<string>();
            return Directory.GetFiles(dir, "*.log")
                .OrderBy(f => Rank(Path.GetFileName(f)))
                .ThenByDescending(f => File.GetLastWriteTimeUtc(f))
                .Take(10)
                .ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>0=游戏日志 1=启动日志 2=其它工具日志。</summary>
    public static int Rank(string fileName)
    {
        var n = fileName.ToLowerInvariant();
        if (n.StartsWith("play")) return 0;
        if (n.StartsWith("launch-")) return 1;
        return 2;
    }

    /// <summary>有没有游戏自己的运行日志。</summary>
    public static bool HasGameLog(string root) =>
        LogFiles(root).Any(f => Rank(Path.GetFileName(f)) == 0);

    /// <summary>解析一个日志：数关键行，给结论/依据/动作三行。</summary>
    public static LogInsight Analyze(string? file)
    {
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            return new LogInsight("", "", "", "", false);
        try
        {
            var text = File.ReadAllText(file);
            var low = text.ToLowerInvariant();
            int refusals = Regex.Matches(low, "streamed memory refusals").Count;
            int deviceLost = Regex.Matches(low, "device lost").Count;
            int hr = Regex.Matches(low, "0x80000003").Count;
            int shader = Regex.Matches(low, "shader").Count;

            string conclusion, evidence, action;
            if (deviceLost > 0)
            {
                conclusion = "图形设备在中途丢失，多半是显存或驱动不稳";
                evidence = $"device lost {deviceLost} 次";
                action = "把画质降一档、关超分；驱动装稳定版后再进一次";
            }
            else if (refusals > 0)
            {
                conclusion = "运行时出现了贴图/模型流送被拒，场景会掉块";
                evidence = $"streamed memory refusals {refusals} 次";
                action = "把流式加载预算调回默认档，别手动调高";
            }
            else if (hr > 0)
            {
                conclusion = "启动过程中被外部程序打断";
                evidence = $"命中 0x80000003 {hr} 次";
                action = "把启动器与游戏目录加进安全软件白名单后重试";
            }
            else if (shader > 20)
            {
                conclusion = "着色器编译痕迹偏多，可能与缓存有关";
                evidence = $"shader 相关行 {shader} 条";
                action = "清理着色器缓存后重进一次";
            }
            else
            {
                conclusion = "这个日志里没有发现异常特征";
                evidence = $"共 {text.Length} 字符，未命中已知异常关键字";
                action = "如果游戏里确实有问题，换最新一次的日志再看";
            }
            return new LogInsight(Path.GetFileName(file), conclusion, evidence, action, true);
        }
        catch
        {
            return new LogInsight(Path.GetFileName(file), "读不了这个日志", "文件可能被占用", "关掉游戏再试一次", false);
        }
    }
}
