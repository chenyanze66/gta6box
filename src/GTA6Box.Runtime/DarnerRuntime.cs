namespace GTA6Box.Runtime;

/// <summary>darner 的实现骨架。等接入 darner 时把 Probe / BuildLaunch 补上即可，外壳不用改。</summary>
public sealed class DarnerRuntime : IGameRuntime
{
    public string Id => "darner";
    public string DisplayName => "Darner";
    public string[] ProcessNames => new[] { "darner" };

    public RuntimeProbe Probe(string gameDir, string installRoot)
        => new(false, "当前启动器不可用，请检查安装");

    public LaunchPlan BuildLaunch(string gameDir, string installRoot, LaunchOptions o)
        => throw new NotSupportedException("Darner 启动器还没接入");

    public IReadOnlyDictionary<string, string> ReadSettings(string installRoot, string gameDir)
        => new Dictionary<string, string>();

    public void WriteSettings(string installRoot, string gameDir, IReadOnlyDictionary<string, string> values, bool overwrite) { }

    public string? CacheDir(string installRoot) => null;
    public string? LogsDir(string installRoot) => null;
    public FrameSample? ReadLatestFrame(string installRoot) => null;
    public IReadOnlyList<Diagnosis> Diagnose(string installRoot) => Array.Empty<Diagnosis>();
}
