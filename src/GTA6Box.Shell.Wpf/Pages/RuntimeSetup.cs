using System;
using System.IO;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 运行环境定位：真正的启动器组件在 <c>&lt;root&gt;\versions\&lt;current&gt;\</c>。
/// 外壳调 RuntimeHost 与 play.ps1 时必须传这个版本目录，传安装根会找不到 play.ps1（误报"组件不完整"）。
/// </summary>
public static class RuntimeSetup
{
    /// <summary>当前版本目录；取不到就退回安装根（宁可报错也不猜）。</summary>
    public static string InstallRoot(string root)
    {
        try
        {
            var paths = new GTA6Box.Core.AppPaths(root);
            var ver = paths.ReadCurrent();
            if (!string.IsNullOrWhiteSpace(ver))
            {
                var dir = paths.VersionDir(ver!);
                if (Directory.Exists(dir)) return dir;
            }
        }
        catch { }
        return root;
    }

    /// <summary>当前版本号（current.txt），没有就返回 null。</summary>
    public static string? CurrentVersion(string root)
    {
        try { return new GTA6Box.Core.AppPaths(root).ReadCurrent(); }
        catch { return null; }
    }

    /// <summary>按版本目录建 RuntimeHost。</summary>
    public static RuntimeHost Host(string root) => new(RuntimeSetup.InstallRoot(root));

    /// <summary>游戏目录：从配置读。</summary>
    public static string? GameDir(string root)
    {
        try
        {
            var cfg = AppConfig.Load(root);
            return string.IsNullOrWhiteSpace(cfg.GameDir) ? null : cfg.GameDir;
        }
        catch { return null; }
    }
}
