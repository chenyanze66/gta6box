using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 启动失败**自动取证上报**（kind=`launch_fail`）。
///
/// 为什么：老板那台 `dev_ec1cf0bc06` 报 `-2005270523`（`0x887A0005` DXGI_ERROR_DEVICE_REMOVED），
/// 但拿不到它的 `play.log`，只能靠推断"显存爆了"——推断错了两次。日志必须自己回来。
///
/// 上报内容：退出码 + 当次 play.log 尾部 200 行 + 关键环境
/// （LARP_MFG_UNLOCKER 实际值、DLSS/Streamline/Agility 版本、驱动版本、实际显存与 budget、GPU 的 PCI 身份）。
/// 全程 try/catch，发不出去只写本地日志，绝不影响壳。
/// </summary>
internal static class LaunchFailReport
{
    /// <summary>上报类型（后台按这个 kind 单独归类）。</summary>
    public const string Kind = "launch_fail";

    /// <summary>
    /// 取证正文：退出码 + 关键环境 + host-env.log 全文 + play.log 尾 200 行 + **play.log.err 尾 400 行**。
    ///
    /// `play.log` 是 play.ps1 自己 Write-Host 的，被 Start-Process 重定向截断，**只有一个启动头**；
    /// 引擎真正的输出（帧率/显存/着色器/崩溃栈）在 `play.log.err`。只读 play.log 等于每次都报个空壳。
    /// </summary>
    public static string BuildSummary(string root, AppPaths paths, int exitCode, string message) =>
        "exit=" + exitCode + Environment.NewLine
        + "message=" + message + Environment.NewLine
        + "==== env ====" + Environment.NewLine + EnvSummary(root, paths) + Environment.NewLine
        + "===== host-env.log =====" + Environment.NewLine + HostEnvText(root, paths) + Environment.NewLine
        + "===== play.log (tail 200) =====" + Environment.NewLine + LogTail(root, paths, "play.log", 200) + Environment.NewLine
        + "===== play.log.err (tail 400) =====" + Environment.NewLine + LogTail(root, paths, "play.log.err", 400);

    public static void Send(string root, int exitCode, string message)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // 门禁/自测一律不上报：门禁会故意走启动失败分支，别把假数据打进生产后台
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GTA6BOX_UITEST")))
                {
                    ClientLog.Append(root, "launch_fail_skip=uitest exit=" + exitCode);
                    return;
                }

                var paths = new AppPaths(root);
                var id = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
                if (string.IsNullOrEmpty(id.DeviceId) || string.IsNullOrEmpty(id.Token))
                {
                    ClientLog.Append(root, "launch_fail_skip=no_device");
                    return;
                }

                var cfg = AppConfig.Load(root);
                var summary = BuildSummary(root, paths, exitCode, message);

                using var api = new ApiClient(cfg.Server, TimeSpan.FromSeconds(25));
                await api.ReportAsync(id.DeviceId, id.Token, Kind, null, false,
                    "exit=" + exitCode, CancellationToken.None, summary,
                    UpdateClient.ClientVersion, paths.ReadCurrent()).ConfigureAwait(false);

                ClientLog.Append(root, "launch_fail_sent exit=" + exitCode);
            }
            catch (Exception ex)
            {
                try { ClientLog.Append(root, "launch_fail_failed " + ex.GetType().Name); } catch { }
            }
        });
    }

    /// <summary>关键环境一行一项，全部 ASCII（日志/上报都按 ASCII 读）。</summary>
    private static string EnvSummary(string root, AppPaths paths)
    {
        var sb = new StringBuilder();
        void Add(string k, string v) => sb.Append(k).Append('=').Append(v).Append(Environment.NewLine);

        // GPU：PCI 身份（卡名可能是改过的，只作为展示放在最后）
        try
        {
            var pci = GpuPci.Read();
            if (pci is null) Add("gpu_pci", "(unread)");
            else
            {
                Add("gpu_pci", "ven=0x" + pci.VenId.ToString("X4") + "&dev=0x" + pci.DevId.ToString("X4"));
                Add("gpu_arch", pci.Arch.ToString());
                Add("gpu_name", pci.DriverName);
                Add("gpu_name_mismatch", pci.NameMismatch ? "1" : "0");
            }
        }
        catch { Add("gpu_pci", "(error)"); }

        // 显存与档位
        try
        {
            var hw = HardwareDetect.Load(root) ?? HardwareDetect.Detect(root);
            Add("vram_mb", hw.VramMb.ToString());
            var tier = GTA6Box.Client.Core.VramProfile.For(hw.VramMb);
            Add("tier", tier.Code);
            Add("output", GTA6Box.Client.Core.VramProfile.OutputPairFor(tier, hw.Width, hw.Height));
        }
        catch { Add("vram_mb", "(error)"); }

        // MFG 解锁器的**实际**值（这是崩溃最可疑的一项）。
        // 文件不在也必须出一行——取证时"没设"和"没读到"必须分得开，否则又会变成"没有证据只能推断"。
        try
        {
            var mfg = "(no_overrides_file)";
            var cacheGb = "(no_overrides_file)";
            var ov = Path.Combine(paths.DataDir, "launch-overrides.json");
            if (File.Exists(ov))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ov));
                    mfg = doc.RootElement.TryGetProperty("env_LARP_MFG_UNLOCKER", out var v) ? v.ToString() : "(unset)";
                    cacheGb = doc.RootElement.TryGetProperty("env_LARP_DSTORAGE_CACHE_GB", out var c) ? c.ToString() : "(unset)";
                }
                catch { mfg = "(parse_error)"; cacheGb = "(parse_error)"; }
            }
            Add("env_LARP_MFG_UNLOCKER", mfg);
            Add("env_LARP_DSTORAGE_CACHE_GB", cacheGb);
        }
        catch { Add("env_LARP_MFG_UNLOCKER", "(error)"); }

        // 组件版本（磁盘上真实文件版本）
        var install = RuntimeSetup.InstallRoot(root);
        Add("dll_dlss", FileVersion(Path.Combine(install, "nvngx_dlss.dll")));
        Add("dll_dlss_fg", FileVersion(Path.Combine(install, "nvngx_dlssg.dll")));
        Add("dll_streamline", FileVersion(Path.Combine(install, "nvidia-sdk", "Streamline", "bin", "x64", "sl.interposer.dll")));
        Add("dll_d3d12core", FileVersion(Path.Combine(install, "D3D12", "D3D12Core.dll")));

        // 驱动版本
        Add("driver", NvidiaDriverVersion());
        Add("os", Environment.OSVersion.VersionString);
        return sb.ToString();
    }

    private static string FileVersion(string path)
    {
        try
        {
            if (!File.Exists(path)) return "(missing)";
            var v = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(v.FileVersion) ? "(empty)" : v.FileVersion;
        }
        catch { return "(error)"; }
    }

    private static string NvidiaDriverVersion()
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            psi.ArgumentList.Add("--query-gpu=driver_version");
            psi.ArgumentList.Add("--format=csv,noheader");
            using var p = Process.Start(psi);
            if (p is null) return "(no nvidia-smi)";
            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(4000);
            var first = text.Split('\n')[0].Trim();
            return first.Length == 0 ? "(empty)" : first;
        }
        catch { return "(error)"; }
    }

    /// <summary>
    /// 运行环境日志文件路径：`versions\<当前版本>\logs\<name>`，退 `root\logs\<name>`。
    /// 版本号从 `paths.ReadCurrent()` 取，**不硬编**（版本随发版变）。
    /// </summary>
    private static string? LogPathOf(string root, AppPaths paths, string name)
    {
        try
        {
            var ver = paths.ReadCurrent() ?? "";
            if (ver.Length > 0)
            {
                var p = Path.Combine(root, "versions", ver, "logs", name);
                if (File.Exists(p)) return p;
            }
            var q = Path.Combine(root, "logs", name);
            if (File.Exists(q)) return q;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// `host-env.log` 全文（三四行，不截断）。
    /// **缺失与读失败必须分得开**：返回 `(missing)` / `(empty)` / `(read_error Xxx)`
    /// —— 否则下次看到空白就分不清是"HAGS 没读出来"还是"文件根本没生成"。
    /// </summary>
    private static string HostEnvText(string root, AppPaths paths)
    {
        try
        {
            var f = LogPathOf(root, paths, "host-env.log");
            if (f is null) return "host-env.log=(missing)";
            var lines = File.ReadAllLines(f);
            if (lines.Length == 0) return "host-env.log=(empty)";
            return string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex) { return "host-env.log=(read_error " + ex.GetType().Name + ")"; }
    }

    /// <summary>
    /// 共享读：引擎/启动器**正在写**这个文件时，普通 `File.ReadAllLines` 会抛 IOException。
    /// 崩溃取证恰恰发生在文件还被持有的时候——实测 `play.log.err` 读不了就是这个原因。
    /// </summary>
    private static string ReadSharedText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }

    /// <summary>
    /// 剥 ANSI 颜色/控制序列。`play.log.err` 里带 `ESC[2m`、`ESC[0m` 这类，后台详情页会全是乱码还费带宽。
    /// 三种都剥：标准 CSI、字符集选择、以及 ESC 被日志系统吞掉后剩下的裸 `[32m`。
    /// </summary>
    public static string StripAnsi(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        s = System.Text.RegularExpressions.Regex.Replace(s, "\u001B\\[[0-9;?]*[ -/]*[@-~]", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, "\u001B[()][A-Za-z0-9]", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, "\\[[0-9]{1,2}(?:;[0-9]{1,2})*m", "");
        return s.Replace('\u001B', ' ');
    }

    /// <summary>
    /// 取某个日志的尾部 n 行。顺序按"先剥 ANSI 再截尾"：截在半个转义序列上会留下碎片。
    /// 缺失/空/读失败三态分开（`(missing)` / `(empty)` / `(read_error Xxx)`）。
    /// </summary>
    private static string LogTail(string root, AppPaths paths, string name, int n)
    {
        try
        {
            var f = LogPathOf(root, paths, name);
            if (f is null) return name + "=(missing)";
            var text = StripAnsi(ReadSharedText(f));
            if (text.Length == 0) return name + "=(empty)";
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var take = lines.Length <= n ? lines : lines[^n..];
            return "(" + f.Replace(root, "<root>") + ")" + Environment.NewLine + string.Join(Environment.NewLine, take);
        }
        catch (Exception ex) { return name + "=(read_error " + ex.GetType().Name + ")"; }
    }
}
