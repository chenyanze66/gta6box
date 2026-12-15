using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>启动状态。</summary>
public enum LaunchState { Idle, Starting, Running, Exited, Failed }

/// <summary>
/// 「启动游戏」的真正执行器：调当前版本目录下的 play.ps1（它内部再拉起 bin\larp.exe 并等它退出）。
/// 启动方式：powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File play.ps1 -Exe game_scarlett_master.exe
///   ・-NoProfile   不加载用户 profile（有人 profile 里写 Set-ExecutionPolicy 会拖慢或直接报错）
///   ・-NonInteractive 脚本若意外等输入就立刻失败，不会挂住界面
///   ・-ExecutionPolicy Bypass 只对这一次进程生效，不改系统策略——这就是"脚本被策略拦"的正解
///   ・-WindowStyle Hidden + UseShellExecute=false + CreateNoWindow 三件套：不弹黑框
/// 输出重定向到 logs\launch-&lt;时间&gt;.log，界面只拿最后一行摘要。
/// </summary>
public sealed class LaunchRunner
{
    public LaunchState State { get; private set; } = LaunchState.Idle;
    public string Message { get; private set; } = "";
    public string? LogPath { get; private set; }
    public int? ExitCode { get; private set; }

    /// <summary>状态或摘要变化（订阅方刷新按钮与文字）。</summary>
    public event Action? Changed;

    /// <summary>授权闸（由界面注入）：返回 false 就不启动。执行器自己不认识激活，保持可测。</summary>
    public Func<bool>? Gate { get; set; }

    /// <summary>闸拦住时那句人话。</summary>
    public string? GateMessage { get; set; }

    private Process? _shell;
    private DispatcherTimer? _poll;
    private DateTime _startedAt;
    private StreamWriter? _log;
    private string _lastLine = "";
    private string _root = "";
    private string _vramPeak = "";
    private string _tier = "";

    public bool Busy => State is LaunchState.Starting or LaunchState.Running;

    /// <summary>有没有运行环境进程在跑（VODKA 进程名 vodka；过渡期也认旧 Larp 的 larp）。</summary>
    public static bool LarpRunning()
    {
        try
        {
            return Process.GetProcessesByName("vodka").Length > 0
                || Process.GetProcessesByName("larp").Length > 0;
        }
        catch { return false; }
    }

    /// <summary>点「启动游戏」走这里。所有失败分支都给一句该怎么做，不吐异常信息。</summary>
    public void Start(string root, string? gameDir)
    {
        if (Busy) return;
        _root = root;

        // 兜底闸：授权不通过一律不启动。这里只失败返回、不弹窗——
        // 弹窗归界面层（非模态浮层），执行器保持可测。
        if (Gate is not null && !Gate())
        {
            Set(LaunchState.Failed, GateMessage ?? "还没有激活，无法启动");
            return;
        }

        try
        {
            var s = UiSnapshot.Load(root);
            _vramPeak = s.VramText;
            _tier = s.Tier;
        }
        catch { }

        if (LarpRunning())
        {
            // 已有游戏进程时没有本实例的 _poll 负责收尾，不能进入 Busy/Running，否则之后一直起不来
            Message = "游戏已经在运行，不用再起一份";
            Changed?.Invoke();
            return;
        }

        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            Set(LaunchState.Failed, "还没有选游戏目录，先去「资源」页选一次");
            return;
        }

        var exe = Path.Combine(gameDir, "game_scarlett_master.exe");
        if (!File.Exists(exe))
        {
            Set(LaunchState.Failed, "游戏目录里没有游戏主程序，可能选到了上一级");
            return;
        }

        var installRoot = RuntimeSetup.InstallRoot(root);
        var script = Path.Combine(installRoot, "play.ps1");
        var runtimeExe = Path.Combine(installRoot, "bin", "vodka.exe");
        if (!File.Exists(runtimeExe)) runtimeExe = Path.Combine(installRoot, "bin", "larp.exe");   // 兼容过渡期的旧版本目录
        if (!File.Exists(script) || !File.Exists(runtimeExe))
        {
            Set(LaunchState.Failed, "启动器组件不完整，重新安装可修复");
            return;
        }

        // 日志：每次启动一份，便于对照
        try
        {
            var logsDir = Path.Combine(root, "logs");
            Directory.CreateDirectory(logsDir);
            LogPath = Path.Combine(logsDir, "launch-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
            _log = new StreamWriter(new FileStream(LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            { AutoFlush = true };
            _log.WriteLine($"[{DateTime.Now:HH:mm:ss}] play.ps1    = {script}");
            _log.WriteLine($"[{DateTime.Now:HH:mm:ss}] game exe    = {exe}");
        }
        catch { _log = null; LogPath = null; }

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = installRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("-Exe");
        psi.ArgumentList.Add(exe);

        try
        {
            _shell = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _shell.OutputDataReceived += (_, e) => Append(e.Data);
            _shell.ErrorDataReceived += (_, e) => Append(e.Data);
            _shell.Start();
            _shell.BeginOutputReadLine();
            _shell.BeginErrorReadLine();
        }
        catch
        {
            _log?.WriteLine($"[{DateTime.Now:HH:mm:ss}] 起 powershell 失败");
            Set(LaunchState.Failed, "启动失败：系统拒绝执行启动脚本，检查安全软件后再试");
            return;
        }

        _startedAt = DateTime.Now;
        ExitCode = null;
        Set(LaunchState.Starting, "正在启动游戏…");

        _poll?.Stop();
        _poll = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        _poll.Tick += (_, _) => Poll();
        _poll.Start();
    }

    private void Poll()
    {
        if (LarpRunning() && State != LaunchState.Running)
        {
            Set(LaunchState.Running, "游戏运行中");
            return;
        }

        if (State == LaunchState.Starting && LarpRunning()) return;

        if (_shell is not null && _shell.HasExited)
        {
            ExitCode = _shell.ExitCode;
            _poll?.Stop();
            _poll = null;
            var span = (int)(DateTime.Now - _startedAt).TotalSeconds;
            if (ExitCode == 0)
            {
                // 30 秒内就退出：不是正常玩一局，按异常退出记，别当正常记录
                bool abnormal = span < 30;
                Set(LaunchState.Exited, abnormal
                    ? "游戏已退出（启动后很快就退了，如果没看到画面，看日志最后一行）"
                    : "游戏已退出");
                RecordSession(span, abnormal ? "很快退出" : "");
            }
            else
            {
                Set(LaunchState.Failed, "启动失败：启动器返回 " + ExitCode + "，具体原因看日志最后一行");
                RecordSession(span, "异常退出（返回 " + ExitCode + "）");
                // 自动取证上报：退出码 + play.log 尾部 200 行 + 关键环境（MFG 实际值/组件版本/驱动/显存档位）
                LaunchFailReport.Send(_root, ExitCode.Value, "launcher_return");
            }
            return;
        }

        if (State == LaunchState.Starting && (DateTime.Now - _startedAt).TotalSeconds > 30)
            Set(LaunchState.Starting, "还在启动，稍等一下…");
    }

    /// <summary>读一行输出：写日志，记最后一行当界面摘要。</summary>
    /// <summary>会话落盘：游戏退出时记一条（没有帧采样就标「采样不足」，不编数）。</summary>
    private void RecordSession(int seconds, string note)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_root)) return;
            SessionRecorder.Record(_root, seconds, 0, 0, _vramPeak, _tier, note);
        }
        catch { }
    }

    private void Append(string? line)
    {
        if (line is null) return;
        try { _log?.WriteLine(line); } catch { }
        if (!string.IsNullOrWhiteSpace(line))
        {
            _lastLine = line.Trim();
            if (State == LaunchState.Starting) Message = "正在启动… " + Clip(_lastLine);
            Changed?.Invoke();
        }
    }

    private static string Clip(string s) => s.Length > 42 ? s.Substring(0, 42) + "…" : s;

    private void Set(LaunchState state, string message)
    {
        State = state;
        Message = message;
        if (state is LaunchState.Exited or LaunchState.Failed)
        {
            _poll?.Stop();
            _poll = null;
            try { _log?.WriteLine($"[{DateTime.Now:HH:mm:ss}] 结束：{state} {message}"); _log?.Dispose(); } catch { }
            _log = null;
        }
        Changed?.Invoke();
    }

    /// <summary>窗口关闭时收尾（不杀游戏，只停轮询、关日志）。</summary>
    public void Detach()
    {
        _poll?.Stop();
        _poll = null;
        try { _log?.Dispose(); } catch { }
        _log = null;
    }
}
