using System;
using System.IO;
using System.Linq;

namespace GTA6Box.Core;

/// <summary>启动时清理缓存：换版本残留的半截下载、解压临时目录、过旧的版本目录。</summary>
public static class CacheCleaner
{
    public static long Clean(string root, string? current)
    {
        long freed = 0;
        try
        {
            var update = Path.Combine(root, "data", "update");
            if (Directory.Exists(update))
            {
                foreach (var f in Directory.GetFiles(update))
                {
                    var name = Path.GetFileName(f);
                    if (!name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                        !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                    // 保留当前版本的半截包（可续传）
                    if (current is not null && name.StartsWith(current, StringComparison.OrdinalIgnoreCase)) continue;
                    try { freed += new FileInfo(f).Length; File.Delete(f); } catch { }
                }
            }
        }
        catch { }

        try
        {
            var vers = Path.Combine(root, "versions");
            if (Directory.Exists(vers))
            {
                // 解压临时目录
                foreach (var d in Directory.GetDirectories(vers, "*.tmp"))
                {
                    freed += DirSize(d);
                    try { Directory.Delete(d, true); } catch { }
                }
                // 旧版本：保留当前 + 最新一个
                var dirs = Directory.GetDirectories(vers)
                    .Where(d => !d.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(d => Path.GetFileName(d))
                    .ToList();
                var keep = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (current is not null) keep.Add(current);
                foreach (var d in dirs.Take(2)) keep.Add(Path.GetFileName(d));
                foreach (var d in dirs)
                {
                    if (keep.Contains(Path.GetFileName(d))) continue;
                    freed += DirSize(d);
                    try { Directory.Delete(d, true); } catch { }
                }
            }
        }
        catch { }
        return freed;
    }

    private static long DirSize(string dir)
    {
        try
        {
            long n = 0;
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                try { n += new FileInfo(f).Length; } catch { }
            return n;
        }
        catch { return 0; }
    }
}
