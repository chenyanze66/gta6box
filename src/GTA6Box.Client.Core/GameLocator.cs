using System.Text.RegularExpressions;

namespace GTA6Box.Client.Core;

public enum GameStatus { Found, NeedsExtract, NotFound }

public sealed record GameLocation(
    GameStatus Status,
    string? GameDir,
    string? ExePath,
    string? ArchiveDir,
    int PartCount,
    long PartBytes);

/// <summary>找游戏本体：先找已解压（四件套齐全），再提示压缩包；只做固定候选 + 浅层，绝不扫全盘。</summary>
public static class GameLocator
{
    private static readonly string[] Markers =
    {
        "game_scarlett_master.exe",
        "gameos.xvd",
        "appxmanifest.xml",
        "MicrosoftGame.Config",
    };

    public static bool LooksLikeGame(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            return Markers.All(m => File.Exists(Path.Combine(dir, m)));
        }
        catch { return false; }
    }

    /// <summary>在给定目录及其一层子目录里找四件套。</summary>
    public static string? FindGameUnder(string dir)
    {
        if (LooksLikeGame(dir)) return dir;
        try
        {
            foreach (var sub in Directory.GetDirectories(dir))
            {
                if (LooksLikeGame(sub)) return sub;
            }
        }
        catch { }
        return null;
    }

    public static GameLocation Locate(string? configured, Action<string>? log = null,
        string? archiveDir = null)
    {
        // 用户明确指定了压缩包目录：优先按它判断，不再乱扫
        if (!string.IsNullOrWhiteSpace(archiveDir))
        {
            if (FindPartsIn(archiveDir) is { } hit)
            {
                log?.Invoke("使用指定的压缩包目录: " + hit.Dir + " (" + hit.Count + " 卷)");
                return new GameLocation(GameStatus.NeedsExtract, null, null, hit.Dir, hit.Count, hit.Bytes);
            }
            log?.Invoke("指定的压缩包目录里没有 part01: " + archiveDir);
        }

        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (LooksLikeGame(configured))
                return new GameLocation(GameStatus.Found, configured,
                    Path.Combine(configured, "game_scarlett_master.exe"), null, 0, 0);
            var nested = FindGameUnder(configured);
            if (nested is not null)
                return new GameLocation(GameStatus.Found, nested,
                    Path.Combine(nested, "game_scarlett_master.exe"), null, 0, 0);
            log?.Invoke("配置目录里没有四件套: " + configured);
        }

        if (!SkipFixedCandidates)
        foreach (var drive in DriveLetters())
        {
            var roots = new[]
            {
                Path.Combine(drive, "GTA6", "extracted"),
                Path.Combine(drive, "GTA6"),
                Path.Combine(drive, "Games", "GTA6"),
                Path.Combine(drive, "Grand Theft Auto VI(1)", "Xbox Series build v1.0.2.1"),
            };
            foreach (var root in roots)
            {
                var hit = FindGameUnder(root);
                if (hit is not null)
                {
                    log?.Invoke("找到已解压: " + hit);
                    return new GameLocation(GameStatus.Found, hit,
                        Path.Combine(hit, "game_scarlett_master.exe"), null, 0, 0);
                }
            }
        }

        // 固定候选没命中：浅扫（每盘最多三层，跳过系统目录，限时 6 秒）
        if (!SkipScan)
        {
            var found = ShallowScan(log);
            if (found is not null)
            {
                log?.Invoke("浅扫找到已解压: " + found);
                return new GameLocation(GameStatus.Found, found,
                    Path.Combine(found, "game_scarlett_master.exe"), null, 0, 0);
            }
        }

        // 没找到解压版，再看压缩包（只读目录项，不读内容、不解压）
        var skipArchiveRoots = Environment.GetEnvironmentVariable("GTA6BOX_NO_ARCHIVE_SCAN") == "1";
        foreach (var drive in skipArchiveRoots ? Array.Empty<string>() : DriveLetters().ToArray())
        {
            var archiveRoots = new[]
            {
                Path.Combine(drive, "Grand Theft Auto VI(1)"),
                Path.Combine(drive, "GTA6"),
                drive,
            };
            foreach (var root in archiveRoots)
            {
                var found = FindParts(root);
                if (found is not null)
                {
                    log?.Invoke("找到压缩包: " + found.Value.Dir + " (" + found.Value.Count + " 卷)");
                    return new GameLocation(GameStatus.NeedsExtract, null, null,
                        found.Value.Dir, found.Value.Count, found.Value.Bytes);
                }
            }
        }

        return new GameLocation(GameStatus.NotFound, null, null, null, 0, 0);
    }

    private static bool SkipFixedCandidates =>
        Environment.GetEnvironmentVariable("GTA6BOX_SCAN_ONLY") == "1";

    private static bool SkipScan =>
        Environment.GetEnvironmentVariable("GTA6BOX_NO_SCAN") == "1";

    private static readonly HashSet<string> SkipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "program files", "program files (x86)", "programdata", "$recycle.bin",
        "system volume information", "appdata", "node_modules", ".git", ".vs", "obj", "bin",
        "intel", "amd", "nvidia", "temp", "tmp", "backup", "backups", "quarantine",
    };

    private static string[] SafeDirs(string dir)
    {
        try { return Directory.GetDirectories(dir); }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>每盘扫最多三层目录找四件套，最多 8000 个目录 / 6 秒，绝不深扫全盘。</summary>
    private static string? ShallowScan(Action<string>? log)
    {
        var began = DateTime.UtcNow;
        var visited = 0;
        bool BudgetLeft()
        {
            visited++;
            return visited <= 8000 && (DateTime.UtcNow - began).TotalSeconds <= 6;
        }

        foreach (var drive in DriveLetters())
        {
            foreach (var d1 in SafeDirs(drive))
            {
                if (SkipNames.Contains(Path.GetFileName(d1))) continue;
                if (LooksLikeGame(d1)) return d1;

                foreach (var d2 in SafeDirs(d1))
                {
                    if (!BudgetLeft()) { log?.Invoke("浅扫达到上限（" + visited + " 个目录）"); return null; }
                    if (SkipNames.Contains(Path.GetFileName(d2))) continue;
                    if (LooksLikeGame(d2)) return d2;

                    foreach (var d3 in SafeDirs(d2))
                    {
                        if (!BudgetLeft()) { log?.Invoke("浅扫达到上限（" + visited + " 个目录）"); return null; }
                        if (SkipNames.Contains(Path.GetFileName(d3))) continue;
                        if (LooksLikeGame(d3)) return d3;
                    }
                }
            }
        }
        log?.Invoke("浅扫 " + visited + " 个目录没找到");
        return null;
    }

    /// <summary>自动选目录：配置里没有就检测，检测到就写回配置，之后不再重复扫。</summary>
    public static string? EnsureSelected(string root, AppConfig cfg, Action<string>? log)
    {
        if (!string.IsNullOrWhiteSpace(cfg.GameDir) && LooksLikeGame(cfg.GameDir)) return cfg.GameDir;
        var loc = Locate(cfg.GameDir, log);
        if (loc.Status == GameStatus.Found && loc.GameDir is not null)
        {
            cfg.GameDir = loc.GameDir;
            cfg.Save(root);
            log?.Invoke("已自动选择游戏目录: " + loc.GameDir);
            return loc.GameDir;
        }
        return null;
    }

    private static IEnumerable<string> DriveLetters()
    {
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
            yield return d.RootDirectory.FullName;
        }
    }

    private static (string Dir, int Count, long Bytes)? FindParts(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return null;
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (FindPartsIn(dir) is { } hit) return hit;
            }
            return FindPartsIn(root);
        }
        catch { return null; }
    }

    private static (string Dir, int Count, long Bytes)? FindPartsIn(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return null;
            // 用正则找分卷：part1.rar / part01.rar / part001.rar 都认
            var parts = GameExtractor.PartFiles(dir);
            if (parts.Count == 0) return null;
            var hasFirst = parts.Any(p => Regex.IsMatch(Path.GetFileName(p), @"part0*1\.", RegexOptions.IgnoreCase));
            if (!hasFirst) return null;
            long bytes = 0;
            foreach (var f in parts) bytes += new FileInfo(f).Length;
            return (dir, parts.Count, bytes);
        }
        catch { return null; }
    }
}
