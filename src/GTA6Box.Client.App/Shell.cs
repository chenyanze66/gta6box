using System.Text.Json;
using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Client.App;

public sealed record RunRecord(
    string At,
    string Status,
    string? From,
    string? To,
    string? Error,
    int RetryAfter,
    long Bytes);

/// <summary>壳的无界面内核：一次静默同步 + 状态落盘 + 开机自启。UI 与测试共用。</summary>
public static class Shell
{
    /// <summary>准备内置工具（解压用的 UnRAR）；失败不影响其他功能。</summary>
    public static void PrepareTools(string root)
    {
        try { GameExtractor.PrepareBundled(root); } catch { }
    }

    public static string DefaultRoot()
    {
        var env = Environment.GetEnvironmentVariable("GTA6BOX_ROOT");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        var d = Path.Combine("D:" + Path.DirectorySeparatorChar, "GTA6Box");
        if (Directory.Exists("D:" + Path.DirectorySeparatorChar)) return d;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GTA6Box");
    }

    public static string LastRunFile(string root) => Path.Combine(root, "data", "last-run.json");

    public static void Log(string root, string message)
    {
        try
        {
            var dir = Path.Combine(root, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "app.log"),
                "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message + Environment.NewLine);
        }
        catch { }
    }

    /// <summary>一次静默同步：游戏在跑就只记录不动文件。</summary>
    /// <summary>更新入口单飞锁：按钮与定时器都走这里，拿不到就直接返回上一次记录，不排队不叠加。</summary>
    private static readonly System.Threading.SemaphoreSlim UpdateGate = new(1, 1);

    /// <summary>「立即更新」与托盘 tick 共用的唯一入口；区别只有 force 与界面反馈。</summary>
    public static async Task<RunRecord> RunUpdateNow(string root, string? server, Action<string>? log, System.Threading.CancellationToken ct = default)
    {
        if (!await UpdateGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            log?.Invoke("已有更新在进行，这次跳过");
            return new RunRecord(DateTimeOffset.Now.ToString("O"), "busy", null, null, null, 0, 0);
        }
        try
        {
            return await TickAsync(root, server, log).ConfigureAwait(false);
        }
        finally
        {
            UpdateGate.Release();
        }
    }

    public static async Task<RunRecord> TickAsync(string root, string? server, Action<string>? log = null)
    {
        try
        {
            return await TickCoreAsync(root, server, log).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log(root, "同步未能开始: " + ex.Message);
            var failed = new RunRecord(DateTimeOffset.Now.ToString("O"), "error", null, null, ex.Message, 0, 0);
            Save(root, failed);
            return failed;
        }
    }

    private static async Task<RunRecord> TickCoreAsync(string root, string? server, Action<string>? log)
    {
        var paths = new AppPaths(root);
        paths.EnsureLayout();

        var cfg = AppConfig.Load(root);
        if (!string.IsNullOrWhiteSpace(server)) { cfg.Server = server.TrimEnd('/'); cfg.Save(root); }

        PrepareTools(root);

        var identity = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
        void Write(string m) { Log(root, m); log?.Invoke(m); }

        // 第一次运行自动把游戏目录选好，用户不用点
        try { GameLocator.EnsureSelected(root, cfg, Write); } catch { }

        if (GameLauncher.IsRunning())
        {
            Write("游戏在运行，跳过同步（不下载、不切换）");
            var skipped = new RunRecord(DateTimeOffset.Now.ToString("O"), "game-running",
                paths.ReadCurrent(), null, null, 0, 0);
            Save(root, skipped);
            return skipped;
        }

        var client = new UpdateClient(paths, cfg, identity, Write);
        RunRecord record;
        try
        {
            var run = await client.RunOnceAsync(false, CancellationToken.None).ConfigureAwait(false);
            record = new RunRecord(
                DateTimeOffset.Now.ToString("O"),
                run.Error is not null ? "failed" : run.UpToDate ? "up-to-date" : run.Updated ? "updated" : "queued",
                run.FromVersion, run.ToVersion, run.Error, run.RetryAfter, run.BytesFetched);
        }
        catch (Exception ex)
        {
            Write("同步异常: " + ex.Message);
            record = new RunRecord(DateTimeOffset.Now.ToString("O"), "error",
                paths.ReadCurrent(), null, ex.Message, 0, 0);
        }

        Save(root, record);
        return record;
    }

    private static void Save(string root, RunRecord record)
    {
        try
        {
            var file = LastRunFile(root);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public static RunRecord? ReadLast(string root)
    {
        try
        {
            var file = LastRunFile(root);
            if (!File.Exists(file)) return null;
            return JsonSerializer.Deserialize<RunRecord>(File.ReadAllText(file));
        }
        catch { return null; }
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "GTA6Box";

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "gta6box-shell.exe");

    public static void InstallAutostart(string root, string? exeOverride = null)
    {
        // 必须指向安装目录里的 exe：用户常常把下载来的那个删掉
        var exe = exeOverride ?? Path.Combine(root, Path.GetFileName(ExePath));
        if (!File.Exists(exe))
        {
            var alt = Directory.Exists(root) ? Directory.GetFiles(root, "*.exe").FirstOrDefault() : null;
            if (alt is not null) exe = alt; else exe = ExePath;
        }
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        key?.SetValue(RunValue, "\"" + exe + "\" --tray --root \"" + root + "\"");
    }

    public static void UninstallAutostart()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        key?.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    /// <summary>双击即装：把自己复制到安装目录，设自启、建快捷方式，拉起安装好后的副本。</summary>
    public static bool AutoInstall(string root, out string? error)
    {
        try
        {
            error = null;
            Directory.CreateDirectory(root);
            var self = ExePath;
            var target = Path.Combine(root, Path.GetFileName(self));
            var same = string.Equals(Path.GetFullPath(self), Path.GetFullPath(target),
                StringComparison.OrdinalIgnoreCase);
            // 安装根已经有主程序 GTA6Box.exe 时**不再把自己的副本放进去**——
            // 否则安装根会多出一个 gta6box-shell.exe，就是"新旧两份并存"。
            if (!same && !File.Exists(Path.Combine(root, "GTA6Box.exe")))
                File.Copy(self, target, overwrite: true);

            AppConfig.Load(root).Save(root);
            InstallAutostart(root, target);
            CreateShortcut(root);
            Log(root, "自动安装完成，安装目录 " + root);

            if (!same)
            {
                var psi = new System.Diagnostics.ProcessStartInfo(target)
                {
                    Arguments = "--show --first-run --root \"" + root + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = root,
                };
                System.Diagnostics.Process.Start(psi);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>卸载：删自启、快捷方式，并安排退出后删除安装目录。</summary>
    public static void Uninstall(string root, bool deleteFiles)
    {
        try
        {
            UninstallAutostart();
            var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "GTA6Box.lnk");
            if (File.Exists(lnk)) File.Delete(lnk);
            Log(root, "已移除自启与快捷方式");
        }
        catch { }

        if (!deleteFiles) return;
        try
        {
            var self = ExePath;
            var inRoot = Path.GetFullPath(self).StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase);
            if (inRoot)
            {
                // 自己正在目录里跑，交回 shell 在退出后删除
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe")
                {
                    Arguments = "/c ping 127.0.0.1 -n 3 >nul & rmdir /s /q \"" + root + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                System.Diagnostics.Process.Start(psi);
            }
            else if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch { }
    }

    public static void CreateShortcut(string root)
    {
        try
        {
            var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "GTA6Box.lnk");
            // 只在"安装完成后首次启动"建一次；已存在就不动（不覆盖用户自己的摆放/改名）
            if (File.Exists(shortcut)) return;

            // 目标必须是**安装根主 exe**：不许指向 gta6box-shell.exe、也不许指向 wpf-preview\ 之类子目录。
            // 找不到主 exe 就干脆不建——建一个指错的快捷方式比没有更糟（今天那个白窗口图标就是这么来的）。
            var exe = Path.Combine(root, "GTA6Box.exe");
            if (!File.Exists(exe))
            {
                Log(root, "跳过建快捷方式：安装根没有主程序 GTA6Box.exe");
                return;
            }

            var shell = (dynamic)Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            var link = shell.CreateShortcut(shortcut);
            link.TargetPath = exe;
            link.Arguments = "--show --root \"" + root + "\"";
            link.WorkingDirectory = root;
            link.Description = "GTA6Box";
            link.IconLocation = exe + ",0";   // 空 IconLocation = 默认白窗口图标
            link.Save();
        }
        catch (Exception ex) { Log(root, "创建快捷方式失败: " + ex.Message); }
    }

    /// <summary>装好一整套：目录、配置、开机自启、桌面快捷方式。</summary>
    public static string Install(string root, string? server, bool desktopShortcut = true)
    {
        var paths = new AppPaths(root);
        paths.EnsureLayout();
        var cfg = AppConfig.Load(root);
        if (!string.IsNullOrWhiteSpace(server)) { cfg.Server = server.TrimEnd('/'); cfg.Save(root); }

        InstallAutostart(root);

        var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "GTA6Box.lnk");
        // 同一套规则：只建一次、只指向安装根主 exe、图标不许留空
        var mainExe = Path.Combine(root, "GTA6Box.exe");
        if (desktopShortcut && !File.Exists(shortcut) && File.Exists(mainExe))
        {
            try
            {
                var shell = (dynamic)Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                var link = shell.CreateShortcut(shortcut);
                link.TargetPath = mainExe;
                link.Arguments = "--show --root \"" + root + "\"";
                link.WorkingDirectory = root;
                link.Description = "GTA6Box";
                link.IconLocation = mainExe + ",0";
                link.Save();
            }
            catch (Exception ex) { Log(root, "创建快捷方式失败: " + ex.Message); shortcut = "(失败)"; }
        }

        Log(root, "安装完成 root=" + root + " server=" + cfg.Server);
        return shortcut;
    }

    public static bool IsUnderRoot(string root)
    {
        try
        {
            var self = Path.GetFullPath(ExePath);
            var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return self.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static bool IsAutostartInstalled()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string s && s.Length > 0;
    }
}
