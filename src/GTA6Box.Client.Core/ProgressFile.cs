using System.Text.Json;

namespace GTA6Box.Client.Core;

/// <summary>把进度写成 data/progress.json，面板和托盘都读它。</summary>
public static class ProgressFile
{
    public static void Write(string root, string phase, int percent, string? name, long done, long total)
    {
        try
        {
            var dir = Path.Combine(root, "data");
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(new
            {
                phase,
                percent = Math.Clamp(percent, 0, 100),
                file = name ?? "",
                done,
                total,
                at = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
            });
            // 先写临时文件再原子替换，避免面板读到半个文件（曾报 “cannot access the file”）
            var target = Path.Combine(dir, "progress.json");
            var tmp = target + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, target, overwrite: true);
        }
        catch
        {
            // 进度文件写不进去不影响主流程
        }
    }

    /// <summary>安全读：允许写者同时持有句柄；读不到就返回 null。</summary>
    public static string? TryRead(string root)
    {
        try
        {
            var file = Path.Combine(root, "data", "progress.json");
            if (!File.Exists(file)) return null;
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, System.Text.Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch { return null; }
    }

    public static void Clear(string root)
    {
        try
        {
            var file = Path.Combine(root, "data", "progress.json");
            if (File.Exists(file)) File.Delete(file);
        }
        catch { }
    }
}
