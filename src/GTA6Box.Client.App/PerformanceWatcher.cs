using System.Diagnostics;
using System.Text.RegularExpressions;

namespace GTA6Box.Client.App;

/// <summary>
/// 帧数自检：读 play.log 尾部的 larp 帧统计，算呈现帧（原生 × 帧生成倍数），
/// 连续 30 秒低于 60 就提示一次。只读文件尾部 1 KB，开销可忽略。
/// </summary>
public sealed class PerformanceWatcher : IDisposable
{
    private readonly string _root;
    private readonly Action<string> _notify;
    private readonly System.Windows.Forms.Timer _timer;
    private int _lowStreak;
    private DateTime _lastNotify = DateTime.MinValue;
    private static readonly Regex FpsRx = new(@"([d.]+)s*fps,s*([d.]+)s*ms/frame", RegexOptions.Compiled);

    public PerformanceWatcher(string root, Action<string> notify)
    {
        _root = root;
        _notify = notify;
        _timer = new System.Windows.Forms.Timer { Interval = 10_000 };
        _timer.Tick += (_, _) => Check();
        _timer.Start();
    }

    private void Check()
    {
        try
        {
            if (Process.GetProcessesByName("larp").Length == 0) { _lowStreak = 0; return; }

            var current = File.Exists(Path.Combine(_root, "current.txt"))
                ? File.ReadAllText(Path.Combine(_root, "current.txt")).Trim()
                : "";
            if (current.Length == 0) return;

            var log = Path.Combine(_root, "versions", current, "logs", "play.log");
            if (!File.Exists(log)) return;

            var tail = ReadTail(log, 1024);
            if (tail.Length == 0) return;

            double fps = 0;
            foreach (Match m in FpsRx.Matches(tail))
                if (double.TryParse(m.Groups[1].Value, out var v)) fps = v;   // 取最后一个
            if (fps <= 0) return;

            var mult = FrameGenMultiplier(current);
            var presented = fps * mult;

            if (presented < 60)
            {
                _lowStreak++;
                if (_lowStreak >= 3 && (DateTime.Now - _lastNotify).TotalMinutes >= 10)
                {
                    _lastNotify = DateTime.Now;
                    _lowStreak = 0;
                    _notify("当前只有 " + presented.ToString("F0") + " 帧（原生 " + fps.ToString("F0")
                        + " × " + mult + "）。想更顺可以按 F10 把超分模式降一档，或把物体细节距离调到 0.35。");
                }
            }
            else
            {
                _lowStreak = 0;
            }
        }
        catch { }
    }

    /// <summary>从 settings.ini 的 frame_generation 读倍数；off/未设置按 1。</summary>
    private int FrameGenMultiplier(string version)
    {
        try
        {
            var ini = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GTA6Box", "data", "game", "7952987A", "settings.ini");
            if (!File.Exists(ini)) return 1;
            foreach (var line in File.ReadLines(ini))
            {
                var t = line.Trim();
                if (!t.StartsWith("frame_generation", StringComparison.OrdinalIgnoreCase)) continue;
                var v = t.Split('=', 2).Last().Trim().ToLowerInvariant();
                return v switch { "2x" => 2, "3x" => 3, "4x" => 4, _ => 1 };
            }
        }
        catch { }
        return 1;
    }

    private static string ReadTail(string path, int bytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var len = (int)Math.Min(bytes, fs.Length);
        if (len <= 0) return "";
        fs.Seek(-len, SeekOrigin.End);
        var buf = new byte[len];
        var read = fs.Read(buf, 0, len);
        return System.Text.Encoding.UTF8.GetString(buf, 0, read);
    }

    public void Dispose() { _timer.Stop(); _timer.Dispose(); }
}
