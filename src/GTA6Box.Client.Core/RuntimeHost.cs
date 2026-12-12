using System.Diagnostics;
using GTA6Box.Runtime;

namespace GTA6Box.Client.Core;

/// <summary>
/// 外壳与内部启动器之间的唯一通道。
/// UI 只跟这里打交道；换 larp / darner 时改配置即可，不用动界面代码。
/// </summary>
public sealed class RuntimeHost
{
    private readonly string _installRoot;
    private IGameRuntime _runtime;
    private string _gameDir = "";

    public RuntimeHost(string installRoot)
    {
        _installRoot = installRoot;
        _runtime = RuntimeRegistry.Available[0];
    }

    public IGameRuntime Runtime => _runtime;
    public string InstallRoot => _installRoot;
    public string GameDir => _gameDir;

    public IReadOnlyList<IGameRuntime> All => RuntimeRegistry.Available;

    /// <summary>切换内部启动器（写进配置，下次仍用它）。</summary>
    public void Use(string runtimeId)
    {
        var r = RuntimeRegistry.ById(runtimeId);
        if (r is null) return;
        _runtime = r;
        GameLauncher.GameProcessNames = r.ProcessNames;
    }

    /// <summary>按目录自动选一个能用的启动器。</summary>
    public RuntimeProbe Attach(string gameDir)
    {
        _gameDir = gameDir ?? "";
        _runtime = RuntimeRegistry.Resolve(_runtime.Id, _gameDir, _installRoot);
        GameLauncher.GameProcessNames = _runtime.ProcessNames;
        return _runtime.Probe(_gameDir, _installRoot);
    }

    public RuntimeProbe Probe() => _runtime.Probe(_gameDir, _installRoot);

    /// <summary>启动游戏。参数由外壳决定，具体怎么落地交给启动器。</summary>
    public Process? Launch(LaunchOptions options)
    {
        var probe = Probe();
        if (!probe.Usable) throw new InvalidOperationException(probe.Message);
        var plan = _runtime.BuildLaunch(_gameDir, _installRoot, options);
        var psi = new ProcessStartInfo(plan.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = plan.WorkingDirectory,
        };
        foreach (var a in plan.Arguments) psi.ArgumentList.Add(a);
        return Process.Start(psi);
    }

    public IReadOnlyDictionary<string, string> ReadSettings() => _runtime.ReadSettings(_installRoot, _gameDir);

    public void WriteSettings(IReadOnlyDictionary<string, string> values, bool overwrite = false)
        => _runtime.WriteSettings(_installRoot, _gameDir, values, overwrite);

    public string? CacheDir => _runtime.CacheDir(_installRoot);
    public string? LogsDir => _runtime.LogsDir(_installRoot);
    public FrameSample? LatestFrame => _runtime.ReadLatestFrame(_installRoot);
    public IReadOnlyList<Diagnosis> Diagnose() => _runtime.Diagnose(_installRoot);

    /// <summary>呈现帧 = 原生帧 × 帧生成倍数。</summary>
    public static double PresentedFps(FrameSample sample, int multiplier)
        => sample.NativeFps * Math.Max(1, multiplier);
}
