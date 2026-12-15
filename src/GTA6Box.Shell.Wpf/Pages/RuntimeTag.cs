using System;
using System.Collections.Generic;
using System.IO;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 运行环境标识（2026-12-15 起统一版本口径）：唯一版本来源是包内 <c>runtime.json</c> 的 version，
/// 与客户端/清单/服务器使用同一个 GTA6Box 版本号；<b>不再从 larp.exe / vodka.exe 读取所谓内核版本</b>。
/// name 来自 runtime.json（现在是 vodka）。取不到版本才回落「版本未知」。
/// </summary>
public sealed class RuntimeTag
{
    public const string Unknown = "版本未知";
    private static readonly Dictionary<string, RuntimeTag> Cache = new(StringComparer.OrdinalIgnoreCase);

    public string Name { get; private init; } = "";
    /// <summary>统一版本号（runtime.json.version），如 2026.12.15.2150；取不到为空。</summary>
    public string Version { get; private init; } = "";
    /// <summary>界面统一显示值：vodka 2026.12.15.2150（不是单独内核版本，版本号与客户端同号）</summary>
    public string Display { get; private init; } = Unknown;
    /// <summary>构建说明（BUILD.txt 首行；只作来源说明，不含单独版本号）。</summary>
    public string BuildLabel { get; private init; } = "";
    /// <summary>版本来源：json（runtime.json）/ 空（没有）。</summary>
    public string Source { get; private init; } = "";
    /// <summary>保留字段：统一版本后不存在二进制版本冲突，恒为 false。</summary>
    public bool BuildConflict { get; private init; }

    public static RuntimeTag Load(string root)
    {
        var installRoot = RuntimeSetup.InstallRoot(root);
        lock (Cache)
        {
            if (Cache.TryGetValue(installRoot, out var hit)) return hit;
            var tag = Build(installRoot);
            Cache[installRoot] = tag;
            return tag;
        }
    }

    private static RuntimeTag Build(string installRoot)
    {
        string name = "", version = "";
        try
        {
            var json = Path.Combine(installRoot, "runtime.json");
            if (File.Exists(json))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(json));
                var r = doc.RootElement;
                if (r.TryGetProperty("name", out var n)) name = (n.GetString() ?? "").Trim();
                if (r.TryGetProperty("version", out var v)) version = (v.GetString() ?? "").Trim();
            }
        }
        catch { }

        var display = version.Length == 0
            ? Unknown
            : (name.Length > 0 ? name + " " + version : version);

        string build = "";
        try
        {
            var buildFile = Path.Combine(installRoot, "BUILD.txt");
            if (File.Exists(buildFile))
            {
                foreach (var line in File.ReadLines(buildFile))
                {
                    var t = line.Trim();
                    if (t.Length > 0) { build = t; break; }
                }
            }
        }
        catch { }

        return new RuntimeTag
        {
            Name = name,
            Version = version,
            Display = display,
            BuildLabel = build,
            Source = version.Length > 0 ? "json" : "",
            BuildConflict = false,
        };
    }

    /// <summary>比较时只去掉前导 v 与大小写差异（保持旧调用方兼容）。</summary>
    public static bool SameVersion(string x, string y) =>
        string.Equals((x ?? "").Trim().TrimStart('v', 'V'), (y ?? "").Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
}