using System.Text.Json;
using GTA6Box.Core;

namespace GTA6Box.Client.Core;

/// <summary>
/// 运行时描述（payload 根目录的 runtime.json）。客户端只认这个文件，
/// 换内核（Darner / Larp / 未来的）不需要改客户端代码。
/// </summary>
public sealed record RuntimeInfo(string Name, string LaunchScript, string[] Processes, string LogFile)
{
    public static RuntimeInfo Default { get; } = new("vodka", "play.ps1",
        new[] { "vodka", "larp", "darner" }, "");

    public static RuntimeInfo Load(AppPaths paths)
    {
        try
        {
            var cur = paths.ReadCurrent();
            if (cur is null) return Default;
            var file = Path.Combine(paths.VersionDir(cur), "runtime.json");
            if (!File.Exists(file)) return Default;

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var r = doc.RootElement;
            var name = r.TryGetProperty("name", out var n) ? n.GetString() ?? "unknown" : "unknown";
            var launch = r.TryGetProperty("launch", out var l) ? l.GetString() ?? "play.ps1" : "play.ps1";
            var log = r.TryGetProperty("logFile", out var g) ? g.GetString() ?? "" : "";
            var procs = new List<string>();
            if (r.TryGetProperty("processes", out var p) && p.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in p.EnumerateArray())
                {
                    var s = e.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) procs.Add(s);
                }
            }
            if (procs.Count == 0) procs.AddRange(Default.Processes);
            return new RuntimeInfo(name, launch, procs.ToArray(), log);
        }
        catch { return Default; }
    }

    /// <summary>把日志路径里的 %VAR% 展开；相对路径按 payload 版本目录算。</summary>
    public string ResolveLog(AppPaths paths)
    {
        if (string.IsNullOrWhiteSpace(LogFile)) return "";
        try
        {
            var cur = paths.ReadCurrent();
            if (cur is null) return "";
            var path = LogFile;
            path = Environment.ExpandEnvironmentVariables(path);
            if (Path.IsPathRooted(path) && !path.Contains('%')) return path;
            var dir = paths.VersionDir(cur);
            if (Path.IsPathRooted(path)) return path;
            // 支持通配符：取最新一个匹配
            var full = Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar));
            if (full.Contains('*'))
            {
                var folder = Path.GetDirectoryName(full);
                var pattern = Path.GetFileName(full);
                if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                {
                    var hit = Directory.GetFiles(folder, pattern)
                        .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                    return hit ?? "";
                }
                return "";
            }
            return File.Exists(full) ? full : "";
        }
        catch { return ""; }
    }
}
