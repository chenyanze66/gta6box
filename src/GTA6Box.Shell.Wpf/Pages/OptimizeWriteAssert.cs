using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [OPT] G5 抓到的 P0：一键优化把界面中文「无边框窗口」直接写进 settings.ini（还按 GBK 落盘），
/// 引擎读到不认识的字符串当未知值忽略——用户以为设成了无边框，实际无效。
/// 这里钉四条：合法枚举、全文件无乱码、回读一致、写入计数 = 实际变化键数。
/// </summary>
internal static class OptimizeWriteAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-opt-write");
        try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        Directory.CreateDirectory(Path.Combine(tmp, "data"));
        var ini = Path.Combine(tmp, "data", "settings.ini");
        File.WriteAllLines(ini, new[]
        {
            "texture_quality = low",
            "upscaler_mode = native",
            "frame_generation = 3x",
            "display_mode = windowed",
        });

        var (wrote, bad, changes) = LaunchPage.ApplyRecommendedIn(tmp);
        var after = File.ReadAllLines(ini);
        string Val(string k)
        {
            foreach (var l in after)
            {
                var m = Regex.Match(l, @"^\s*" + k + @"\s*=\s*(.+)$");
                if (m.Success) return m.Groups[1].Value.Trim();
            }
            return "";
        }

        var mode = Val("display_mode");
        bool legalEnum = mode == "windowed" || mode == "borderless";
        int garbage = 0;
        foreach (var l in after)
            foreach (var ch in l)
                if (ch > 127) garbage++;
        log.Add($"[OPT] 一键优化后 display_mode 是合法枚举 -> 「{mode}」 全文件非 ASCII 字符 {garbage} 个"
            + $" {(legalEnum && garbage == 0 ? "PASS" : "FAIL")}");
        if (!legalEnum || garbage != 0) fails++;

        bool readback = Val("frame_generation") == "2x" && Val("texture_quality") == "medium"
                        && Val("upscaler_mode") == "performance";
        log.Add($"[OPT] 每键回读与写入一致 -> texture={Val("texture_quality")} upscaler={Val("upscaler_mode")} fg={Val("frame_generation")} {(readback ? "PASS" : "FAIL")}");
        if (!readback) fails++;

        bool diffShown = changes.Any(c => c.Contains("3×") && c.Contains("2×"));
        log.Add($"[OPT] 弹窗逐项差异文案包含被改动的键 -> 「{string.Join("；", changes)}」 {(diffShown ? "PASS" : "FAIL")}");
        if (!diffShown) fails++;

        bool countOk = wrote == changes.Count && bad == 0;
        log.Add($"[OPT] 写入计数 = 实际变化键数 -> 写入 {wrote} 项、差异 {changes.Count} 项、未生效 {bad} 项 {(countOk ? "PASS" : "FAIL")}");
        if (!countOk) fails++;

        // 帧率归一边界：非法值 → default 且弹窗有这行；合法值一个都不许碰
        var iniA = Path.Combine(tmp, "data", "settings.ini");
        Directory.CreateDirectory(Path.Combine(tmp, "data"));
        File.WriteAllLines(iniA, new[] { "texture_quality = medium", "upscaler_mode = performance", "frame_generation = 2x", "display_mode = borderless", "frame_rate = 1000" });
        var (_, _, chgA) = LaunchPage.ApplyRecommendedIn(tmp);
        string ReadKey(string path, string k)
        {
            foreach (var l in File.ReadAllLines(path))
            {
                var m = Regex.Match(l, @"^\s*" + k + @"\s*=\s*(.+)$");
                if (m.Success) return m.Groups[1].Value.Trim();
            }
            return "";
        }
        bool normOk = ReadKey(iniA, "frame_rate") == "default" && chgA.Any(c => c.Contains("帧率上限") && c.Contains("1000"));
        log.Add($"[OPT] frame_rate 非法值被归一 -> 「{ReadKey(iniA, "frame_rate")}」差异行「{chgA.FirstOrDefault(c => c.Contains("帧率上限"))}」 {(normOk ? "PASS" : "FAIL")}");
        if (!normOk) fails++;

        File.WriteAllLines(iniA, new[] { "texture_quality = medium", "upscaler_mode = performance", "frame_generation = 2x", "display_mode = borderless", "frame_rate = 60" });
        var (_, _, chgB) = LaunchPage.ApplyRecommendedIn(tmp);
        bool keepOk = ReadKey(iniA, "frame_rate") == "60" && !chgB.Any(c => c.Contains("帧率上限"));
        log.Add($"[OPT] frame_rate 合法值不许动 -> 「{ReadKey(iniA, "frame_rate")}」（期望 60）出现帧率差异行={chgB.Any(c => c.Contains("帧率上限"))} {(keepOk ? "PASS" : "FAIL")}");
        if (!keepOk) fails++;

        try { Directory.Delete(tmp, true); } catch { }
        return fails;
    }
}
