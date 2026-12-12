using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 缓存检测（只测量、不动文件）。老板 12-13 裁定：**自动检测，手动清理**——
/// 检测可以随时跑，清理必须由用户点按钮确认，绝不自动执行。
///
/// 为什么要缓存快照：`cache\larp` 在本机是 **39.9 万文件 / 28.9 GB**，
/// 同步数一遍会把页面卡死，所以测量一律后台线程，结果落 `data\cache-report.json`，
/// 进页先显示上次值并标「测量中」，量完再刷。
///
/// 分域与上限依据 `output\缓存复用与清理规则.md`：
/// dstorage 由引擎自己按 `LARP_DSTORAGE_CACHE_GB` 轮转（我们不碰它的文件）；
/// pipelines 22 GB、shaders 8 GB、images 500 MB、常驻目标 25 GB / 硬顶 32 GB。
/// </summary>
public static class CacheReport
{
    public const long PipelineCap = 22L << 30;
    public const long ShaderCap = 8L << 30;
    public const long ImageCap = 500L << 20;
    public const long TotalTarget = 25L << 30;
    public const long TotalHard = 32L << 30;

    public sealed class Domain
    {
        public string Id { get; set; } = "";
        public long Bytes { get; set; }
        public int Files { get; set; }
        public DateTime? LastWrite { get; set; }
        public long CapBytes { get; set; }
    }

    public sealed class Snapshot
    {
        public DateTime MeasuredAt { get; set; }
        public long TotalBytes { get; set; }
        public long ReclaimableBytes { get; set; }
        public bool GameRunning { get; set; }
        public List<Domain> Domains { get; set; } = new();
    }

    public static string CacheRoot(string root) => Path.Combine(root, "cache", "larp");
    public static string PathOf(string root) => Path.Combine(root, "data", "cache-report.json");

    /// <summary>读上次测量结果；没有或损坏返回 null。</summary>
    public static Snapshot? LoadCached(string root)
    {
        try
        {
            var p = PathOf(root);
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(p));
        }
        catch { return null; }
    }

    /// <summary>后台测量：立刻返回 Task，主线程不等待（这是「检测不阻塞」的落点）。</summary>
    public static Task<Snapshot> MeasureAsync(string root, CancellationToken ct = default)
        => Task.Run(() => Measure(root, ct), ct);

    public static Snapshot Measure(string root, CancellationToken ct = default)
    {
        var snap = new Snapshot { MeasuredAt = DateTime.Now, GameRunning = IsGameRunning() };
        var cache = CacheRoot(root);
        if (!Directory.Exists(cache)) return snap;

        long dstorage = 0, pipelines = 0, shaders = 0, images = 0;
        int fD = 0, fP = 0, fS = 0, fI = 0;
        DateTime? lD = null, lP = null, lS = null, lI = null;

        foreach (var dir in Directory.EnumerateDirectories(cache))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir).ToLowerInvariant();
            var (bytes, files, last) = DirSize(dir, ct);
            switch (name)
            {
                case "dstorage": dstorage = bytes; fD = files; lD = last; break;
                case "pipelines": pipelines = bytes; fP = files; lP = last; break;
                case "shaders": shaders = bytes; fS = files; lS = last; break;
                case "images": images = bytes; fI = files; lI = last; break;
            }
        }

        snap.Domains.Add(new Domain { Id = "dstorage", Bytes = dstorage, Files = fD, LastWrite = lD, CapBytes = 0 });
        snap.Domains.Add(new Domain { Id = "pipelines", Bytes = pipelines, Files = fP, LastWrite = lP, CapBytes = PipelineCap });
        snap.Domains.Add(new Domain { Id = "shaders", Bytes = shaders, Files = fS, LastWrite = lS, CapBytes = ShaderCap });
        snap.Domains.Add(new Domain { Id = "images", Bytes = images, Files = fI, LastWrite = lI, CapBytes = ImageCap });
        snap.TotalBytes = dstorage + pipelines + shaders + images;

        // 可回收 = images 超出保留 4 个的部分 + 旧版本目录（pipelines/shaders 的超限部分由清理器按 mtime 算，这里只给保守值）
        snap.ReclaimableBytes = CacheCleanup.EstimateReclaimable(root);
        return snap;
    }

    /// <summary>把快照落盘，供下次进页立刻显示。</summary>
    public static void Save(string root, Snapshot snap)
    {
        try
        {
            var p = PathOf(root);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, JsonSerializer.Serialize(snap,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>游戏在跑就不许清（正在读的缓存删了可能崩）。可被 GTA6BOX_FAKE_GAME_RUNNING=1 注入，供门禁验证。</summary>
    /// <summary>测试用：非 null 时代替真实进程探测（门禁里造不出真的游戏进程，但守门分支必须能被验到）。</summary>
    internal static bool? GameRunningForTest;

    public static bool IsGameRunning()
    {
        if (GameRunningForTest is { } forced) return forced;
        try { return GTA6Box.Client.Core.GameLauncher.IsRunning(); }
        catch { return false; }
    }

    private static (long Bytes, int Files, DateTime? Last) DirSize(string dir, CancellationToken ct)
    {
        long bytes = 0;
        int files = 0;
        DateTime? last = null;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if ((files & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                try
                {
                    var fi = new FileInfo(f);
                    bytes += fi.Length;
                    files++;
                    if (last is null || fi.LastWriteTime > last) last = fi.LastWriteTime;
                }
                catch { }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return (bytes, files, last);
    }

    /// <summary>给人看的大小：1.2 GB / 345 MB。</summary>
    public static string Human(long bytes)
        => bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0") + " GB"
           : Math.Max(1, bytes / (1L << 20)) + " MB";

    /// <summary>三条显示口径（正常态不露内部概念；有可清理项才出现；超硬顶才提示）。</summary>
    public static string StatusLine(Snapshot? s)
    {
        if (s is null) return "缓存 测量中…";
        var total = s.TotalBytes;
        if (total > TotalHard)
            return $"缓存 {Human(total)}，超过上限 {Human(TotalHard)}，建议清理";
        if (s.ReclaimableBytes > 64L << 20)
            return $"缓存 {Human(total)} · 可清理 {Human(s.ReclaimableBytes)}";
        return $"缓存 {Human(total)}";
    }
}
