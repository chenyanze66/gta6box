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
            File.WriteAllText(Path.Combine(dir, "progress.json"), json);
        }
        catch
        {
            // 进度文件写不进去不影响主流程
        }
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
