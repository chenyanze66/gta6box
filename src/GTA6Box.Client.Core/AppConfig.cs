using System.Text.Json;

namespace GTA6Box.Client.Core;

public sealed class AppConfig
{
    public string Server { get; set; } = "https://chuanpiao.ltd/gta6";
    public string? GameDir { get; set; }

    /// <summary>用户指定的压缩包目录（放 49 卷 rar 的那个文件夹）。</summary>
    public string? ArchiveDir { get; set; }
    public bool AutoStart { get; set; } = true;
    public string PayloadDir { get; set; } = "";
    public string LaunchScript { get; set; } = "play.ps1";

    public static string PathFor(string root) => Path.Combine(root, "data", "config.json");

    public static AppConfig Load(string root)
    {
        var file = PathFor(root);
        if (File.Exists(file))
        {
            try
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(file));
                if (cfg is not null)
                {
                    if (string.IsNullOrWhiteSpace(cfg.PayloadDir))
                        cfg.PayloadDir = Path.Combine(root, "versions", "current");
                    return cfg;
                }
            }
            catch { }
        }
        var fresh = new AppConfig { PayloadDir = Path.Combine(root, "versions", "current") };
        fresh.Save(root);
        return fresh;
    }

    public void Save(string root)
    {
        var file = PathFor(root);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
