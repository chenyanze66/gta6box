using System.Text.RegularExpressions;

namespace GTA6Box.Client.Core;

public sealed record ScanResult(
    GameStatus Status,
    string? GameDir,
    string? ArchiveDir,
    int PartCount,
    long PartBytes,
    int DirsScanned,
    TimeSpan Elapsed);

/// <summary>全盘扫描：找已解压的游戏本体，或者分卷压缩包。安全、可取消、带进度。</summary>
public static class GameScanner
{
    private static readonly HashSet<string> SkipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "program files", "program files (x86)", "programdata", "appdata",
        "$recycle.bin", "system volume information", "node_modules", ".git", ".vs",
        "obj", "bin", "intel", "amd", "nvidia", "temp", "tmp", "backup", "backups",
        "quarantine", "recovery", "perflogs", "msocache", "$windows.~ws", "$windows.~bt",
        "windowsapps", "packages", "microsoft", "assembly", "driverstore", "winsxs",
    };

    private static readonly Regex PartRegex =
        new(@"part0*1\.(rar|exe|001)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IEnumerable<string> FixedDrives()
    {
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
            yield return d.RootDirectory.FullName;
        }
    }

    /// <summary>广度优先遍历所有固定盘。回调参数：(已扫目录数, 当前目录)。</summary>
    public static async Task<ScanResult> ScanAsync(Action<int, string>? progress, CancellationToken ct,
        Action<string>? log = null)
    {
        var started = DateTime.UtcNow;
        var queue = new Queue<string>();
        // 测试/排障用：只扫指定根目录
        var only = Environment.GetEnvironmentVariable("GTA6BOX_SCAN_ROOT");
        var roots = string.IsNullOrWhiteSpace(only) ? FixedDrives() : new[] { only };
        foreach (var root in roots) queue.Enqueue(root);
        var scanned = 0;
        var lastReport = DateTime.UtcNow;

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = queue.Dequeue();
            scanned++;

            // 找已解压：四件套齐全
            try
            {
                if (GameLocator.LooksLikeGame(dir))
                {
                    log?.Invoke("全盘扫描找到已解压: " + dir);
                    return new ScanResult(GameStatus.Found, dir, null, 0, 0, scanned,
                        DateTime.UtcNow - started);
                }
            }
            catch { }

            // 找分卷压缩包
            try
            {
                var parts = Directory.GetFiles(dir, "*.rar")
                    .Concat(Directory.GetFiles(dir, "*.part01.exe"))
                    .Where(f => PartRegex.IsMatch(Path.GetFileName(f)) ||
                                Regex.IsMatch(Path.GetFileName(f), @"part0*1\.", RegexOptions.IgnoreCase))
                    .ToArray();
                if (parts.Length > 0)
                {
                    var all = GameExtractor.PartFiles(dir);
                    if (all.Count > 0)
                    {
                        long bytes = 0;
                        foreach (var f in all)
                        {
                            try { bytes += new FileInfo(f).Length; } catch { }
                        }
                        log?.Invoke("全盘扫描找到压缩包: " + dir + "（" + all.Count + " 卷）");
                        return new ScanResult(GameStatus.NeedsExtract, null, dir, all.Count, bytes, scanned,
                            DateTime.UtcNow - started);
                    }
                }
            }
            catch { }

            // 子目录入队
            try
            {
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (SkipNames.Contains(name)) continue;
                    try
                    {
                        var attr = File.GetAttributes(sub);
                        if ((attr & FileAttributes.ReparsePoint) != 0) continue;   // 跳过符号链接，防死循环
                    }
                    catch { }
                    queue.Enqueue(sub);
                }
            }
            catch { }

            if ((DateTime.UtcNow - lastReport).TotalSeconds >= 2)
            {
                lastReport = DateTime.UtcNow;
                progress?.Invoke(scanned, dir);
                await Task.Yield();
            }
        }

        log?.Invoke("全盘扫描结束，共扫 " + scanned + " 个目录，没找到");
        return new ScanResult(GameStatus.NotFound, null, null, 0, 0, scanned, DateTime.UtcNow - started);
    }
}
