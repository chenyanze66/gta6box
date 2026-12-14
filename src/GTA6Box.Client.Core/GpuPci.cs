using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace GTA6Box.Client.Core;

/// <summary>显卡架构（只用于判"能不能开多倍帧生成 / 给哪套预设"，不看卡名）。</summary>
public enum GpuArch
{
    Unknown = 0,
    NvidiaBlackwell,   // 50 系：内置 MFG
    NvidiaAda,         // 40 系：内置 MFG
    NvidiaAmpere,      // 30 系：要外挂 mfg\winmm.dll，且会顶掉 DLSS 超分
    NvidiaTuring,      // 20 / 16 系：同上
    NvidiaPascal,      // 10 系：无 Tensor Core，任何解锁器都无解
    NvidiaLegacy,      // 更老
    Amd,
    Intel,
}

/// <summary>
/// **显卡型号的唯一可信来源：PCI VendorID/DeviceID**。
///
/// 为什么必须这样：卡名会被改。本机实测就有一条
/// `name=NVIDIA GeForce GTX 1050 Ti` 而 `pci=pci\ven_10de&amp;dev_2f04`（50 系 Blackwell）、显存 12GB ——
/// 名字是假的，PCI 和显存是真的。老板那台 `dev_ec1cf0bc06` 也是改了名的 5060。
///
/// 所以：**卡名（DriverDesc / DisplayName）只许用于界面展示，一律不进任何判据**。
///
/// 取数两条路，都不看名字：
///   ① 注册表 Class 子键的 `MatchingDeviceId`（生产可用；沙箱/受限账户会 SecurityException）；
///   ② WMI `Win32_VideoController.PNPDeviceID`（就是 HardwareID，与本卡名字同一条记录，不跨卡错配）。
/// </summary>
public static class GpuPci
{
    private const string DisplayClassKey =
        @"SYSTEM\CurrentControlSet\Control\Video\{4d36e968-e325-11ce-bfc1-08002be10318}";

    public sealed record Info(string Vendor, int VenId, int DevId, string DeviceId, string DriverName, long MemBytes)
    {
        public GpuArch Arch => GpuPci.ArchOf(VenId, DevId);
        /// <summary>卡名里写着的世代与 PCI 判出来的不一致（典型：改了名的卡）。</summary>
        public bool NameMismatch => GpuPci.NameConflictsWithArch(DriverName, Arch);
    }

    /// <summary>进程内缓存：只读一次（多页/上报都要厂商，别反复起进程读）。</summary>
    private static Info? _cached;
    private static bool _loaded;
    /// <summary>诊断：读取过程与失败原因（ASCII）。</summary>
    public static string DebugTrace = "";

    public static Info? Read()
    {
        if (_loaded) return _cached;
        _loaded = true;
        _cached = ReadCore();
        return _cached;
    }

    /// <summary>测试用：清缓存并重读。</summary>
    public static void ResetCache() { _loaded = false; _cached = null; }

    private static Info? ReadCore()
    {
        var trace = new StringBuilder();

        // ① 注册表（生产环境可用；沙箱/受限账户会抛 SecurityException）
        try
        {
            var r = ReadFromRegistry(trace);
            if (r is not null) { DebugTrace = trace.Append(";src=registry").ToString(); return r; }
        }
        catch (Exception ex) { trace.Append(";reg_").Append(ex.GetType().Name); }

        // ② WMI PNPDeviceID（名字与 HardwareID 同一条记录，不会跨卡错配）
        try
        {
            var p = ReadFromPnp(trace);
            if (p is not null) { DebugTrace = trace.Append(";src=pnp").ToString(); return p; }
        }
        catch (Exception ex) { trace.Append(";pnp_").Append(ex.GetType().Name); }

        DebugTrace = trace.ToString();
        return null;
    }

    private static Info? ReadFromRegistry(StringBuilder trace)
    {
        using var cls = Registry.LocalMachine.OpenSubKey(DisplayClassKey);
        if (cls is null) { trace.Append(";cls=null"); return null; }
        var subs = cls.GetSubKeyNames();
        trace.Append(";subs=").Append(subs.Length);

        var list = new List<Info>();
        foreach (var sub in subs)
        {
            using var k = cls.OpenSubKey(sub);
            if (k is null) continue;
            var deviceId = (k.GetValue("MatchingDeviceId") as string ?? "").Trim();
            var (ven, dev) = ParseDeviceId(deviceId);
            if (ven == 0) continue;
            var name = (k.GetValue("DriverDesc") as string ?? "").Trim();
            var raw = k.GetValue("HardwareInformation.qwMemorySize");
            long bytes = raw switch
            {
                long l => l,
                int i => (uint)i,
                string s when long.TryParse(s, out var v) => v,
                _ => 0,
            };
            list.Add(new Info(VendorOf(ven), ven, dev, deviceId, name, bytes));
        }
        return Pick(list);
    }

    private static Info? ReadFromPnp(StringBuilder trace)
    {
        var script = "$ErrorActionPreference='SilentlyContinue';"
                   + "Get-CimInstance Win32_VideoController |"
                   + " Where-Object { $_.PNPDeviceID -like 'PCI\\VEN_*' } |"
                   + " ForEach-Object { $_.Name + '|' + $_.PNPDeviceID }";
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);

        using var p = Process.Start(psi);
        if (p is null) { trace.Append(";pnp=nostart"); return null; }
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(15000);

        var list = new List<Info>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var s = line.Trim().TrimEnd('\r');
            var bar = s.IndexOf('|');
            if (bar <= 0) continue;
            var name = s[..bar].Trim();
            var deviceId = s[(bar + 1)..].Trim();
            var (ven, dev) = ParseDeviceId(deviceId);
            if (ven == 0) continue;
            list.Add(new Info(VendorOf(ven), ven, dev, deviceId, name, 0));
        }
        trace.Append(";pnp_n=").Append(list.Count);
        return Pick(list);
    }

    /// <summary>挑独显：NVIDIA &gt; AMD &gt; Intel，核显/基础显示适配器扣分。</summary>
    private static Info? Pick(List<Info> list)
    {
        Info? best = null;
        var bestScore = int.MinValue;
        foreach (var i in list)
        {
            var score = i.VenId switch { 0x10DE => 30, 0x1002 => 20, 0x8086 => 10, _ => 0 };
            if (i.MemBytes >= 2L * 1024 * 1024 * 1024) score += 10;
            if (i.DriverName.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)) score -= 50;
            if (i.DriverName.Contains("Graphics", StringComparison.OrdinalIgnoreCase) &&
                !i.DriverName.Contains("RTX", StringComparison.OrdinalIgnoreCase) &&
                !i.DriverName.Contains("RX ", StringComparison.OrdinalIgnoreCase)) score -= 20;
            if (score <= bestScore) continue;
            bestScore = score;
            best = i;
        }
        return best;
    }

    public static string VendorOf(int venId) => venId switch
    {
        0x10DE => "nvidia",
        0x1002 => "amd",
        0x8086 => "intel",
        _ => "",
    };

    /// <summary>按 PCI DeviceID 判架构（看 DEV 高字节区间，覆盖 10/20/30/40/50 系）。</summary>
    public static GpuArch ArchOf(int venId, int devId)
    {
        if (venId == 0x1002) return GpuArch.Amd;
        if (venId == 0x8086) return GpuArch.Intel;
        if (venId != 0x10DE) return GpuArch.Unknown;

        var hi = (devId >> 8) & 0xFF;
        return hi switch
        {
            >= 0x2B and <= 0x2F => GpuArch.NvidiaBlackwell,   // 50 系
            >= 0x26 and <= 0x2A => GpuArch.NvidiaAda,         // 40 系
            >= 0x22 and <= 0x25 => GpuArch.NvidiaAmpere,      // 30 系
            >= 0x1E and <= 0x21 => GpuArch.NvidiaTuring,      // 20 / 16 系
            >= 0x1B and <= 0x1D => GpuArch.NvidiaPascal,      // 10 系
            _ => GpuArch.NvidiaLegacy,
        };
    }

    /// <summary>能不能开原生多倍帧生成（只有 40/50 系内置可用）。</summary>
    public static bool SupportsBuiltInMfg(GpuArch a) => a is GpuArch.NvidiaBlackwell or GpuArch.NvidiaAda;

    /// <summary>卡名里的型号世代，与 PCI 判出来的架构是否矛盾。</summary>
    public static bool NameConflictsWithArch(string driverName, GpuArch arch)
    {
        var hinted = ArchFromName(driverName);
        return hinted is not null && arch != GpuArch.Unknown && hinted != arch;
    }

    /// <summary>从卡名猜世代。**只用于矛盾检测，绝不用于判据**。</summary>
    public static GpuArch? ArchFromName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (name.Contains("RTX 50", StringComparison.OrdinalIgnoreCase)) return GpuArch.NvidiaBlackwell;
        if (name.Contains("RTX 40", StringComparison.OrdinalIgnoreCase)) return GpuArch.NvidiaAda;
        if (name.Contains("RTX 30", StringComparison.OrdinalIgnoreCase)) return GpuArch.NvidiaAmpere;
        if (name.Contains("RTX 20", StringComparison.OrdinalIgnoreCase)) return GpuArch.NvidiaTuring;
        if (name.Contains("GTX 16", StringComparison.OrdinalIgnoreCase)) return GpuArch.NvidiaTuring;
        if (name.Contains("GTX 10", StringComparison.OrdinalIgnoreCase)) return GpuArch.NvidiaPascal;
        if (name.Contains("RX ", StringComparison.OrdinalIgnoreCase)) return GpuArch.Amd;
        return null;
    }

    private static (int ven, int dev) ParseDeviceId(string deviceId)
    {
        // 形如 pci\ven_10de&dev_2f04 或 PCI\VEN_10DE&DEV_2D04&SUBSYS_...&REV_A1
        try
        {
            var s = (deviceId ?? "").ToLowerInvariant();
            var vi = s.IndexOf("ven_", StringComparison.Ordinal);
            var di = s.IndexOf("dev_", StringComparison.Ordinal);
            if (vi < 0 || di < 0) return (0, 0);
            return (Convert.ToInt32(s.Substring(vi + 4, 4), 16),
                    Convert.ToInt32(s.Substring(di + 4, 4), 16));
        }
        catch { return (0, 0); }
    }

    /// <summary>矛盾留痕（ASCII，一行）。</summary>
    public static string MismatchLine(Info info) =>
        "gpu_name_mismatch name=" + info.DriverName + " pci=" + info.DeviceId
        + " ven=0x" + info.VenId.ToString("X4") + " dev=0x" + info.DevId.ToString("X4")
        + " arch=" + info.Arch;
}
