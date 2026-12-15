using System.Diagnostics;
using System.Text.RegularExpressions;

namespace GTA6Box.Runtime;

/// <summary>larp（larpcity）的实现：play.ps1 + settings.ini + logs\play.log。</summary>
public sealed class LarpRuntime : IGameRuntime
{
    // Id 保留 larp 兼容旧配置；实现已切到 VODKA（进程名 vodka；过渡期也认旧 larp）。
    public string Id => "larp";
    public string DisplayName => "VODKA";
    public string[] ProcessNames => new[] { "vodka", "larp" };

    public RuntimeProbe Probe(string gameDir, string installRoot)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return new RuntimeProbe(false, "游戏目录不存在");
        if (!File.Exists(Path.Combine(gameDir, "game_scarlett_master.exe")))
            return new RuntimeProbe(false, "目录里没有 game_scarlett_master.exe，可能选到了上一级");

        var script = Path.Combine(installRoot, "play.ps1");
        if (!File.Exists(script))
            return new RuntimeProbe(false, "缺少 play.ps1（启动器组件不完整）");

        var version = ReadVersion(installRoot);
        return new RuntimeProbe(true, "就绪", version);
    }

    private static string? ReadVersion(string installRoot)
    {
        try
        {
            // 统一版本：唯一来源 runtime.json.version（不再显示 VODKA 上游 0.7.x 或旧 Larp 内核版本）
            var json = Path.Combine(installRoot, "runtime.json");
            if (File.Exists(json))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(json));
                if (doc.RootElement.TryGetProperty("version", out var v))
                {
                    var ver = (v.GetString() ?? "").Trim();
                    if (ver.Length > 0) return ver;
                }
            }
            foreach (var name in new[] { "vodka.exe", "larp.exe" })
            {
                var exe = Path.Combine(installRoot, "bin", name);
                if (File.Exists(exe)) return FileVersionInfo.GetVersionInfo(exe).FileVersion;
            }
        }
        catch { }
        return null;
    }

    public LaunchPlan BuildLaunch(string gameDir, string installRoot, LaunchOptions o)
    {
        var script = Path.Combine(installRoot, "play.ps1");
        var args = new List<string>
        {
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
            "-Exe", string.IsNullOrEmpty(o.ExePath) ? Path.Combine(gameDir, "game_scarlett_master.exe") : o.ExePath,
        };
        if (o.SeriesS) args.Add("-SeriesS");
        if (o.DryRun) args.Add("-DryRun");
        return new LaunchPlan("powershell.exe", args, installRoot);
    }

    public IReadOnlyDictionary<string, string> ReadSettings(string installRoot, string gameDir)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ini = SettingsPath(installRoot);
        if (ini is null) return result;
        foreach (var line in File.ReadLines(ini))
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith(";") || t.StartsWith("[")) continue;
            var kv = t.Split('=', 2);
            if (kv.Length == 2) result[kv[0].Trim()] = kv[1].Trim();
        }
        return result;
    }

    public void WriteSettings(string installRoot, string gameDir, IReadOnlyDictionary<string, string> values, bool overwrite)
    {
        var ini = SettingsPath(installRoot);
        if (ini is null || !File.Exists(ini)) return;
        var lines = File.ReadAllLines(ini).ToList();
        foreach (var kv in values)
        {
            var key = kv.Key;
            var idx = lines.FindIndex(l => l.TrimStart().StartsWith(key + " ", StringComparison.OrdinalIgnoreCase)
                                        || l.TrimStart().StartsWith(key + "=", StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                if (overwrite) lines[idx] = key + " = " + kv.Value;
            }
            else
            {
                var pic = lines.FindIndex(l => l.TrimStart().StartsWith("[picture]", StringComparison.OrdinalIgnoreCase));
                lines.Insert(pic >= 0 ? pic + 1 : lines.Count, key + " = " + kv.Value);
            }
        }
        File.WriteAllLines(ini, lines);
    }

    /// <summary>settings.ini 真实位置：%LOCALAPPDATA%\GTA6Box\data\game\&lt;id&gt;\。</summary>
    public string? SettingsPath(string installRoot)
    {
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GTA6Box", "data", "game");
            if (!Directory.Exists(data)) return null;
            var direct = Path.Combine(data, "settings.ini");
            if (File.Exists(direct)) return direct;
            foreach (var d in Directory.GetDirectories(data))
            {
                var f = Path.Combine(d, "settings.ini");
                if (File.Exists(f)) return f;
            }
        }
        catch { }
        return null;
    }

    public string? CacheDir(string installRoot)
    {
        var follow = Path.Combine(installRoot, "..", "..", "cache", "larp");
        try
        {
            var full = Path.GetFullPath(follow);
            if (Directory.Exists(full)) return full;
        }
        catch { }
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GTA6Box", "cache", "larp");
        return Directory.Exists(legacy) ? legacy : null;
    }

    public string? LogsDir(string installRoot)
    {
        var current = Path.Combine(installRoot, "..", "..", "current.txt");
        try
        {
            if (File.Exists(current))
            {
                var ver = File.ReadAllText(current).Trim();
                var dir = Path.Combine(installRoot, "..", "..", "versions", ver, "logs");
                if (Directory.Exists(dir)) return Path.GetFullPath(dir);
            }
        }
        catch { }
        var local = Path.Combine(installRoot, "logs");
        return Directory.Exists(local) ? Path.GetFullPath(local) : null;
    }

    private static readonly Regex FpsRx = new(@"([\d.]+)\s*fps,\s*([\d.]+)\s*ms/frame", RegexOptions.Compiled);
    private static readonly Regex DrawRx = new(@"([\d]+)\s*draws/frame", RegexOptions.Compiled);

    public FrameSample? ReadLatestFrame(string installRoot)
    {
        try
        {
            var logs = LogsDir(installRoot);
            if (logs is null) return null;
            var log = Path.Combine(logs, "play.log");
            if (!File.Exists(log)) return null;

            using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var len = (int)Math.Min(2048, fs.Length);
            if (len <= 0) return null;
            fs.Seek(-len, SeekOrigin.End);
            var buf = new byte[len];
            var read = fs.Read(buf, 0, len);
            var tail = System.Text.Encoding.UTF8.GetString(buf, 0, read);

            var m = FpsRx.Matches(tail);
            if (m.Count == 0) return null;
            var last = m[^1];
            if (!double.TryParse(last.Groups[1].Value, out var fps)) return null;
            if (!double.TryParse(last.Groups[2].Value, out var ms)) return null;
            var dm = DrawRx.Matches(tail);
            var draws = 0;
            if (dm.Count > 0) int.TryParse(dm[^1].Groups[1].Value, out draws);
            return new FrameSample(fps, ms, draws, DateTime.Now);
        }
        catch { return null; }
    }

    public IReadOnlyList<Diagnosis> Diagnose(string installRoot)
    {
        var list = new List<Diagnosis>();
        try
        {
            var logs = LogsDir(installRoot);
            if (logs is null) return list;
            var log = Path.Combine(logs, "play.log");
            if (!File.Exists(log)) return list;

            using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var len = (int)Math.Min(256 * 1024, fs.Length);
            fs.Seek(-len, SeekOrigin.End);
            var buf = new byte[len];
            var read = fs.Read(buf, 0, len);
            var text = System.Text.Encoding.UTF8.GetString(buf, 0, read);

            if (text.Contains("0x887A0005") || text.Contains("device removed", StringComparison.OrdinalIgnoreCase))
                list.Add(new Diagnosis("图形设备", "显卡驱动重置（设备丢失）",
                    "关掉光追太阳阴影、纹理品质降一档，然后重启游戏", "play.log 里有 0x887A0005 / device removed"));

            if (text.Contains("streamed memory", StringComparison.OrdinalIgnoreCase) && text.Contains("refusals", StringComparison.OrdinalIgnoreCase))
            {
                var r = Regex.Match(text, @"(\d+)\s+refusals of");
                var n = r.Success ? long.TryParse(r.Groups[1].Value, out var v) ? v : 0 : 0;
                if (n > 1_000_000)
                    list.Add(new Diagnosis("显存不足", "纹理流送被大量拒绝（" + n + " 次）",
                        "流送预算调到官方值（8G 卡 2500-2800），纹理品质降到低", "play.log 里 refusals 超过百万"));
            }

            if (text.Contains("no audio output", StringComparison.OrdinalIgnoreCase))
                list.Add(new Diagnosis("音频", "音频设备被切换，游戏静音",
                    "重启游戏；游戏运行中不要插拔耳机或切换输出设备", "play.log 里有 no audio output"));

            if (text.Contains("out of memory", StringComparison.OrdinalIgnoreCase) || text.Contains("allocation failed", StringComparison.OrdinalIgnoreCase))
                list.Add(new Diagnosis("内存不足", "内存分配失败",
                    "把虚拟内存设为系统管理，关闭浏览器等占用程序", "play.log 里有内存分配失败"));
        }
        catch { }
        return list;
    }
}
