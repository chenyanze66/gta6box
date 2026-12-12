namespace GTA6Box.Runtime;

/// <summary>
/// 内部启动器的抽象。外壳只通过这个接口工作，换 larp / darner / 其他都不需要改 UI。
/// </summary>
public interface IGameRuntime
{
    /// <summary>稳定标识，写进配置，比如 "larp"、"darner"。</summary>
    string Id { get; }

    /// <summary>界面上显示的名字。</summary>
    string DisplayName { get; }

    /// <summary>游戏进程名（用于判断是否在运行、结束进程）。</summary>
    string[] ProcessNames { get; }

    /// <summary>
    /// 这个启动器能不能用在这个游戏目录上。
    /// 返回不可用时，Reason 必须是一句用户能懂的话。
    /// </summary>
    RuntimeProbe Probe(string gameDir, string installRoot);

    /// <summary>构造启动进程。参数由外壳的 Profile 决定，不在这里硬编码。</summary>
    LaunchPlan BuildLaunch(string gameDir, string installRoot, LaunchOptions options);

    /// <summary>读取当前生效的画质参数（从启动器自己的配置文件里）。</summary>
    IReadOnlyDictionary<string, string> ReadSettings(string installRoot, string gameDir);

    /// <summary>写入画质参数，只改给出的键。</summary>
    void WriteSettings(string installRoot, string gameDir, IReadOnlyDictionary<string, string> values, bool overwrite);

    /// <summary>着色器缓存目录（可能不存在）。</summary>
    string? CacheDir(string installRoot);

    /// <summary>运行日志目录。</summary>
    string? LogsDir(string installRoot);

    /// <summary>从日志里提取最近一次帧统计，失败返回 null。</summary>
    FrameSample? ReadLatestFrame(string installRoot);

    /// <summary>把崩溃日志归到可执行的几类结论上。</summary>
    IReadOnlyList<Diagnosis> Diagnose(string installRoot);
}

public sealed record RuntimeProbe(bool Usable, string Message, string? Version = null);
public sealed record FrameSample(double NativeFps, double FrameMs, int Draws, DateTime At);
public sealed record Diagnosis(string Kind, string Summary, string Action, string Evidence);

/// <summary>外壳给出的启动参数，与具体启动器无关。</summary>
public sealed class LaunchOptions
{
    public string ExePath { get; set; } = "";
    public string PresetTier { get; set; } = "auto";        // S / A / B / C / D / auto
    public bool SeriesS { get; set; }
    public int PresentFpsCap { get; set; }                   // 0 = 不锁
    public int FrameGenMultiplier { get; set; } = 2;          // 1 = 关
    public bool DryRun { get; set; }
}

public sealed record LaunchPlan(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory);
