using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GTA6Box.Client.Core;

/// <summary>
/// 显存占用。NVIDIA 走 nvidia-smi（最准），其他厂商回退到 PDH 的 GPU 计数器。
/// 都读不到时返回 null，界面上显示短横线而不是 0。
/// </summary>
public static class VramInfo
{
    private static DateTime _last = DateTime.MinValue;
    private static (double used, double total)? _cache;

    public static (double used, double total)? ReadUsed()
    {
        if ((DateTime.Now - _last).TotalSeconds < 2) return _cache;
        _last = DateTime.Now;
        _cache = TryNvidia() ?? TryPdh();
        return _cache;
    }

    private static (double, double)? TryNvidia()
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi",
                "--query-gpu=memory.used,memory.total --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var text = p.StandardOutput.ReadLine();
            p.WaitForExit(2000);
            if (string.IsNullOrWhiteSpace(text)) return null;
            var parts = text.Split(',');
            if (parts.Length < 2) return null;
            if (!double.TryParse(parts[0].Trim(), out var usedMb)) return null;
            if (!double.TryParse(parts[1].Trim(), out var totalMb)) return null;
            return (usedMb / 1024.0, totalMb / 1024.0);
        }
        catch { return null; }
    }

    private static (double, double)? TryPdh()
    {
        IntPtr q = IntPtr.Zero, c = IntPtr.Zero;
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out q) != 0) return null;
            if (PdhAddEnglishCounter(q, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out c) != 0) return null;
            PdhCollectQueryData(q);
            Thread.Sleep(120);
            PdhCollectQueryData(q);
            if (PdhGetFormattedCounterValue(c, 0x00000200, IntPtr.Zero, out var v) != 0) return null;
            var usedGb = v.doubleValue / 1024 / 1024 / 1024;
            // HardwareDetect.Load 需要安装根目录（传 null 会在 Path.Combine 抛异常被 catch 吞掉）；
            // 这里拿不到 root，总量返回 0，由 VramProfile.Resolve 按“显存未识别”走 6144MB 保守档。
            return (usedGb, 0);
        }
        catch { return null; }
        finally { if (q != IntPtr.Zero) PdhCloseQuery(q); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_DOUBLE { public uint CStatus; public double doubleValue; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out PDH_FMT_COUNTERVALUE_DOUBLE value);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
