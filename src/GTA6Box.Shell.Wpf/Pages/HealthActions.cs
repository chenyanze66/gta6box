using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 体检行六个动作的共用实现（启动台与资源页共一份）：
/// 每个动作都要有可感知结果——浮层 / 系统窗口 / 外部程序 / 跳页，只写底轨回执不算。
/// </summary>
public static class HealthActions
{
    /// <summary>换目录：系统选择器 → 立刻校验 → 有效才回填；取消则什么都不变。返回是否真的改了。</summary>
    public static bool PickDir(Window? owner, string root, Action<string>? onApplied)
    {
        string? picked;
        try
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择游戏目录（含游戏主程序的那一层）",
                Multiselect = false,
            };
            bool ok = owner is not null ? dlg.ShowDialog(owner) == true : dlg.ShowDialog() == true;
            if (!ok) return false;
            picked = dlg.FolderName;
        }
        catch
        {
            Blocked(owner, "选择文件夹", "系统没有允许打开文件夹选择器",
                "可以先手动把游戏目录填进配置，再回来点重新自检。");
            return false;
        }
        if (string.IsNullOrWhiteSpace(picked)) return false;

        if (!File.Exists(Path.Combine(picked, "game_scarlett_master.exe")))
        {
            Blocked(owner, "换目录", "这个目录里没有游戏主程序", "可能选到了上一层，退回去选含主程序的那一层。");
            ShellStatus.Note("换目录：这个目录里没有游戏主程序");
            return false;
        }

        try
        {
            var cfg = AppConfig.Load(root);
            cfg.GameDir = picked;
            cfg.Save(root);
        }
        catch { }

        ShellStatus.Note("换目录：已改为 " + UiSnapshot.ShortPath(picked));
        onApplied?.Invoke(picked);
        return true;
    }

    /// <summary>查看版本：版本串 + 取值来源；只有一个可用版本时不出现切换控件。</summary>
    public static void ShowVersion(Window? owner, string root)
    {
        var tag = RuntimeTag.Load(root);
        var source = tag.Source switch
        {
            "bin" => "启动器内核里的版本串",
            "json" => "runtime.json",
            _ => "没有读到",
        };
        ShellDialog.Show(owner, "运行环境版本",
            new (string, string)[]
            {
                ("版本", tag.Display),
                ("取值来源", source),
                ("可用版本", "1 个"),
            },
            "只有一个可用版本时不提供切换；检测到两个及以上再出现切换入口。",
            new (string, Action?, bool)[] { ("我知道了", null, false) });
        ShellStatus.Note("查看版本：" + tag.Display);
    }

    /// <summary>建议更新：就地说明；用户点了对应按钮才拉浏览器，不自动弹。</summary>
    public static void ShowDriverUpdate(Window? owner, string gpuTitle)
    {
        ShellDialog.Show(owner, "显卡驱动",
            new (string, string)[]
            {
                ("当前版本", string.IsNullOrWhiteSpace(gpuTitle) ? "未读到" : gpuTitle),
                ("建议", "装到官方最新稳定版"),
            },
            "到官网下载对应型号的驱动安装包，安装时选「清洁安装」，装完重启一次再启动游戏。",
            new (string, Action?, bool)[]
            {
                ("打开 NVIDIA 驱动页", () => OpenOrTell("https://www.nvidia.cn/geforce/drivers/"), true),
                ("打开 AMD 驱动页", () => OpenOrTell("https://www.amd.com/zh-hans/support"), false),
                ("我知道了", null, false),
            });
        ShellStatus.Note("建议更新：已打开驱动说明");
    }

    /// <summary>去设置（分页文件）：三步操作 + 打开系统性能选项 + 复制建议值；不代改注册表。</summary>
    public static void ShowPagefile(Window? owner, string pageTitle)
    {
        ShellDialog.Show(owner, "分页文件",
            new (string, string)[]
            {
                ("当前", string.IsNullOrWhiteSpace(pageTitle) ? "未读到" : pageTitle),
                ("建议", "16384 MB 及以上"),
            },
            "① 打开「系统性能选项 → 高级 → 虚拟内存 更改」；② 取消自动管理，选剩余空间大的盘；"
            + "③ 自定义大小：初始 16384、最大 32768，保存后重启。",
            new (string, Action?, bool)[]
            {
                ("打开系统性能选项", () =>
                {
                    if (!ShellDialog.OpenExternal("SystemPropertiesPerformance.exe"))
                        Blocked(owner, "打开系统性能选项", "系统没有允许打开这个面板",
                            "可以手动按 Win+R 输入 SystemPropertiesPerformance.exe 打开。");
                }, true),
                ("复制建议值", () =>
                {
                    try { Clipboard.SetText("初始 16384 / 最大 32768"); ShellStatus.Note("已复制分页文件建议值"); }
                    catch { }
                }, false),
                ("我知道了", null, false),
            });
        ShellStatus.Note("去设置：已打开分页文件说明");
    }

    /// <summary>被系统策略拦住时的统一说明层（不静默失败）。</summary>
    public static void Blocked(Window? owner, string title, string why, string how)
    {
        ShellDialog.Show(owner, title, Array.Empty<(string, string)>(), why + "。" + how,
            new (string, Action?, bool)[] { ("我知道了", null, false) });
    }

    private static void OpenOrTell(string url)
    {
        if (!ShellDialog.OpenExternal(url)) ShellStatus.Note("打不开浏览器：可以手动访问 " + url);
    }
}
