using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 桌面入口核查：快捷方式目标、**实际显示的图标**、数量。
///
/// 为什么要有它：上一轮只验了 exe 里的图标资源（`ExtractAssociatedIcon`），
/// 但老板桌面上看到的是 Windows 白窗口图标——因为那个 lnk 指向的是 `启动WPF界面.bat`，
/// 图标靠 IconLocation 兜着，缓存一旧就显示成"未知程序"。
/// **验收必须验用户实际看到的那一层**，所以这里用资源管理器同源的方式取 lnk 的显示图标
/// （`SHGetFileInfo`），而不是只看 exe 资源。
/// </summary>
public static class DesktopIcon
{
    // ── 取"资源管理器显示的那个图标" ────────────────────────────────
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes,
        ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private const uint SHGFI_ICON = 0x100;
    private const uint SHGFI_LARGEICON = 0x0;

    /// <summary>某个路径在资源管理器里显示成什么图标（32×32 的 PNG 字节）。取不到返回空。</summary>
    public static byte[] DisplayIconBytes(string path)
    {
        try
        {
            var info = new SHFILEINFO();
            var hr = SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf(info), SHGFI_ICON | SHGFI_LARGEICON);
            if (hr == IntPtr.Zero || info.hIcon == IntPtr.Zero) return Array.Empty<byte>();
            try
            {
                using var ic = Icon.FromHandle(info.hIcon);
                return Bytes(ic);
            }
            finally { DestroyIcon(info.hIcon); }
        }
        catch { return Array.Empty<byte>(); }
    }

    private static byte[] Bytes(Icon ic)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.DrawIcon(ic, new Rectangle(0, 0, 32, 32));
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    /// <summary>不透明像素数（判"不是空白图标"用）。</summary>
    public static int OpaquePixels(byte[] png)
    {
        if (png.Length == 0) return 0;
        try
        {
            using var ms = new MemoryStream(png);
            using var bmp = new Bitmap(ms);
            int n = 0;
            for (int y = 0; y < bmp.Height; y++)
                for (int x = 0; x < bmp.Width; x++)
                    if (bmp.GetPixel(x, y).A > 40) n++;
            return n;
        }
        catch { return 0; }
    }

    /// <summary>系统默认程序图标（.NET/系统空白图标的基准）。</summary>
    public static byte[] DefaultAppIconBytes() => Bytes(SystemIcons.Application);

    /// <summary>从 .ico 文件里取指定尺寸并渲染成 32×32 的 PNG 字节（比对基准）。</summary>
    public static byte[] IconFileBytes(string icoPath, int size = 32)
    {
        try
        {
            using var ic = new Icon(icoPath, new Size(size, size));
            return Bytes(ic);
        }
        catch { return Array.Empty<byte>(); }
    }

    /// <summary>从 exe 里取关联图标（资源管理器/任务栏显示的那个）并渲染成 32×32。</summary>
    public static byte[] ExeIconBytes(string exePath)
    {
        try
        {
            using var ic = Icon.ExtractAssociatedIcon(exePath);
            return ic is null ? Array.Empty<byte>() : Bytes(ic);
        }
        catch { return Array.Empty<byte>(); }
    }

    /// <summary>用色数（判"是不是雪花噪点"辅助用：噪点远多于真实照片，单色远小于）。</summary>
    public static int ColorCount(byte[] png)
    {
        if (png.Length == 0) return 0;
        try
        {
            using var ms = new MemoryStream(png);
            using var bmp = new Bitmap(ms);
            var set = new HashSet<int>();
            for (int y = 0; y < bmp.Height; y++)
                for (int x = 0; x < bmp.Width; x++)
                {
                    var c = bmp.GetPixel(x, y);
                    if (c.A > 40) set.Add(c.ToArgb());
                }
            return set.Count;
        }
        catch { return 0; }
    }

    /// <summary>一个 .bat 文件的默认图标（bat 是老板看到白窗口图标的来源）。</summary>
    public static byte[] BatIconBytes()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-icon-probe.bat");
        try
        {
            if (!File.Exists(tmp)) File.WriteAllText(tmp, "@echo off\r\n");
            return DisplayIconBytes(tmp);
        }
        catch { return Array.Empty<byte>(); }
    }

    // ── 快捷方式读写（WScript.Shell，无需引用 COM 互操作程序集）────────
    public sealed record Lnk(string Path, string TargetPath, string Arguments, string WorkingDirectory, string IconLocation);

    private static object? NewShell()
    {
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            return t is null ? null : Activator.CreateInstance(t);
        }
        catch { return null; }
    }

    public static Lnk? Read(string lnkPath)
    {
        var shell = NewShell();
        if (shell is null) return null;
        try
        {
            var sc = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null,
                shell, new object[] { lnkPath });
            if (sc is null) return null;
            string Get(string prop) => sc.GetType().InvokeMember(prop, BindingFlags.GetProperty, null, sc, null) as string ?? "";
            return new Lnk(lnkPath, Get("TargetPath"), Get("Arguments"), Get("WorkingDirectory"), Get("IconLocation"));
        }
        catch { return null; }
    }

    /// <summary>把快捷方式改成直接指向 exe（不再经 .bat），图标取该 exe。</summary>
    public static bool Repoint(string lnkPath, string exe, string workDir)
    {
        var shell = NewShell();
        if (shell is null) return false;
        try
        {
            var sc = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null,
                shell, new object[] { lnkPath });
            if (sc is null) return false;
            void Set(string prop, string val)
                => sc.GetType().InvokeMember(prop, BindingFlags.SetProperty, null, sc, new object[] { val });
            Set("TargetPath", exe);
            Set("Arguments", "");
            Set("WorkingDirectory", workDir);
            Set("IconLocation", exe + ",0");
            Set("Description", "GTA6Box 中文配置台");
            sc.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            return true;
        }
        catch { return false; }
    }

    public static string DesktopDir()
        => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    /// <summary>桌面上所有名字带 GTA6Box 的快捷方式。</summary>
    public static List<string> GtaShortcuts()
    {
        var list = new List<string>();
        try
        {
            foreach (var f in Directory.GetFiles(DesktopDir(), "*.lnk"))
                if (Path.GetFileName(f).Contains("GTA6Box", StringComparison.OrdinalIgnoreCase))
                    list.Add(f);
        }
        catch { }
        return list;
    }
}
