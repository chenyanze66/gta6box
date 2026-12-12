using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [CACHE] 缓存面板断言（PM 定的五条），全部对着 **CacheReport / CacheCleanup 的真实实现**跑，
/// 不重复造一套界面（界面在诊断页，由 win 老哥实现）。
///
///   ① 正常态不露内部词（dstorage / pipelines / blobs / shaders / images / larp 命中 0），三条口径形态正确；
///   ② 测量在后台，主线程不等待（39.9 万文件同步数必然卡死页面）；
///   ③ 清理由按钮触发且**必须确认**——不确认一个文件都不动；
///   ④ 游戏运行中拒绝清理（守门在 CacheCleanup 内部，不靠界面自觉）；
///   ⑤ 清理后回执含释放字节与前后总量。
/// </summary>
internal static class CacheAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;
        fails += DisplayText(log);
        fails += MeasureNotBlocking(log);
        fails += CleanGuards(log);
        return fails;
    }

    // ── ① 文案：三条口径 + 不露内部词 ─────────────────────────────
    private static int DisplayText(List<string> log)
    {
        int fails = 0;
        var normal = new CacheReport.Snapshot { TotalBytes = 29L << 30, ReclaimableBytes = 0 };
        var reclaim = new CacheReport.Snapshot { TotalBytes = 29L << 30, ReclaimableBytes = 600L << 20 };
        var over = new CacheReport.Snapshot { TotalBytes = 34L << 30, ReclaimableBytes = 0 };

        var l1 = CacheReport.StatusLine(normal);
        var l2 = CacheReport.StatusLine(reclaim);
        var l3 = CacheReport.StatusLine(over);
        var l0 = CacheReport.StatusLine(null);

        bool shape = l1.Contains("缓存") && !l1.Contains("可清理")
                  && l2.Contains("可清理")
                  && l3.Contains("超过上限") && l3.Contains("建议清理")
                  && l0.Contains("测量中");

        var bad = new[] { "dstorage", "pipelines", "blobs", "shaders", "images", "larp", "cache\\" };
        int hits = 0;
        foreach (var t in new[] { l1, l2, l3, l0 })
            foreach (var w in bad)
                if (t.Contains(w, StringComparison.OrdinalIgnoreCase)) hits++;

        log.Add($"[CACHE] ① 三条口径 -> 「{l1}」/「{l2}」/「{l3}」形态正确={shape} 内部词命中={hits}"
            + $" {(shape && hits == 0 ? "PASS" : "FAIL")}");
        if (!(shape && hits == 0)) fails++;
        return fails;
    }

    // ── ② 测量不许阻塞主线程 ────────────────────────────────────
    private static int MeasureNotBlocking(List<string> log)
    {
        int fails = 0;
        var root = Path.Combine(Path.GetTempPath(), "gta6box-cache-assert");
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        var dir = Path.Combine(root, "cache", "larp", "pipelines", "nvidia", "0123456789abcdef");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 400; i++) File.WriteAllBytes(Path.Combine(dir, "f" + i + ".bin"), new byte[4096]);

        try
        {
            var sw = Stopwatch.StartNew();
            var task = CacheReport.MeasureAsync(root);      // 调用即返回：界面拿到的必须是 Task，不是结果
            sw.Stop();
            bool returnedFast = sw.ElapsedMilliseconds < 500;
            task.Wait(30000);
            bool gotBytes = task.IsCompletedSuccessfully && task.Result.TotalBytes > 0;
            log.Add($"[CACHE] ② 测量不阻塞 -> 调用返回 {sw.ElapsedMilliseconds}ms 拿到总量={gotBytes}"
                + $" {(returnedFast && gotBytes ? "PASS" : "FAIL")}");
            if (!(returnedFast && gotBytes)) fails++;
        }
        catch (Exception ex)
        {
            fails++;
            log.Add($"[CACHE] ② 测量不阻塞 -> 异常 {ex.GetType().Name} FAIL");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
        return fails;
    }

    // ── ③ 需确认 / ④ 游戏运行中拒绝 / ⑤ 回执数字 ──────────────────
    private static int CleanGuards(List<string> log)
    {
        int fails = 0;
        var root = Path.Combine(Path.GetTempPath(), "gta6box-cache-clean");
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        // 造一个"旧版本"目录，确保有东西可清
        var oldVer = Path.Combine(root, "cache", "larp", "pipelines", "nvidia", "oldver-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(oldVer);
        for (int i = 0; i < 5; i++) File.WriteAllBytes(Path.Combine(oldVer, "x" + i + ".bin"), new byte[8192]);
        File.WriteAllText(Path.Combine(root, "current.txt"), "2026.12.13.0142");
        int filesBefore = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;

        var prev = CacheReport.GameRunningForTest;
        try
        {
            // ③ 不确认 → 一个文件都不动
            CacheReport.GameRunningForTest = false;
            var r0 = CacheCleanup.Run(root, confirmed: false);
            int filesAfterNoConfirm = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;
            bool refused = !r0.Ran && r0.Refused == "未确认" && filesAfterNoConfirm == filesBefore;
            log.Add($"[CACHE] ③ 未确认不删 -> Ran={r0.Ran} 原因「{r0.Refused}」"
                + $" 文件数 {filesBefore}→{filesAfterNoConfirm} {(refused ? "PASS" : "FAIL")}");
            if (!refused) fails++;

            // ④ 游戏运行中 → 拒绝（守门在 CacheCleanup 内部，不靠界面自觉）
            CacheReport.GameRunningForTest = true;
            var r1 = CacheCleanup.Run(root, confirmed: true);
            int filesWhileRunning = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;
            bool blocked = !r1.Ran && r1.Refused == "游戏运行中" && filesWhileRunning == filesBefore;
            log.Add($"[CACHE] ④ 游戏运行中拒绝清理 -> Ran={r1.Ran} 原因「{r1.Refused}」"
                + $" 文件数仍为 {filesWhileRunning} {(blocked ? "PASS" : "FAIL")}");
            if (!blocked) fails++;

            // ⑤ 确认后执行：回执必须有"释放多少 + 前后总量"
            CacheReport.GameRunningForTest = false;
            var r2 = CacheCleanup.Run(root, confirmed: true);
            bool receiptOk = r2.Ran && r2.BeforeBytes >= r2.AfterBytes
                             && r2.AfterBytes == r2.BeforeBytes - r2.Freed
                             && r2.Freed >= 0;
            var receipt = $"已释放 {CacheReport.Human(r2.Freed)}（{CacheReport.Human(r2.BeforeBytes)} → {CacheReport.Human(r2.AfterBytes)}）";
            bool receiptHasArrow = receipt.Contains("→") && receipt.Contains("已释放");
            log.Add($"[CACHE] ⑤ 确认后执行 -> Ran={r2.Ran} 释放={CacheReport.Human(r2.Freed)}"
                + $" 前={CacheReport.Human(r2.BeforeBytes)} 后={CacheReport.Human(r2.AfterBytes)}"
                + $" 回执「{receipt}」 {(receiptOk && receiptHasArrow ? "PASS" : "FAIL")}");
            if (!(receiptOk && receiptHasArrow)) fails++;
        }
        finally
        {
            CacheReport.GameRunningForTest = prev;
            try { Directory.Delete(root, true); } catch { }
        }
        return fails;
    }
}
