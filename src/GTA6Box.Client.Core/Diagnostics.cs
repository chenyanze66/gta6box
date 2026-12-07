using System.IO.Compression;
using System.Text;
using System.Text.Json;
using GTA6Box.Core;

namespace GTA6Box.Client.Core;

/// <summary>L2 诊断包：日志尾部 + 环境快照，gzip 后 base64 上传（通常 &lt;100KB）。</summary>
public static class Diagnostics
{
    public static object Meta(string root)
    {
        var paths = new AppPaths(root);
        long free = 0;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
            free = drive.AvailableFreeSpace;
        }
        catch { }

        return new
        {
            root,
            current = paths.ReadCurrent(),
            prev = paths.ReadPrev(),
            pending = PendingVersion(paths),
            os = Environment.OSVersion.VersionString,
            machine = Environment.MachineName,
            user = Environment.UserName,
            free_bytes = free,
            // 内存 / 分页文件：闪退最常见的原因就是提交上限不够
            ram_total_bytes = MemoryInfo.TotalPhysical,
            ram_free_bytes = MemoryInfo.AvailablePhysical,
            commit_limit_bytes = MemoryInfo.CommitLimit,
            commit_used_bytes = MemoryInfo.CommitUsed,
            commit_free_bytes = MemoryInfo.CommitLimit > 0 ? MemoryInfo.CommitLimit - MemoryInfo.CommitUsed : 0,
            dotnet = Environment.Version.ToString(),
            collected_at = DateTimeOffset.Now.ToString("O"),
        };
    }

    private static string? PendingVersion(AppPaths paths)
    {
        var current = paths.ReadCurrent();
        if (current is not null && File.Exists(Path.Combine(paths.VersionDir(current), ".pending")))
            return current;
        return null;
    }

    public static async Task<string> CollectGzBase64Async(string root, CancellationToken ct)
    {
        var paths = new AppPaths(root);
        var sb = new StringBuilder();
        sb.AppendLine("=== GTA6Box 诊断包 ===");
        sb.AppendLine(JsonSerializer.Serialize(Meta(root), new JsonSerializerOptions { WriteIndented = true }));
        sb.AppendLine();
        sb.AppendLine("=== 目录 ===");
        try
        {
            foreach (var dir in Directory.GetDirectories(paths.VersionsDir))
                sb.AppendLine("  versions/" + Path.GetFileName(dir));
            if (paths.ReadCurrent() is { } cur)
            {
                var verDir = paths.VersionDir(cur);
                if (Directory.Exists(verDir))
                {
                    var files = Directory.GetFiles(verDir, "*", SearchOption.AllDirectories);
                    sb.AppendLine("  current " + cur + " 文件数 " + files.Length);
                }
            }
        }
        catch (Exception ex) { sb.AppendLine("  (读取失败: " + ex.Message + ")"); }

        sb.AppendLine();
        sb.AppendLine("=== client.log（末 400 行）===");
        foreach (var line in ClientLog.Tail(ClientLog.FileFor(root), 400)) sb.AppendLine(line);
        sb.AppendLine();
        sb.AppendLine("=== app.log（末 400 行）===");
        foreach (var line in ClientLog.Tail(Path.Combine(paths.LogsDir, "app.log"), 400)) sb.AppendLine(line);

        // 当前运行环境版本的 play.log：启动失败时靠它定位
        try
        {
            var cur = paths.ReadCurrent();
            if (!string.IsNullOrEmpty(cur))
            {
                var playLog = Path.Combine(paths.VersionDir(cur), "logs", "play.log");
                sb.AppendLine("=== play.log（当前版本末 200 行）===");
                foreach (var line in ClientLog.Tail(playLog, 200)) sb.AppendLine(line);
            }
        }
        catch { }
        sb.AppendLine();
        sb.AppendLine("=== last-run.json ===");
        try
        {
            var last = Path.Combine(paths.DataDir, "last-run.json");
            if (File.Exists(last)) sb.AppendLine(await File.ReadAllTextAsync(last, ct).ConfigureAwait(false));
        }
        catch { }

        var raw = Encoding.UTF8.GetBytes(sb.ToString());
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            await gz.WriteAsync(raw, ct).ConfigureAwait(false);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    /// <summary>L1 摘要：最近 20 行日志，随每次 report 附带。</summary>
    public static string Summary(string root, int lines = 20)
    {
        var merged = new List<string>();
        merged.AddRange(ClientLog.Tail(ClientLog.FileFor(root), lines));
        merged.AddRange(ClientLog.Tail(Path.Combine(root, "logs", "app.log"), lines));
        var tail = merged.Count > lines ? merged.GetRange(merged.Count - lines, lines) : merged;
        return string.Join("\n", tail);
    }
}
