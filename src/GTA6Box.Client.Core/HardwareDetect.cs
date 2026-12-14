using System.Runtime.InteropServices;
using System.Text;

namespace GTA6Box.Client.Core;

/// <summary>硬件识别：显卡型号、显存、分辨率、刷新率（只用系统 API + 一次 WMI 查询并缓存）。</summary>
public static class HardwareDetect
{
    public sealed record Info(string Gpu, int VramMb, int Width, int Height, int RefreshHz,
        string Cpu = "", int Cores = 0, int RamMb = 0)
    {
        /// <summary>
        /// 厂商：**只认 PCI VendorID**。卡名可能被改过——本机实读就有一条
        /// `name=NVIDIA GeForce GTX 1050 Ti` 而 `pci=ven_10de&amp;dev_2f04`（50 系 Blackwell），
        /// 按名字判会把 50 系当成 10 系（MFG、预设、variant 全错）。
        /// </summary>
        public string Vendor
        {
            get
            {
                var pci = GpuPci.Read();
                if (pci is not null && pci.Vendor.Length > 0) return pci.Vendor;
                return VendorFromName(Gpu);   // 只有读不到 PCI 时才退回名字（兜底，不是判据）
            }
        }

        /// <summary>架构：PCI 优先；读不到才用名字猜（同样只是兜底）。</summary>
        public GpuArch Arch => GpuPci.Read()?.Arch ?? GpuPci.ArchFromName(Gpu) ?? GpuArch.Unknown;

        private static string VendorFromName(string gpu) =>
            gpu.Contains("nvidia", StringComparison.OrdinalIgnoreCase) ||
            gpu.Contains("geforce", StringComparison.OrdinalIgnoreCase) ||
            gpu.Contains("rtx", StringComparison.OrdinalIgnoreCase) ||
            gpu.Contains("gtx", StringComparison.OrdinalIgnoreCase) ? "nvidia"
            : gpu.Contains("amd", StringComparison.OrdinalIgnoreCase) ||
              gpu.Contains("radeon", StringComparison.OrdinalIgnoreCase) ? "amd"
            : gpu.Contains("intel", StringComparison.OrdinalIgnoreCase) ||
              gpu.Contains("arc", StringComparison.OrdinalIgnoreCase) ? "intel"
            : "unknown";

        /// <summary>CPU + 内存一行，给上报和日志用。</summary>
        public string Host()
        {
            var cpu = Cpu.Length == 0 ? "unknown" : Cpu;
            var cores = Cores > 0 ? " / " + Cores + " 核" : "";
            var ram = RamMb > 0 ? " / " + (RamMb / 1024.0).ToString("F0") + " GB" : "";
            return cpu + cores + ram;
        }

        public string Describe()
            => Gpu + " · " + (VramMb > 0 ? VramMb + "MB 显存 · " : "") + Width + "x" + Height + "@" + RefreshHz + "Hz";
    }

    public static Info Detect(string root)
    {
        var cache = Path.Combine(root, "data", "hardware.json");
        var (gpu, vram) = QueryGpu(root);
        var (w, h, hz) = Screen();
        var (cpu, cores) = QueryCpu();
        var ramMb = (int)(MemoryInfo.TotalPhysical / 1048576);
        var info = new Info(gpu, vram, w, h, hz, cpu, cores, ramMb);
        // 卡名与 PCI 判出来的架构矛盾 → 留一条 ASCII 痕（老板那台就是改了名的 5060，
        // 本机也有一条：name 写 GTX 1050 Ti，PCI 是 ven_10de&dev_2f04 = 50 系）。
        try
        {
            var pci = GpuPci.Read();
            if (pci is not null && pci.NameMismatch) ClientLog.Append(root, GpuPci.MismatchLine(pci));
        }
        catch { }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            File.WriteAllText(cache, System.Text.Json.JsonSerializer.Serialize(info));
        }
        catch { }
        return info;
    }

    public static Info? Load(string root)
    {
        try
        {
            var cache = Path.Combine(root, "data", "hardware.json");
            if (!File.Exists(cache)) return null;
            return System.Text.Json.JsonSerializer.Deserialize<Info>(File.ReadAllText(cache));
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint devNum, ref DISPLAY_DEVICE info, uint flags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

    private static string GpuName()
    {
        for (uint i = 0; i < 8; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
            var name = (dd.DeviceString ?? "").Trim();
            if (name.Length == 0) continue;
            if (name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Contains("Remote", StringComparison.OrdinalIgnoreCase)) continue;
            return name;
        }
        return "未知显卡";
    }

    private static (int w, int h, int hz) Screen()
    {
        var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        if (EnumDisplaySettings(null, -1, ref dm))
            return (dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency > 0 ? dm.dmDisplayFrequency : 60);
        return (1920, 1080, 60);
    }

    /// <summary>用 WMI 拿显卡名、用注册表 qwMemorySize 拿真实显存（一次性，结果缓存）。</summary>
    private static (string name, int vramMb) QueryGpu(string root)
    {
        var cache = Path.Combine(root, "data", "gpu.txt");
        var liveName = GpuName();

        // 缓存带版本：v2|name|mb。老格式（name|mb）一律不认——之前那版把"全机最大显存"配到卡名上，
        // 已经把手里的 4GB 卡写成了 8151MB（判成 8GB 档 → 1080p → 显存爆 → DXGI_ERROR_DEVICE_REMOVED）。
        try
        {
            if (File.Exists(cache))
            {
                var parts = File.ReadAllText(cache).Trim().Split('|');
                if (parts.Length == 3 && parts[0] == "v2" && int.TryParse(parts[2], out var vm)
                    && vm >= 512 && vm <= 65536)
                    return (parts[1], vm);
            }
        }
        catch { }

        // ① nvidia-smi 优先：报的是真实独显显存，唯一可信来源
        var smi = NvidiaSmiTotalMb();
        if (smi > 0) { SaveGpuCache(cache, liveName, smi); return (liveName, smi); }

        // ② 注册表：**按名字匹配**取这张卡自己的 qwMemorySize。
        //    老脚本是 foreach 每张卡都取"全机最大值"，名字与容量根本不是一对（本机实读：
        //    GTX 1050 Ti => 12820938752，12GB 的值挂在 1050 Ti 名下）。
        var reg = RegistryVramMb(liveName);
        if (reg > 0) { SaveGpuCache(cache, liveName, reg); return (liveName, reg); }

        // ③ AdapterRAM 兜底：32 位字段，4GB 及以上溢出（4294967295 / 4095MB），此时按"读不出来"处理
        var legacy = VramMbLegacy(root);
        if (legacy > 0) { SaveGpuCache(cache, liveName, legacy); return (liveName, legacy); }

        return (liveName, 0);   // 读不出来 → 由 VramProfile.Resolve 走保守档，不猜
    }

    private static void SaveGpuCache(string cache, string name, int mb)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            File.WriteAllText(cache, "v2|" + name + "|" + mb);
        }
        catch { }
    }

    /// <summary>nvidia-smi 报的显存总量（MB）。没有 nvidia-smi / 非 N 卡返回 0。</summary>
    private static int NvidiaSmiTotalMb()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("nvidia-smi")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            psi.ArgumentList.Add("--query-gpu=memory.total");
            psi.ArgumentList.Add("--format=csv,noheader,nounits");
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return 0;
            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(4000);
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var s = line.Trim().TrimEnd('\r');
                if (int.TryParse(s, out var mb) && mb >= 512 && mb <= 65536) return mb;
            }
        }
        catch { }
        return 0;
    }

    /// <summary>注册表里**与这张卡同名**的 qwMemorySize（MB）。名字对不上的一律不取。</summary>
    private static int RegistryVramMb(string gpuName)
    {
        try
        {
            using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls is null) return 0;

            long best = 0;
            foreach (var sub in cls.GetSubKeyNames())
            {
                using var k = cls.OpenSubKey(sub);
                var desc = k?.GetValue("DriverDesc") as string ?? "";
                if (desc.Length == 0 || !SameGpu(desc, gpuName)) continue;

                var raw = k!.GetValue("HardwareInformation.qwMemorySize");
                long bytes = raw switch
                {
                    long l => l,
                    int i => (uint)i,
                    string s when long.TryParse(s, out var v) => v,
                    _ => 0,
                };
                if (bytes > best) best = bytes;
            }
            var mb = (int)(best / 1024 / 1024);
            // 值域校验：残留驱动项 / 虚拟显示器会给出离谱值
            return mb >= 512 && mb <= 65536 ? mb : 0;
        }
        catch { return 0; }
    }

    /// <summary>两张卡是不是同一张：去标点与大小写后互相包含。</summary>
    private static bool SameGpu(string a, string b)
    {
        static string Norm(string s)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }
        var x = Norm(a);
        var y = Norm(b);
        return x.Length > 4 && y.Length > 4 && (x.Contains(y) || y.Contains(x));
    }

    private static int VramMbLegacy(string root)
    {
        var cache = Path.Combine(root, "data", "vram.txt");
        try
        {
            if (File.Exists(cache) && int.TryParse(File.ReadAllText(cache).Trim(), out var cached)) return cached;
        }
        catch { }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in new[]
                     {
                         "-NoProfile", "-Command",
                         "Get-CimInstance Win32_VideoController | Where-Object { $_.AdapterRAM -gt 0 } | " +
                         "Sort-Object AdapterRAM -Descending | Select-Object -First 1 -ExpandProperty AdapterRAM",
                     })
            {
                psi.ArgumentList.Add(a);
            }
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return 0;
            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(8000);
            if (long.TryParse(text, out var bytes) && bytes > 0)
            {
                if (!AdapterRamUsable(bytes)) return 0;
                var mb = (int)(bytes / 1024 / 1024);
                try { File.WriteAllText(cache, mb.ToString()); } catch { }
                return mb;
            }
        }
        catch { }
        return 0;
    }

    /// <summary>
    /// `AdapterRAM` 读出来的值是否可信。它是 **32 位有符号**字段：4GB 及以上会溢出成
    /// `4294967295`（≈4095MB），而 4GB 的真值也落在同一区间、无法区分——两种情况都判不可信，
    /// 交给上层走保守档，绝不拿它当"8GB 卡"去给 1080p 预设。
    /// </summary>
    public static bool AdapterRamUsable(long bytes)
    {
        var mb = bytes / 1024 / 1024;
        if (mb >= 4000 && mb <= 4300) return false;
        return mb >= 512 && mb <= 65536;
    }

    private static (string Name, int Cores) QueryCpu()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var name = (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "";
            return (name, Environment.ProcessorCount);
        }
        catch { return ("", Environment.ProcessorCount); }
    }
}
