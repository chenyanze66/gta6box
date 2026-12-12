using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 启动时清理 `data\launch-overrides.json` 里的脏键。
/// 背景：帧率上限那一版可写时把 `env_LARP_FRAME_RATE: "不限"` 写了进去，
/// 而 `play.ps1:150` 的 `env_*` 循环会把这个键**原样注入成环境变量**给引擎——中文值直接进了环境。
/// 现在帧率功能已下线，工具不再写它，同时启动时把它清掉。
/// 写入一律**读-改-写**：这个文件与 `budget` / `threads` / `LARP_PROMPTS` 共用，整份覆盖会抹别的键。
/// </summary>
public static class OverrideCleanup
{
    /// <summary>
    /// 要清掉的键：
    /// ・帧率的两种写法（顶层 frame_rate 与 env_ 前缀注入）——帧率功能已下线；
    /// ・`LARP_PROMPTS`——**没有 env_ 前缀，注入循环 `-like 'env_*'` 根本不看它，是死键**。
    ///   （日志里那行 LARP_PROMPTS=xbox 是 play.ps1 自己的默认值，不是从这份文件来的。）
    ///   不给它补 env_ 前缀：那会改变用户键位提示行为，得产品单独确认。
    /// </summary>
    private static readonly string[] StaleKeys = { "frame_rate", "env_LARP_FRAME_RATE", "LARP_PROMPTS" };

    /// <summary>合法用途的键（只做白名单说明，不删）。</summary>
    private static readonly string[] KnownKeys = { "budget", "threads", "env_LARP_PIPELINE_WAIT_MS" };

    public static string PathOf(string root) => Path.Combine(root, "data", "launch-overrides.json");

    /// <summary>清理脏键，返回被删掉的键名（没有就返回空列表）。</summary>
    public static IReadOnlyList<string> Run(string root)
    {
        var removed = new List<string>();
        try
        {
            var path = PathOf(root);
            if (!File.Exists(path)) return removed;

            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
                       ?? new Dictionary<string, string>();

            foreach (var k in StaleKeys.ToList())
                if (dict.Remove(k)) removed.Add(k);

            if (removed.Count == 0) return removed;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(dict,
                new JsonSerializerOptions { WriteIndented = true }));

            try
            {
                var dir = Path.Combine(root, "logs");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "overrides-cleanup.log"),
                    // 全 ASCII：这条日志会被记事本按 GBK 打开，写中文会像「鍒犻櫎鑴忛敭」那样糊掉
                    $"{DateTime.Now:s}\tremoved={string.Join(",", removed)}\tleft={string.Join(",", dict.Keys)}{Environment.NewLine}");
            }
            catch { }
        }
        catch { }
        return removed;
    }

    /// <summary>门禁/取证用：把当前文件里的键列出来。</summary>
    public static IReadOnlyList<string> KeysOf(string root)
    {
        try
        {
            var path = PathOf(root);
            if (!File.Exists(path)) return Array.Empty<string>();
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            return dict is null ? Array.Empty<string>() : dict.Keys.ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>这个键是不是已知的合法用途（其余键按"来路不明"处理，不擅自删）。</summary>
    public static bool IsKnownKey(string key) => KnownKeys.Contains(key);
}
