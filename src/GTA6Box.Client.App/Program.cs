using System.Text;
using GTA6Box.Client.App;
using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Client.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // 换码自测：**必须在任何 WinForms 初始化之前**返回——晚一步就会起窗口/托盘，
        // 门禁里绝不允许弹窗（老板的原话：「不要再打开客户端到前台影响我打游戏」）。
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "--rebind-selftest" && i + 1 < args.Length)
                return RebindSelftest.Run(args[i + 1]);

        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        var opts = Parse(args);
        var root = Get(opts, "root") ?? Shell.DefaultRoot();
        var server = Get(opts, "server");

        if (opts.ContainsKey("tick"))
        {
            var record = Shell.TickAsync(root, server).GetAwaiter().GetResult();
            Console.WriteLine(record.Status + " " + (record.Error ?? "") + " " + (record.To ?? ""));
            return record.Status is "updated" or "up-to-date" or "queued" or "game-running" ? 0 : 1;
        }
        if (opts.ContainsKey("install"))
        {
            var link = Shell.Install(root, server, desktopShortcut: true);
            var record = Shell.TickAsync(root, server).GetAwaiter().GetResult();
            Shell.Log(root, "首装同步结果: " + record.Status + " " + (record.Error ?? ""));
            return record.Status is "updated" or "up-to-date" or "queued" ? 0 : 1;
        }
        if (opts.ContainsKey("install-autostart")) { Shell.InstallAutostart(root); return 0; }
        if (opts.ContainsKey("uninstall-autostart")) { Shell.UninstallAutostart(); return 0; }
        if (opts.ContainsKey("autostart-status")) return Shell.IsAutostartInstalled() ? 0 : 1;
        if (opts.ContainsKey("help"))
        {
            Console.WriteLine("gta6box-shell [--tray] [--install] [--tick] [--root 目录] [--server URL]");
            Console.WriteLine("  --install   装好目录/配置/自启/桌面快捷方式，并跑一次同步");
            Console.WriteLine("  --tick      只跑一次静默同步");
            return 0;
        }

        // 新界面预览开关（重构期用，验证完后转为默认）
        if (Environment.GetEnvironmentVariable("GTA6BOX_NEW_UI") == "1")
        {
            ApplicationConfiguration.Initialize();
            var host = new RuntimeHost(root);
            try
            {
                var cfg0 = AppConfig.Load(root);
                if (!string.IsNullOrWhiteSpace(cfg0.GameDir)) host.Attach(cfg0.GameDir!);
            }
            catch { }
            try
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (_, ex) => File.AppendAllText(@"D:\newui-error.txt", DateTime.Now + " UI异常: " + ex.Exception + Environment.NewLine);
                Application.Run(new Ui.ShellForm(host));
            }
            catch (Exception ex)
            {
                File.AppendAllText(@"D:\newui-error.txt", DateTime.Now + " 启动异常: " + ex + Environment.NewLine);
                throw;
            }
            return 0;
        }

        // 单实例：已经在托盘里跑着，就不要再装一遍/开第二个
        var mutex = new System.Threading.Mutex(true, "Global\\GTA6Box-Shell", out var isFirst);
        if (!isFirst)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(@"Global\GTA6Box-Show", out var ev))
                {
                    ev.Set();
                    ev.Dispose();
                }
            }
            catch { }
            return 0;
        }

        // 双击（无参数）且自己不在安装目录里：先把自己装进去，再交给安装后的副本
        var launchRoot = Get(opts, "root") ?? Shell.DefaultRoot();
        var selfInRoot = Shell.IsUnderRoot(launchRoot);
        if (!selfInRoot && (args.Length == 0 || opts.ContainsKey("tray")))
        {
            if (!Shell.AutoInstall(launchRoot, out var err))
            {
                MessageBox.Show("安装失败：" + err + "\n\n可以换个目录重试：\n  gta6box-shell.exe --root D:\\GTA6Box",
                    "GTA6Box", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            return 0;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Shell.Log(launchRoot, "壳启动，root=" + launchRoot);
        Application.ThreadException += (_, e) =>
        {
            try { Shell.Log(launchRoot, "界面异常: " + e.Exception); } catch { }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { Shell.Log(launchRoot, "未处理异常: " + e.ExceptionObject); } catch { }
        };

        // 没激活就只显示激活窗口，别的什么都不给
        // 启动先清缓存：旧版本的半截下载、解压临时目录、过旧的版本目录
        try
        {
            var freed = GTA6Box.Core.CacheCleaner.Clean(launchRoot, new AppPaths(launchRoot).ReadCurrent());
            if (freed > 0) Shell.Log(launchRoot, "已清理 " + (freed / 1024 / 1024) + " MB 缓存");
        }
        catch { }

        var paths0 = new AppPaths(launchRoot);
        var identity0 = DeviceIdentity.Load(Path.Combine(paths0.DataDir, "device.json"));
        if (!identity0.Registered && !opts.ContainsKey("tick") && !opts.ContainsKey("install"))
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Shell.Log(launchRoot, "未激活，等待输入激活码");
            var presetCode = opts.TryGetValue("code", out var codeArg) ? codeArg : null;
              using var activation = new ActivationForm(launchRoot, identity0, presetCode);
            if (activation.ShowDialog() != DialogResult.OK)
            {
                Shell.Log(launchRoot, "用户取消激活，退出");
                return 0;
            }
            Shell.Log(launchRoot, "激活成功: " + activation.DeviceId);
        }

        // 双击桌面图标（--show / 无参数）打开面板；开机自启是 --tray，安静待在托盘
        var show = opts.ContainsKey("show") || opts.ContainsKey("first-run")
                   || (!opts.ContainsKey("tray") && args.Length == 0);
        try
        {
            Application.Run(new TrayContext(launchRoot, showOnStart: show));
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                Shell.Log(launchRoot, "启动失败: " + ex);
                MessageBox.Show("GTA6Box 启动失败：" + ex.Message + "\n\n详情见 logs\\app.log", "GTA6Box",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
            return 1;
        }
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) continue;
            var key = args[i][2..];
            var value = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "1";
            map[key] = value;
        }
        return map;
    }

    private static string? Get(Dictionary<string, string> opts, string key)
        => opts.TryGetValue(key, out var v) ? v : null;
}
