using System.Runtime.InteropServices;
using System.Text;

namespace GTA6Box.Client.Core;

/// <summary>硬件识别：显卡型号、显存、分辨率、刷新率（只用系统 API + 一次 WMI 查询并缓存）。</summary>
public static class HardwareDetect
{
    public sealed record Info(string Gpu, int VramMb, int Width, int Height, int RefreshHz,
        string Cpu = "", int Cores = 0, int RamMb = 0)
    {
        public string Vendor =>
            Gpu.Contains("nvidia", StringComparison.OrdinalIgnoreCase) ||
            Gpu.Contains("geforce", StringComparison.OrdinalIgnoreCase) ||
            Gpu.Contains("rtx", StringComparison.OrdinalIgnoreCase) ||
            Gpu.Contains("gtx", StringComparison.OrdinalIgnoreCase) ? "nvidia"
            : Gpu.Contains("amd", StringComparison.OrdinalIgnoreCase) ||
              Gpu.Contains("radeon", StringComparison.OrdinalIgnoreCase) ? "amd"
            : Gpu.Contains("intel", StringComparison.OrdinalIgnoreCase) ||
              Gpu.Contains("arc", StringComparison.OrdinalIgnoreCase) ? "intel"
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
        try
        {
            if (File.Exists(cache))
            {
                var parts = File.ReadAllText(cache).Trim().Split('|');
                if (parts.Length == 2 && int.TryParse(parts[1], out var vm))
                    return (parts[0], vm);
            }
        }
        catch { }

        try
        {
            var script = @"$ErrorActionPreference='SilentlyContinue';
$gpus = @(Get-CimInstance Win32_VideoController | Where-Object { $_.Name -and $_.Name -notmatch 'Microsoft Basic' } | Select-Object -ExpandProperty Name);
$mem = @(Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\*' |
    Where-Object { $_.DriverDesc } |
    ForEach-Object { [pscustomobject]@{ Name = $_.DriverDesc; Bytes = [int64]$_.'HardwareInformation.qwMemorySize' } });
$best = $null; $bestScore = -1;
foreach ($g in $gpus) {
    $score = 0;
    if ($g -match 'RTX|GTX|GeForce|Radeon RX|Arc') { $score += 10 }
    if ($g -match 'NVIDIA|AMD|Intel Arc') { $score += 5 }
    if ($g -match 'Radeon\(TM\) Graphics|UHD|Iris|Vega') { $score -= 10 }
    $bytes = ($mem | Measure-Object -Property Bytes -Maximum).Maximum;
    if (-not $bytes) { $bytes = 0 }
    if ($score -gt $bestScore) { $bestScore = $score; $best = [pscustomobject]@{ Name = $g; Bytes = $bytes } }
}
if (-not $best) { '' } else { ($best.Name + '|' + [int64]($best.Bytes / 1MB)) }";
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(script);
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return (GpuName(), 0);
            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(10000);
            if (text.Contains('|'))
            {
                var parts = text.Split('|');
                var name = parts[0].Trim();
                int.TryParse(parts[1].Trim(), out var mb);
                if (name.Length > 0)
                {
                    try { Directory.CreateDirectory(Path.GetDirectoryName(cache)!); File.WriteAllText(cache, name + "|" + mb); } catch { }
                    return (name, mb);
                }
            }
        }
        catch { }
        return (GpuName(), 0);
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
                var mb = (int)(bytes / 1024 / 1024);
                try { File.WriteAllText(cache, mb.ToString()); } catch { }
                return mb;
            }
        }
        catch { }
        return 0;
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
