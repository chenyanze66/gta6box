using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [VRAM] 显存读数与档位断言（P0：把 4GB 卡判成 8GB 档，用户游戏直接崩）。
///
/// 事故链：注册表脚本把「全机最大显存」配到「评分最高那张卡」的名字上（还遍历了卸载残留/虚拟显示器），
/// 于是一台 GTX 1050 Ti 4GB 被读成 8151MB → 8GB 档 → 1920×1080 预设 → DXGI_ERROR_DEVICE_REMOVED。
///
/// 判据：
///   ① 4GB 必须落 tier-4g（1280×720 / 640×360），绝不许是 tier-8g；
///   ② AdapterRAM 溢出值（4294967295 / 4GB 整）判不可信，不许当成显存；
///   ③ 本机真机交叉校验：nvidia-smi 可用时，读数必须与它一致（不许拿注册表里的别人的值）。
/// </summary>
internal static class VramDetectAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;

        // ① 4GB → tier-4g；8GB → tier-8g（对照），并确认 4GB 的输出是 720p 不是 1080p
        var t4 = GTA6Box.Client.Core.VramProfile.For(4096);
        var t8 = GTA6Box.Client.Core.VramProfile.For(8192);
        bool fourOk = t4.Code == "tier-4g" && t4.Output.Contains("1280") && !t4.Output.Contains("1920");
        log.Add($"[VRAM] ① 4GB → {t4.Code}「{t4.Label}」输出 {t4.Output}/{t4.Internal}"
            + $"（对照 8GB → {t8.Code}）{(fourOk ? " PASS" : " FAIL")}");
        if (!fourOk) fails++;

        // ② AdapterRAM 溢出判定
        bool spill = !GTA6Box.Client.Core.HardwareDetect.AdapterRamUsable(4294967295L)      // 溢出哨兵
                     && !GTA6Box.Client.Core.HardwareDetect.AdapterRamUsable(4L * 1024 * 1024 * 1024)  // 4GB 整（不可区分）
                     && GTA6Box.Client.Core.HardwareDetect.AdapterRamUsable(2L * 1024 * 1024 * 1024);  // 2GB 正常
        log.Add($"[VRAM] ② AdapterRAM 溢出判不可信 -> 4294967295/4GB 均不可信、2GB 可信={spill}"
            + $" {(spill ? "PASS" : "FAIL")}");
        if (!spill) fails++;

        // ③ 真机交叉校验：nvidia-smi 直读 vs 客户端读数（不经沙箱开关的直读）
        var smi = NvidiaSmi();
        if (smi <= 0)
        {
            SelfTest.Skipped++;
            log.Add("[VRAM] ③ SKIP 本机无 nvidia-smi，非 N 卡，本条跳过（不判 PASS；计入 skipped）");
        }
        else
        {
            var root = Path.Combine(Path.GetTempPath(), "gta6box-vram-assert");
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            Directory.CreateDirectory(Path.Combine(root, "data"));
            var info = GTA6Box.Client.Core.HardwareDetect.Detect(root);
            bool match = info.VramMb == smi;
            log.Add($"[VRAM] ③ 真机交叉：客户端读到 {info.VramMb}MB / nvidia-smi 报 {smi}MB"
                + $" 一致={match} {(match ? "PASS" : "FAIL")}");
            if (!match) fails++;
            try { Directory.Delete(root, true); } catch { }
        }
        return fails;
    }

    private static int NvidiaSmi()
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            psi.ArgumentList.Add("--query-gpu=memory.total");
            psi.ArgumentList.Add("--format=csv,noheader,nounits");
            using var p = Process.Start(psi);
            if (p is null) return 0;
            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(4000);
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(line.Trim(), out var mb) && mb > 0) return mb;
        }
        catch { }
        return 0;
    }
}
