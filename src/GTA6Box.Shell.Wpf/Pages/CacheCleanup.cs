using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 缓存清理（**只在用户点按钮并确认后执行**，绝不自动跑）。
///
/// 规则（`output\缓存复用与清理规则.md`）：
/// ・`images`：按 mtime 保留最近 4 个 `larp-image-*.dll`，其余删（旧内核产物，已失效）；
/// ・`versions`：删掉 `current.txt` / `prev.txt` 之外的版本目录（回退用的两个必须留）；
/// ・`pipelines`：**只有在超过 22 GB 时**才删最旧的 `blobs-*` 目录，**永远保留最新 1 个**；
///   **不解析目录名里的 64 位指纹**——那是 larp 内部 blake3，猜含义必然误删；
/// ・`shaders`：**只有超过 8 GB 时**按桶目录 mtime 保留最近 128 个，其余删；
/// ・`dstorage`：**一个文件都不碰**（引擎自己按 `LARP_DSTORAGE_CACHE_GB` 轮转）；
/// ・游戏在跑：直接拒绝执行（正在读的缓存删了可能崩）。
/// </summary>
public static class CacheCleanup
{
    public const int KeepImages = 4;
    public const int KeepShaderBuckets = 128;

    public sealed class Result
    {
        public bool Ran { get; set; }
        public string? Refused { get; set; }
        public long Freed { get; set; }
        public long BeforeBytes { get; set; }
        public long AfterBytes { get; set; }
        public List<string> Actions { get; set; } = new();
    }

    /// <summary>不确认就不动任何文件（门禁 [CACHE] 清理需确认 的落点）。</summary>
    public static Result Run(string root, bool confirmed)
    {
        var r = new Result();
        if (!confirmed) { r.Refused = "未确认"; return r; }
        if (CacheReport.IsGameRunning()) { r.Refused = "游戏运行中"; return r; }

        var cache = CacheReport.CacheRoot(root);
        try
        {
            r.BeforeBytes = MeasureTree(cache);

            CleanImages(root, r);
            CleanVersions(root, r);
            CleanPipelines(cache, r);
            CleanShaders(cache, r);

            r.AfterBytes = MeasureTree(cache);
            r.Freed = Math.Max(0, r.BeforeBytes - r.AfterBytes);
            r.Ran = true;
            Log(root, $"cache_clean=freed={r.Freed}\tbefore={r.BeforeBytes}\tafter={r.AfterBytes}\tactions={r.Actions.Count}");
        }
        catch (Exception ex)
        {
            r.Refused = ex.GetType().Name;
            Log(root, $"cache_clean=failed\terror={ex.GetType().Name}");
        }
        return r;
    }

    /// <summary>估算可回收：images 超出保留数的部分 + 非 current/prev 的版本目录。保守计算，不含 pipelines/shaders。</summary>
    public static long EstimateReclaimable(string root)
    {
        long sum = 0;
        try
        {
            var images = Path.Combine(CacheReport.CacheRoot(root), "images");
            if (Directory.Exists(images))
            {
                var files = Directory.GetFiles(images, "larp-image-*.dll")
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(f => f.LastWriteTime)
                    .Skip(KeepImages);
                sum += files.Sum(f => f.Length);
            }

            var (cur, prev) = Pointers(root);
            var vers = Path.Combine(root, "versions");
            if (Directory.Exists(vers))
            {
                foreach (var d in Directory.GetDirectories(vers))
                {
                    var name = Path.GetFileName(d);
                    if (string.Equals(name, cur, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(name, prev, StringComparison.OrdinalIgnoreCase)) continue;
                    sum += MeasureTree(d);
                }
            }
        }
        catch { }
        return sum;
    }

    private static void CleanImages(string root, Result r)
    {
        var images = Path.Combine(CacheReport.CacheRoot(root), "images");
        if (!Directory.Exists(images)) return;
        var keep = Directory.GetFiles(images, "larp-image-*.dll")
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTime)
            .Take(KeepImages)
            .Select(f => f.FullName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var f in Directory.GetFiles(images, "larp-image-*.dll"))
        {
            if (keep.Contains(f)) continue;
            try { File.Delete(f); r.Actions.Add("images:" + Path.GetFileName(f)); } catch { }
        }
    }

    private static void CleanVersions(string root, Result r)
    {
        var (cur, prev) = Pointers(root);
        var vers = Path.Combine(root, "versions");
        if (!Directory.Exists(vers)) return;
        foreach (var d in Directory.GetDirectories(vers))
        {
            var name = Path.GetFileName(d);
            if (string.Equals(name, cur, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(name, prev, StringComparison.OrdinalIgnoreCase)) continue;
            try { Directory.Delete(d, true); r.Actions.Add("versions:" + name); } catch { }
        }
    }

    private static void CleanPipelines(string cache, Result r)
    {
        var dir = Path.Combine(cache, "pipelines");
        if (!Directory.Exists(dir)) return;
        var blobs = Directory.GetDirectories(dir, "blobs-*")
            .Select(d => new DirectoryInfo(d))
            .OrderByDescending(d => d.LastWriteTime)
            .ToList();
        if (blobs.Count <= 1) return;

        long total = blobs.Sum(b => MeasureTree(b.FullName));
        if (total <= CacheReport.PipelineCap) return;

        // 永远保留最新 1 个；其余按 mtime 从旧到新删，直到回到上限以内
        foreach (var b in blobs.Skip(1).Reverse())
        {
            if (total <= CacheReport.PipelineCap) break;
            var sz = MeasureTree(b.FullName);
            try { Directory.Delete(b.FullName, true); total -= sz; r.Actions.Add("pipelines:" + b.Name); } catch { }
        }
    }

    private static void CleanShaders(string cache, Result r)
    {
        var dir = Path.Combine(cache, "shaders");
        if (!Directory.Exists(dir)) return;
        var buckets = Directory.GetDirectories(dir)
            .Select(d => new DirectoryInfo(d))
            .OrderByDescending(d => d.LastWriteTime)
            .ToList();
        if (buckets.Count <= KeepShaderBuckets) return;

        long total = buckets.Sum(b => MeasureTree(b.FullName));
        if (total <= CacheReport.ShaderCap) return;

        foreach (var b in buckets.Skip(KeepShaderBuckets).Reverse())
        {
            if (total <= CacheReport.ShaderCap) break;
            var sz = MeasureTree(b.FullName);
            try { Directory.Delete(b.FullName, true); total -= sz; r.Actions.Add("shaders:" + b.Name); } catch { }
        }
    }

    private static (string? Cur, string? Prev) Pointers(string root)
    {
        string? cur = null, prev = null;
        try { if (File.Exists(Path.Combine(root, "current.txt"))) cur = File.ReadAllText(Path.Combine(root, "current.txt")).Trim(); } catch { }
        try { if (File.Exists(Path.Combine(root, "prev.txt"))) prev = File.ReadAllText(Path.Combine(root, "prev.txt")).Trim(); } catch { }
        return (cur, prev);
    }

    private static long MeasureTree(string dir)
    {
        try
        {
            long sum = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                try { sum += new FileInfo(f).Length; } catch { }
            return sum;
        }
        catch { return 0; }
    }

    private static void Log(string root, string line)
    {
        try
        {
            var dir = Path.Combine(root, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "cache-clean.log"),
                $"{DateTime.Now:s}\t{line}{Environment.NewLine}");
        }
        catch { }
    }
}
