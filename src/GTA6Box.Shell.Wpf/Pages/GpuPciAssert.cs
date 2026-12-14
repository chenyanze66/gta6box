using System;
using System.Collections.Generic;
using System.IO;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [GPU] 卡型判据与卡名解耦（P0：老板那台 5060 被改了名，界面/后台显示成 GTX 1050 Ti）。
///
/// 判据：
///   ① 厂商与架构**只认 PCI VendorID/DeviceID**，卡名只用于展示；
///   ② 卡名与 PCI 矛盾时留 `gpu_name_mismatch name=... pci=...` 的 ASCII 痕，并按 PCI 判；
///   ③ 本机真机交叉：`HardwareDetect` 报的厂商必须等于 PCI 判出来的厂商。
/// </summary>
internal static class GpuPciAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;

        var pci = GTA6Box.Client.Core.GpuPci.Read();

        // ① PCI 身份可读 + 架构按 DEV 区间判
        bool archOk =
            GTA6Box.Client.Core.GpuPci.ArchOf(0x10DE, 0x2F04) == GTA6Box.Client.Core.GpuArch.NvidiaBlackwell   // 50 系
            && GTA6Box.Client.Core.GpuPci.ArchOf(0x10DE, 0x1C82) == GTA6Box.Client.Core.GpuArch.NvidiaPascal    // 1050 Ti 真身
            && GTA6Box.Client.Core.GpuPci.ArchOf(0x10DE, 0x2D04) == GTA6Box.Client.Core.GpuArch.NvidiaBlackwell // 5060
            && GTA6Box.Client.Core.GpuPci.ArchOf(0x10DE, 0x2782) == GTA6Box.Client.Core.GpuArch.NvidiaAda       // 4070 Ti
            && GTA6Box.Client.Core.GpuPci.ArchOf(0x10DE, 0x2504) == GTA6Box.Client.Core.GpuArch.NvidiaAmpere;   // 3060
        log.Add($"[GPU] ① 架构按 PCI DeviceID 判 -> 5070/1050Ti/5060/4070Ti/3060 全部对位={archOk}"
            + $" {(archOk ? "PASS" : "FAIL")}");
        if (!archOk) fails++;

        // ② 名字与 PCI 矛盾时必须能识别出来（本机就是这种状态）
        if (pci is null)
        {
            SelfTest.Skipped++;
            log.Add("[GPU] ② SKIP 本机读不到 PCI 身份，本条跳过（不判 PASS；计入 skipped）trace=" + GTA6Box.Client.Core.GpuPci.DebugTrace);
        }
        else
        {
            var fromName = GTA6Box.Client.Core.GpuPci.ArchFromName(pci.DriverName);
            bool detected = GTA6Box.Client.Core.GpuPci.NameConflictsWithArch(pci.DriverName, pci.Arch);
            var line = GTA6Box.Client.Core.GpuPci.MismatchLine(pci);
            bool lineOk = line.StartsWith("gpu_name_mismatch", StringComparison.Ordinal) && line.Contains("pci=");
            // 名字与 PCI 一致时 detected 必须为 false（不许乱报）；不一致时必须为 true
            bool expect = fromName is not null && fromName != pci.Arch;
            log.Add($"[GPU] ② 卡名 vs PCI -> name「{pci.DriverName}」pci={pci.DeviceId} arch={pci.Arch}"
                + $" 名字世代={fromName?.ToString() ?? "无"} 判出矛盾={detected}（期望 {expect}）留痕={lineOk}"
                + $" {(detected == expect && lineOk ? "PASS" : "FAIL")}");
            if (!(detected == expect && lineOk)) fails++;
            if (detected) log.Add($"[GPU]   {line}");   // 只在真矛盾时留痕，别把正常机器刷成噪声
        }

        // ③ 真机交叉：客户端报的厂商 == PCI 判出来的厂商
        var root = Path.Combine(Path.GetTempPath(), "gta6box-gpu-assert");
        try
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            Directory.CreateDirectory(Path.Combine(root, "data"));
            if (pci is null)
            {
                SelfTest.Skipped++;
                log.Add("[GPU] ③ SKIP 本机读不到 PCI 身份，真机厂商交叉校验未执行（不判 PASS；计入 skipped）");
            }
            else
            {
                var info = GTA6Box.Client.Core.HardwareDetect.Detect(root);
                var pciVendor = pci.Vendor ?? "";
                bool same = string.Equals(info.Vendor, pciVendor, StringComparison.OrdinalIgnoreCase);
                log.Add($"[GPU] ③ 真机交叉：客户端厂商={info.Vendor} / PCI={pciVendor} 一致={same} arch={info.Arch}"
                    + $" {(same ? "PASS" : "FAIL")}");
                if (!same) fails++;
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
        // ④ 改过名的卡必须被判为矛盾（老板那台就是 GTX 1050 Ti 的名字 + 5060 的 PCI）
        bool renamed = GTA6Box.Client.Core.GpuPci.NameConflictsWithArch(
                          "NVIDIA GeForce GTX 1050 Ti", GTA6Box.Client.Core.GpuArch.NvidiaBlackwell)
                       && !GTA6Box.Client.Core.GpuPci.NameConflictsWithArch(
                          "NVIDIA GeForce RTX 5070", GTA6Box.Client.Core.GpuArch.NvidiaBlackwell)
                       && GTA6Box.Client.Core.GpuPci.SupportsBuiltInMfg(GTA6Box.Client.Core.GpuArch.NvidiaBlackwell)
                       && !GTA6Box.Client.Core.GpuPci.SupportsBuiltInMfg(GTA6Box.Client.Core.GpuArch.NvidiaPascal);
        log.Add($"[GPU] ④ 改过名的卡判矛盾 -> 1050Ti名+Blackwell PCI=矛盾、5070名=不矛盾、"
            + $"MFG 只给 40/50 系={renamed} {(renamed ? "PASS" : "FAIL")}");
        if (!renamed) fails++;

        return fails;
    }
}
