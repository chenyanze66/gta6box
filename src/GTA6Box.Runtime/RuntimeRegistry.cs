namespace GTA6Box.Runtime;

/// <summary>按配置或自动探测选择内部启动器。外壳永远只拿 IGameRuntime。</summary>
public static class RuntimeRegistry
{
    private static readonly List<IGameRuntime> All = new()
    {
        new LarpRuntime(),
        new DarnerRuntime(),
    };

    public static IReadOnlyList<IGameRuntime> Available => All;

    public static IGameRuntime? ById(string? id)
        => string.IsNullOrWhiteSpace(id) ? null : All.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>优先用指定 id；没指定或不可用就按顺序找第一个能用的。</summary>
    public static IGameRuntime Resolve(string? preferredId, string gameDir, string installRoot)
    {
        var preferred = ById(preferredId);
        if (preferred is not null && preferred.Probe(gameDir, installRoot).Usable) return preferred;
        foreach (var r in All)
            if (r.Probe(gameDir, installRoot).Usable) return r;
        return preferred ?? All[0];
    }
}
