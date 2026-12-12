using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 门禁/自测模式的**崩溃兜底**。
///
/// 背景（PM 从事件日志查到的）：`Opacity=0` / `Left=-20000` / 不进任务栏，这些都挡不住
/// **XAML 解析异常冒到 Windows 之后弹的那层「应用程序错误」对话框**（WerFault 弹在屏幕正中、还抢焦点）。
/// 也就是说门禁壳一崩，老板屏幕上就会跳一个错误框——和"门禁窗口不可见"的承诺直接矛盾。
///
/// 做法：UITEST 模式下把三处未处理异常全挂上，**写日志 + 非零退出**，绝不让异常冒到 Windows。
/// </summary>
internal static class CrashGuard
{
    private static string _reportPath = "";

    private static string LogPath => Path.Combine(Path.GetTempPath(), "gta6box-crash.log");

    public static void Install(string? reportPath)
    {
        _reportPath = reportPath ?? "";

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Fatal("AppDomain", e.ExceptionObject as Exception);

        Application.Current.DispatcherUnhandledException += (_, e) =>
        {
            Fatal("Dispatcher", e.Exception);
            e.Handled = true;   // 吞掉：不许冒到 Windows 去弹框
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Fatal("TaskScheduler", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>写报告 + 写崩溃日志 + 非零退出（用 Environment.Exit，确保退出码不被消息循环吞掉）。</summary>
    public static void Fatal(string stage, Exception? ex)
    {
        var text = $"[crash] stage={stage} type={ex?.GetType().Name ?? "unknown"}"
                   + Environment.NewLine + (ex?.Message ?? "(no message)")
                   + Environment.NewLine + (ex?.StackTrace ?? "");
        try { File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + Environment.NewLine); } catch { }
        try
        {
            if (_reportPath.Length > 0)
                File.WriteAllLines(_reportPath, new[]
                {
                    "[gate] 壳在启动/运行期崩溃，已拦截（未经 Windows 错误报告）",
                    text,
                    "RESULT FAIL (1 failed)",
                });
        }
        catch { }
        Environment.ExitCode = 5;
        Environment.Exit(5);
    }
}
