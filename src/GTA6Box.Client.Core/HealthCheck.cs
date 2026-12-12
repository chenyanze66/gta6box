using System.Diagnostics;
using Microsoft.Win32;

namespace GTA6Box.Client.Core;

public enum CheckState { Pass, Suggest, Block }

public sealed record HealthItem(
    string Key,
    string Name,
    CheckState State,
    string Detail,
    string? ActionLabel = null,
    string? ActionKind = null);

/// <summary>G1 启动前体检：六项固定顺序，前三项阻断，后三项建议。</summary>
public static class HealthCheck
{
    public static IReadOnlyList<HealthItem> Run(string gameDir, RuntimeHost host, bool hasGamepad)
        => Run(gameDir, host, hasGamepad, null);

    public static IReadOnlyList<HealthItem> Run(string gameDir, RuntimeHost host, bool hasGamepad, string? root)
        => RunCore(gameDir, host, hasGamepad, null, root);

    /// <summary>带真探测结果：手柄项要显示设备名/异常原因，不能只说有或没有。</summary>
    public static IReadOnlyList<HealthItem> RunPad(string gameDir, RuntimeHost host, GamepadInfo pad, string? root)
        => RunCore(gameDir, host, pad.Connected, pad, root);

    private static IReadOnlyList<HealthItem> RunCore(string gameDir, RuntimeHost host, bool hasGamepad,
        GamepadInfo? pad, string? root)
    {
        var list = new List<HealthItem>();

        // 1 目录
        var probe = host.Probe();
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            list.Add(new HealthItem("dir", "游戏目录", CheckState.Block, "还没选目录", "换目录", "pickdir"));
        else if (!File.Exists(Path.Combine(gameDir, "game_scarlett_master.exe")))
            list.Add(new HealthItem("dir", "游戏目录", CheckState.Block,
                "目录里没有 game_scarlett_master.exe，可能选到了上一级", "换目录", "pickdir"));
        else
            list.Add(new HealthItem("dir", "游戏目录", CheckState.Pass, gameDir));

        // 2 主程序与兼容层
        if (!probe.Usable)
            list.Add(new HealthItem("runtime", "主程序与兼容层", CheckState.Block, probe.Message, "切换兼容层", "runtime"));
        else
            list.Add(new HealthItem("runtime", "主程序与兼容层", CheckState.Pass,
                host.Runtime.DisplayName + (probe.Version is null ? "" : " " + probe.Version)));

        // 3 运行库（阻断）
        var missing = MissingRuntime();
        if (missing.Count == 0)
            list.Add(new HealthItem("vcredist", "运行库", CheckState.Pass, "VC++ / DirectX 已就绪"));
        else
            list.Add(new HealthItem("vcredist", "运行库", CheckState.Block,
                "缺 " + string.Join("、", missing), "安装组件", "components"));

        // 4 显卡驱动（建议）
        var gpu = SafeGpu(root);
        list.Add(gpu is null
            ? new HealthItem("gpu", "显卡驱动", CheckState.Suggest, "未能读取显卡信息")
            : new HealthItem("gpu", "显卡驱动", CheckState.Pass, gpu));

        // 5 分页文件（建议）
        // 分页文件可用大小 ≈ CommitLimit - 物理内存
        var phys = MemoryInfo.TotalPhysical / 1024 / 1024;
        var pf = (MemoryInfo.CommitLimit - MemoryInfo.TotalPhysical) / 1024 / 1024;
        var need = Math.Max(8192, (int)(phys * 0.5));
        if (pf <= 0)
            list.Add(new HealthItem("pagefile", "分页文件", CheckState.Suggest, "未能读取分页文件大小", "打开系统设置", "pagefile"));
        else if (pf < need)
            list.Add(new HealthItem("pagefile", "分页文件", CheckState.Suggest,
                pf + " MB，建议至少 " + need + " MB", "打开系统设置", "pagefile"));
        else
            list.Add(new HealthItem("pagefile", "分页文件", CheckState.Pass, pf + " MB"));

        // 6 手柄（建议）：有探测结果就写设备名；设备在但系统不认，写清原因让人能动
        var info = pad ?? (hasGamepad
            ? new GamepadInfo(true, true, "", "XInput", "未知", null)
            : GamepadProbe.Probe());
        list.Add(new HealthItem("pad", "手柄",
            info.Connected ? CheckState.Pass : CheckState.Suggest,
            info.HealthDetail));

        return list;
    }

    public static string Summary(IReadOnlyList<HealthItem> items)
    {
        var block = items.Where(i => i.State == CheckState.Block).ToList();
        if (block.Count > 0) return "启动被阻断：" + block[0].Detail;
        int pass = items.Count(i => i.State == CheckState.Pass);
        int suggest = items.Count(i => i.State == CheckState.Suggest);
        return suggest == 0 ? pass + " 项通过" : pass + " 项通过，" + suggest + " 项建议处理，不影响启动";
    }

    private static string? SafeGpu(string? root)
    {
        try
        {
            var hw = string.IsNullOrEmpty(root) ? null : HardwareDetect.Load(root);
            return hw is null ? null : hw.Gpu + " · " + hw.VramMb + " MB";
        }
        catch { return null; }
    }

    private static List<string> MissingRuntime()
    {
        var miss = new List<string>();
        try
        {
            // VC++ 2015-2022 x64
            var vc = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64",
                "Installed", null) as int?;
            if (vc is null or 0) miss.Add("VC++ 运行库");
        }
        catch { }
        try
        {
            var dx = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "d3d12.dll");
            if (!File.Exists(dx)) miss.Add("DirectX 运行时");
        }
        catch { }
        return miss;
    }
}
