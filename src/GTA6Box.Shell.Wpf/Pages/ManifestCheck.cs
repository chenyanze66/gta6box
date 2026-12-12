using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// manifest 校验：拿当前版本目录里的 .manifest.json 逐文件核对 路径 / 大小 / sha256。
/// 大小不符或缺失直接判不一致；sha256 只对"大小一致但想再确认"的前 12 个算（全量算 482 个文件要几十秒，界面会假死）。
/// 不一致不算通过，但**不阻断启动**（按 D1 降级口径）。
/// </summary>
public static class ManifestCheck
{
    public sealed record Result(
        bool HasManifest, int Total, int Ok,
        List<string> Missing, List<string> SizeBad, List<string> HashBad,
        TimeSpan Cost, string Message)
    {
        public int Bad => Missing.Count + SizeBad.Count + HashBad.Count;
        public bool Pass => HasManifest && Bad == 0;
    }

    private const int HashSample = 12;

    /// <summary>
    /// 用户/游戏可写的配置文件：大小会随运行变化，**不参与完整性比对**。
    /// 清单记的是打包时大小，游戏跑一次就改了（options.ini 里就有 frame_rate），
    /// 那个"不一致"永远存在，用户只会以为文件坏了并反复点修复（G5 报的 P1）。
    /// 白名单只这几类；核心文件（larp.exe / xinput1_4.dll / mods 里的 asi、dll）依然逐个比。
    /// </summary>
    private static bool IsWritableConfig(string rel)
    {
        var name = System.IO.Path.GetFileName(rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
        return name.Equals("options.ini", StringComparison.OrdinalIgnoreCase)
            || name.Equals("settings.ini", StringComparison.OrdinalIgnoreCase)
            || name.Equals("launch-overrides.json", StringComparison.OrdinalIgnoreCase);
    }

    public static Result Run(string root)
    {
        var sw = Stopwatch.StartNew();
        var missing = new List<string>();
        var sizeBad = new List<string>();
        var hashBad = new List<string>();
        int skippedWritable = 0;
        try
        {
            var installRoot = RuntimeSetup.InstallRoot(root);
            var file = Path.Combine(installRoot, ".manifest.json");
            if (!File.Exists(file))
                return new Result(false, 0, 0, missing, sizeBad, hashBad, sw.Elapsed, "这个版本没有清单文件，跳过逐文件核对");

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                return new Result(false, 0, 0, missing, sizeBad, hashBad, sw.Elapsed, "清单格式不认识，跳过逐文件核对");

            int total = 0, ok = 0;
            var hashCandidates = new List<(string Path, long Size, string Hash)>();

            foreach (var e in files.EnumerateArray())
            {
                total++;
                var path = e.TryGetProperty("path", out var p) ? (p.GetString() ?? "") : "";
                var size = e.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : -1;
                var hash = e.TryGetProperty("sha256", out var h) ? (h.GetString() ?? "") : "";
                if (path.Length == 0) continue;

                var full = Path.Combine(installRoot, path.Replace('/', Path.DirectorySeparatorChar));
                // 用户/游戏可写的配置文件**不参与大小与哈希比对**：清单记的是打包时的大小，
                // 游戏跑一次就会改（options.ini 里就有 frame_rate），这个"不一致"永远存在，
                // 用户看到只会以为文件坏了并反复点修复、永远修不掉（G5 报的 P1）。
                if (IsWritableConfig(path)) { skippedWritable++; continue; }

                if (!File.Exists(full)) { missing.Add(path); continue; }
                var actual = new FileInfo(full).Length;
                if (size >= 0 && actual != size) { sizeBad.Add(path + "（清单 " + size + "B / 实际 " + actual + "B）"); continue; }
                ok++;
                if (hashCandidates.Count < HashSample && hash.Length > 0) hashCandidates.Add((full, actual, hash));
            }

            // 抽样算 sha256：只算前 12 个，避免界面假死
            foreach (var (f, _, want) in hashCandidates)
            {
                try
                {
                    if (Hash(f) != want.ToLowerInvariant()) hashBad.Add(Path.GetFileName(f));
                }
                catch { }
            }

            sw.Stop();
            var bad = missing.Count + sizeBad.Count + hashBad.Count;
            var msg = bad == 0
                ? $"{total} 个文件核对通过"
                : $"{ok} / {total} 个文件核对通过，{bad} 个不一致";
            return new Result(true, total, ok, missing, sizeBad, hashBad, sw.Elapsed, msg);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new Result(false, 0, 0, missing, sizeBad, hashBad, sw.Elapsed, "核对失败：" + ex.GetType().Name);
        }
    }

    private static string Hash(string file)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(file);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    /// <summary>把前几条不一致拼成一句给界面。</summary>
    public static string Head(Result r)
    {
        var list = r.Missing.Select(x => "缺 " + x)
            .Concat(r.SizeBad.Select(x => "大小不符 " + x))
            .Concat(r.HashBad.Select(x => "校验不符 " + x))
            .Take(3).ToList();
        return list.Count == 0 ? "" : string.Join("；", list);
    }
}
