using System;
using System.IO;
using Microsoft.Win32;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 开机自启项自愈。
///
/// 背景一：本机 `HKCU\...\Run\GTA6Box` 曾指向 `D:\GTA6Box\gta6box-shell.exe`，**该文件根本不存在**，
/// 开机自启一直是空指、废的。
/// 背景二（更要紧）：灰度会把壳**同名替换**到安装根 `D:\GTA6Box\GTA6Box.exe`，而 `wpf-preview\`
/// 目录里的旧壳文件在清理前**仍然存在**。若判据还按"目标文件是否存在"来判，就永远不触发 →
/// 开机跑的还是 `wpf-preview` 那份旧壳，等于"新版本装上了旧版本还在"。
///
/// 所以判据改成 **按主路径判**，不看文件在不在：
/// 1. 值**不存在**就不创建（那是用户自己关掉了自启，我们不能替他打开）；
/// 2. 值里的可执行路径 **== 当前进程路径** → 一字不动（不许每次启动都重写）；
/// 3. **不等于**当前进程路径（在子目录 / 指别处 / 指已删文件）→ 重写为当前进程路径，
///    **保留原有参数**（`--tray` 之类不能丢；原来没有参数时补 `--tray`，开机不弹窗）。
/// 4. 键名固定 `GTA6Box`，不新建键、不改名（改了就成两条自启）。
///
/// 清理 `wpf-preview\` 的时机不在这里：必须先改自启、再删目录（反序会让那些机器开机什么都不启动）。
/// </summary>
public static class AutoStart
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "GTA6Box";

    /// <summary>自愈结果：<c>Before</c>/<c>After</c> 是改前改后的原始值（不存在写空串）。</summary>
    public sealed record HealResult(bool Changed, string Before, string After, string Reason);

    /// <summary>从 Run 值里取出可执行文件路径（去掉引号与后面的参数）。</summary>
    public static string ExeOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var v = value.Trim();
        if (v.StartsWith("\""))
        {
            int end = v.IndexOf('"', 1);
            return end > 0 ? v.Substring(1, end - 1) : v.Trim('"');
        }
        // 没有引号：取到第一个 ".exe" 为止（路径里可能有空格）
        int i = v.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? v.Substring(0, i + 4) : v.Split(' ')[0];
    }

    /// <summary>从 Run 值里取出参数部分（原样，含前导空格与否由调用方 trim）。</summary>
    public static string ArgsOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var v = value.Trim();
        if (v.StartsWith("\""))
        {
            int end = v.IndexOf('"', 1);
            return end > 0 && end + 1 < v.Length ? v.Substring(end + 1).Trim() : "";
        }
        int i = v.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return i > 0 && i + 4 < v.Length ? v.Substring(i + 4).Trim() : "";
    }

    /// <summary>拼一条 Run 值：路径含空格一律加引号。</summary>
    public static string Compose(string exe, string args)
        => "\"" + exe + "\"" + (args.Length > 0 ? " " + args : "");

    /// <summary>当前值（不存在返回空串）。</summary>
    public static string Read()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return k?.GetValue(ValueName) as string ?? "";
        }
        catch { return ""; }
    }

    /// <summary>直接写一条值（门禁造场景用；产品路径走 <see cref="Heal"/>）。</summary>
    public static bool Write(string value)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            k?.SetValue(ValueName, value, RegistryValueKind.String);
            return true;
        }
        catch { return false; }
    }

    /// <summary>删掉这条值（门禁造「不存在」场景用）。</summary>
    public static bool Delete()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            k?.DeleteValue(ValueName, throwOnMissingValue: false);
            return true;
        }
        catch { return false; }
    }

    /// <summary>自愈。currentExe 为空时取 <see cref="Environment.ProcessPath"/>。</summary>
    public static HealResult Heal(string? currentExe = null)
    {
        var exe = string.IsNullOrWhiteSpace(currentExe) ? Environment.ProcessPath ?? "" : currentExe!;
        var before = Read();
        if (before.Length == 0)
            return new HealResult(false, "", "", "自启项不存在（用户没开自启），不替用户打开");

        if (exe.Length == 0)
            return new HealResult(false, before, before, "取不到当前 exe 路径，无法自愈");

        var target = ExeOf(before);
        var args = ArgsOf(before);

        bool same = target.Length > 0 &&
                    string.Equals(Normalize(target), Normalize(exe), StringComparison.OrdinalIgnoreCase);
        if (same)
            return new HealResult(false, before, before, "已指向当前进程路径，不改动");

        // 保留原参数；原来没参数就补 --tray（开机自启不该弹窗）
        var after = Compose(exe, args.Length > 0 ? args : "--tray");
        var reason = !File.Exists(target)
            ? "目标文件不存在（空指）"
            : IsUnder(exe, target) ? "旧目标在子目录（不在主路径）" : "指向别的 exe";

        if (Write(after)) return new HealResult(true, before, after, reason);
        return new HealResult(false, before, before, "写注册表失败");
    }

    private static string Normalize(string p)
    {
        try { return Path.GetFullPath(p); } catch { return p; }
    }

    /// <summary>target 是否落在 exe 所在目录之下（判断"在子目录里"用）。</summary>
    private static bool IsUnder(string exe, string target)
    {
        try
        {
            var dir = Path.GetDirectoryName(Normalize(exe)) ?? "";
            var t = Normalize(target);
            return dir.Length > 0 && t.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
