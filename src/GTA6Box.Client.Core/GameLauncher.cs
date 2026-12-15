using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace GTA6Box.Client.Core;

public static class GameLauncher
{
    public static ProcessStartInfo BuildStart(string payloadRoot, string exePath, string scriptName,
        bool seriesS, int frameGenX)
    {
        var script = Path.Combine(payloadRoot, scriptName);
        if (!File.Exists(script))
            throw new FileNotFoundException("payload 里没有启动脚本: " + script);

        var args = new List<string>
        {
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
            "-Exe", exePath,
        };
        if (scriptName.EndsWith("play-nvidia.ps1", StringComparison.OrdinalIgnoreCase))
        {
            if (seriesS) args.Add("-SeriesS");
            args.AddRange(new[] { "-Dlss", "quality", "-FrameGen", "-FrameGenX", frameGenX.ToString() });
        }

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = payloadRoot,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>运行时的进程名，由 payload 的 runtime.json 注入；读不到时两套都认。</summary>
    public static string[] GameProcessNames { get; set; } = { "vodka", "larp", "darner" };

    private static Process[] GameProcesses()
    {
        var list = new List<Process>();
        foreach (var n in GameProcessNames)
        {
            try { list.AddRange(Process.GetProcessesByName(n)); } catch { }
        }
        return list.ToArray();
    }

    public static bool IsRunning()
    {
        // 自动化测试用：GTA6BOX_FAKE_GAME_RUNNING=1 时视为游戏在运行
        if (Environment.GetEnvironmentVariable("GTA6BOX_FAKE_GAME_RUNNING") == "1") return true;
        try { return GameProcesses().Length > 0; }
        catch { return false; }
    }

    /// <summary>发 WM_CLOSE 让游戏自己存盘退出，超时才强杀。</summary>
    public static bool CloseGame(TimeSpan timeout)
    {
        var procs = GameProcesses();
        if (procs.Length == 0) return true;

        var sent = 0;
        foreach (var p in procs) sent += CloseWindowsOf((uint)p.Id);

        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (GameProcesses().Length == 0) return true;
            Thread.Sleep(500);
        }
        foreach (var p in GameProcesses()) p.Kill();
        return false;
    }

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    private static int CloseWindowsOf(uint target)
    {
        var count = 0;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid != target || !IsWindowVisible(h)) return true;
            var sb = new StringBuilder(256);
            GetWindowText(h, sb, 256);
            if (sb.Length > 0)
            {
                PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);
                count++;
            }
            return true;
        }, IntPtr.Zero);
        return count;
    }
}
