using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 运行环境标识。权威值是 <c>bin\larp.exe</c> 里的版本串（字符串不会撒谎），
/// <c>runtime.json</c> 只作回退——它和 play.ps1 头注释都是我们自己写的，能一起写错。
/// 取不到才回落「版本未知」。名字（larp）来自 runtime.json，不写死。
/// </summary>
public sealed class RuntimeTag
{
    public const string Unknown = "版本未知";

    /// <summary>锚点 A/B：上游提示串，两条各命中 1 次且必须相同，避免撞上依赖库版本号。</summary>
    private const string AnchorA = "no LARP_* variable set";
    private const string AnchorB = "skip submitting untouched title command lists";

    private static readonly Regex VersionShape = new(@"^v?\d+\.\d+\.\d+[a-z]{0,4}$", RegexOptions.IgnoreCase);
    private static readonly Dictionary<string, RuntimeTag> Cache = new(StringComparer.OrdinalIgnoreCase);

    public string Name { get; private init; } = "";
    /// <summary>权威版本串，如 v1.3.0dev；取不到为空。</summary>
    public string Version { get; private init; } = "";
    /// <summary>界面统一显示值：larp v1.3.0dev</summary>
    public string Display { get; private init; } = Unknown;
    /// <summary>构建标签（BUILD.txt 首行）；与二进制冲突时为空，界面整行隐藏。</summary>
    public string BuildLabel { get; private init; } = "";
    /// <summary>版本来源：bin（二进制锚点）/ json（runtime.json）/ 空（都没有）。</summary>
    public string Source { get; private init; } = "";
    /// <summary>BUILD.txt 与二进制冲突（如 stable vs dev）。</summary>
    public bool BuildConflict { get; private init; }

    public static RuntimeTag Load(string root)
    {
        var installRoot = RuntimeSetup.InstallRoot(root);
        lock (Cache)
        {
            if (Cache.TryGetValue(installRoot, out var hit)) return hit;
            var tag = Build(installRoot, root);
            Cache[installRoot] = tag;
            return tag;
        }
    }

    private static RuntimeTag Build(string installRoot, string root)
    {
        string name = "", jsonVersion = "";
        try
        {
            var json = Path.Combine(installRoot, "runtime.json");
            if (File.Exists(json))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(json));
                var r = doc.RootElement;
                if (r.TryGetProperty("name", out var n)) name = (n.GetString() ?? "").Trim();
                if (r.TryGetProperty("version", out var v)) jsonVersion = (v.GetString() ?? "").Trim();
            }
        }
        catch { }

        var binVersion = ReadBinaryVersion(Path.Combine(installRoot, "bin", "larp.exe"));

        // 二进制优先；文件只在取不到二进制时兜底
        var version = !string.IsNullOrEmpty(binVersion) ? binVersion : jsonVersion;
        var source = !string.IsNullOrEmpty(binVersion) ? "bin" : (jsonVersion.Length > 0 ? "json" : "");

        var display = version.Length == 0
            ? Unknown
            : (name.Length > 0 ? name + " " + version : version);

        // BUILD.txt：与二进制方向冲突（stable vs dev）时整行隐藏，不写「未知」也不加提示
        string build = "";
        bool conflict = false;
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
            var binIsDev = version.IndexOf("dev", StringComparison.OrdinalIgnoreCase) >= 0;
            var buildIsStable = build.IndexOf("stable", StringComparison.OrdinalIgnoreCase) >= 0;
            if (build.Length > 0 && binIsDev && buildIsStable) conflict = true;
        }
        catch { }
        if (conflict)
        {
            build = "";
            Log(root, "版本冲突：BUILD.txt 声称 stable，二进制是 " + version + "，构建标签行已隐藏");
        }
        if (jsonVersion.Length > 0 && !string.IsNullOrEmpty(binVersion) && !SameVersion(jsonVersion, binVersion))
            Log(root, $"版本不一致：runtime.json={jsonVersion} 二进制={binVersion}，界面以二进制为准");

        return new RuntimeTag
        {
            Name = name,
            Version = version,
            Display = display,
            BuildLabel = build,
            Source = source,
            BuildConflict = conflict,
        };
    }

    /// <summary>从 larp.exe 里按两条锚点各取一次版本串；两条都要有且相同才采信。</summary>
    private static string ReadBinaryVersion(string exe)
    {
        try
        {
            if (!File.Exists(exe)) return "";
            var bytes = File.ReadAllBytes(exe);
            var text = Encoding.Latin1.GetString(bytes);

            // A 的版本串在锚点**前**（…v1.3.0devno LARP_* variable set），B 的在锚点**后**
            // （skip submitting untouched title command lists v1.3.0dev），方向不能搞反
            var a = NearBefore(text, AnchorA);
            var b = NearAfter(text, AnchorB);
            if (a is null || b is null) return "";
            if (!SameVersion(a, b)) return "";
            return a;
        }
        catch { return ""; }
    }

    /// <summary>在锚点前面回退取出形如 v1.3.0dev 的串。</summary>
    private static string? NearBefore(string text, string anchor)
    {
        int i = text.IndexOf(anchor, StringComparison.Ordinal);
        if (i <= 0) return null;
        int end = i;
        int start = end - 1;
        while (start >= 0 && (char.IsLetterOrDigit(text[start]) || text[start] == '.')) start--;
        var s = text.Substring(start + 1, end - start - 1).Trim();
        return s.Length > 0 && VersionShape.IsMatch(s) ? s : null;
    }

    /// <summary>在锚点后面取出形如 v1.3.0dev 的串。</summary>
    private static string? NearAfter(string text, string anchor)
    {
        int i = text.IndexOf(anchor, StringComparison.Ordinal);
        if (i < 0) return null;
        int start = i + anchor.Length;
        int end = start;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '.')) end++;
        if (end <= start) return null;
        var s = text.Substring(start, end - start).Trim();
        return s.Length > 0 && VersionShape.IsMatch(s) ? s : null;
    }

    /// <summary>比较时只去掉前导 v 与大小写差异；dev 后缀不归一化（1.3.0 ≠ 1.3.0dev）。</summary>
    public static bool SameVersion(string x, string y) =>
        string.Equals(x.TrimStart('v', 'V'), y.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);

    /// <summary>版本判定留痕（不进界面）。</summary>
    private static void Log(string root, string msg)
    {
        try
        {
            var dir = Path.Combine(root, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "runtime-tag.log"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine, Encoding.UTF8);
        }
        catch { }
    }
}
