# 鼠标灵敏度热键代理：PgUp/PgDn 转发成 ] / [（Darner 内置的加减灵敏度键），
# 并把改完的最终值写回设置文件，下次开游戏不会被重置。
param(
    [Parameter(Mandatory)][string]$Settings,
    [string]$SettingsMirror = '',
    [string]$UserSettings = ''
)

$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

public static class SensProxy
{
    const int WH_KEYBOARD_LL = 13;
    const int WM_KEYDOWN = 0x0100;
    const int WM_SYSKEYDOWN = 0x0104;
    const int VK_PRIOR = 0x21;
    const int VK_NEXT  = 0x22;
    const int VK_OEM_4 = 0xDB;
    const int VK_OEM_6 = 0xDD;

    delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr h, uint tid);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr extra; }

    static IntPtr _hook = IntPtr.Zero;
    static HookProc _proc = null;
    static DateTime _last = DateTime.MinValue;
    static readonly object _lock = new object();

    public static double Value = 0.015;
    public static string MainPath = "", MirrorPath = "", UserPath = "";
    public static int Up = 0, Down = 0;

    public static bool Start() {
        _proc = Callback;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        return _hook != IntPtr.Zero;
    }

    static void Tap(byte vk) {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(12);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
    }

    static IntPtr Callback(int code, IntPtr wParam, IntPtr lParam) {
        if (code >= 0) {
            int msg = wParam.ToInt32();
            if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) {
                var info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                int vk = (int)info.vkCode;
                var now = DateTime.UtcNow;
                if ((now - _last).TotalMilliseconds < 90) return (IntPtr)1;
                if (vk == VK_PRIOR) { _last = now; lock (_lock) { Up++; Value *= 1.15; } Tap(VK_OEM_6); return (IntPtr)1; }
                if (vk == VK_NEXT)  { _last = now; lock (_lock) { Down++; Value /= 1.15; } Tap(VK_OEM_4); return (IntPtr)1; }
                if (vk == VK_OEM_6) { _last = now; lock (_lock) { Up++; Value *= 1.15; } }
                if (vk == VK_OEM_4) { _last = now; lock (_lock) { Down++; Value /= 1.15; } }
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    public static string ReadSens(string path) {
        try {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            foreach (var line in File.ReadAllLines(path)) {
                var m = Regex.Match(line, @"^\s*DARNER_MOUSE_SENS\s*=\s*([0-9.]+)");
                if (m.Success) return m.Groups[1].Value;
            }
        } catch { }
        return null;
    }

    public static void WriteSens(string path) {
        try {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            var text = File.ReadAllText(path);
            var value = "DARNER_MOUSE_SENS=" + Value.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture);
            if (Regex.IsMatch(text, @"(?m)^\s*DARNER_MOUSE_SENS\s*="))
                text = Regex.Replace(text, @"(?m)^\s*DARNER_MOUSE_SENS\s*=.*$", value);
            else
                text = text.TrimEnd() + Environment.NewLine + value + Environment.NewLine;
            File.WriteAllText(path, text);
        } catch { }
    }

    public static int SaveAll() {
        lock (_lock) {
            WriteSens(MainPath);
            WriteSens(MirrorPath);
            WriteSens(UserPath);
            return Up * 1000 + Down;
        }
    }
}
'@

$init = [SensProxy]::ReadSens($Settings)
if (-not $init -and $SettingsMirror) { $init = [SensProxy]::ReadSens($SettingsMirror) }
if ($init) { [SensProxy]::Value = [double]::Parse($init, [Globalization.CultureInfo]::InvariantCulture) }

[SensProxy]::MainPath = $Settings
[SensProxy]::MirrorPath = $SettingsMirror
[SensProxy]::UserPath = $UserSettings

if (-not [SensProxy]::Start()) { exit 1 }

$deadline = (Get-Date).AddHours(12)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 3
    [void][SensProxy]::SaveAll()
}
