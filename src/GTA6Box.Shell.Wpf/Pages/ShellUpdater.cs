using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 壳自动替换（方案见 output/壳自动替换方案.md §0 定稿版）。
///
/// 铁律三条，代码里不许为了简化而挪动：
/// 1. **备份永远在替换之前**——备份失败就不替换，任何失败路径都不允许"没有壳可跑"；
/// 2. **下载在运行期、替换在用户正常退出时**——运行期只落 pending 标记，绝不打断用户；
/// 3. **用户一直不退出就不替换**——壳晚一天更新没有后果，不做强制退出换壳。
///
/// 本类只做"决策与文件操作"，不起界面、不弹窗；替换器是 %TEMP% 里临时生成的批处理（用完自删）。
/// </summary>
public static class ShellUpdater
{
    public sealed record Pending(string Path, string Sha256, string Version, string At);

    public enum SwapOutcome { Ok, ShaMismatch, NoVariant, VerifyFailed, BackupFailed }

    /// <summary>测试用：把替换器工作目录指到独立沙箱，别和生产共用 %TEMP%\gta6box-shell（并发会互相踩）。</summary>
    internal static string? TempDirOverride;
    /// <summary>进程级沙箱：GTA6BOX_SHELL_TEMP_DIR 把替换器临时目录（gtaswap.log / gtaswap.handled / 下载件）指到独立目录，不碰共享的 %TEMP%\gta6box-shell。</summary>
    private static string TempDir => TempDirOverride
        ?? (Environment.GetEnvironmentVariable("GTA6BOX_SHELL_TEMP_DIR") is { Length: > 0 } d
            ? d
            : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gta6box-shell"));
    private static string SwapLogPath => System.IO.Path.Combine(TempDir, "gtaswap.log");
    /// <summary>日志已处理标记：**不删 gtaswap.log**（它是熔断唯一输入），靠这个标记避免重复上报。</summary>
    private static string HandledPath => System.IO.Path.Combine(TempDir, "gtaswap.handled");

    public static string PendingPath(string root) => System.IO.Path.Combine(root, "data", "shell-pending.json");
    public static string FallbackPath(string root) => System.IO.Path.Combine(root, "data", "shell-fallback.jsonl");

    public static string Sha256Of(string file)
    {
        try
        {
            using var fs = File.OpenRead(file);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        }
        catch { return ""; }
    }

    // ── 1. 运行期：下载（外部完成）→ 校验 → 只写标记 ─────────────────────
    /// <summary>
    /// 运行期落标记：校验 sha256 通过才写；不通过返回 false，**不写标记、不打扰界面**。
    /// </summary>
    public static bool StagePending(string root, string downloadedExe, string expectedSha, string version)
    {
        // 三个失败出口都必须留痕：静默返回正是"功能没接上却看不出来"的根源（门禁静默 exit 0 的同款病）
        if (!File.Exists(downloadedExe)) { ClientLogOnce(root, "stage_skip=no_file path=" + downloadedExe); return false; }
        var actual = Sha256Of(downloadedExe);
        if (actual.Length == 0) { ClientLogOnce(root, "stage_skip=sha_empty path=" + downloadedExe); return false; }
        if (!string.Equals(actual, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            ClientLogOnce(root, "stage_skip=sha_mismatch actual=" + actual + " expected=" + expectedSha);
            Report(root, "sha_mismatch");
            return false;
        }
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PendingPath(root))!);
            File.WriteAllText(PendingPath(root), JsonSerializer.Serialize(
                new Pending(downloadedExe, actual, version, DateTime.Now.ToString("s"))));
            ClientLogOnce(root, "stage_ok sha=" + actual + " ver=" + version);
            return true;
        }
        catch (Exception ex)
        {
            ClientLogOnce(root, "stage_skip=write_error:" + ex.GetType().Name);
            return false;
        }
    }

    public static Pending? ReadPending(string root)
    {
        try
        {
            var p = PendingPath(root);
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<Pending>(File.ReadAllText(p));
        }
        catch { return null; }
    }

    public static void ClearPending(string root)
    {
        try { File.Delete(PendingPath(root)); } catch { }
    }

    /// <summary>作废 pending 标记（撤灰度/期望为空/目标变了时用），有真正删除才留痕。</summary>
    public static void InvalidatePending(string root, string reason)
    {
        try
        {
            if (!File.Exists(PendingPath(root))) return;
            ClearPending(root);
            Log(root, "shell_pending_cleared reason=" + reason);
        }
        catch { }
    }

    /// <summary>命中规则：服务端分桶命中 **AND** 本地开关开。两条件缺一不更新。</summary>
    public static bool ShouldUpdate(bool serverHit, bool localSwitchOn) => serverHit && localSwitchOn;

    /// <summary>
    /// 服务端壳灰度命中判定，**与服务端 app.py 同一算法**：
    /// allowlist 含本机 → 命中；mode=all → 命中；mode=percent 且分桶 &lt; percent → 命中。
    /// wpf_rollout 缺失 / mode 不认识 / percent&lt;=0 → **不命中**（缺失即 0%，不当默认放行）。
    /// </summary>
    public static bool WpfRolloutHit(JsonElement rollout, string deviceId)
    {
        if (rollout.ValueKind != JsonValueKind.Object) return false;
        if (rollout.TryGetProperty("allowlist", out var al) && al.ValueKind == JsonValueKind.Array)
            foreach (var e in al.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String &&
                    string.Equals(e.GetString(), deviceId, StringComparison.OrdinalIgnoreCase))
                    return true;
        var mode = rollout.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String
            ? (m.GetString() ?? "").Trim().ToLowerInvariant() : "";
        if (mode == "all") return true;
        if (mode != "percent") return false;
        var pct = rollout.TryGetProperty("percent", out var p) && p.ValueKind == JsonValueKind.Number
            ? p.GetInt32() : 0;
        if (pct <= 0) return false;
        return BucketOf(deviceId) < pct;
    }

    /// <summary>分桶：int(sha256(device_id)[:8], 16) % 100，与服务端同式。空 id 落 100（不命中任何档）。</summary>
    public static int BucketOf(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return 100;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(deviceId));
        var hex8 = Convert.ToHexString(hash)[..8];
        return (int)(Convert.ToInt64(hex8, 16) % 100);
    }

    /// <summary>manifest 的 url 可能是相对路径（/c/xxx.exe），按 API base 拼绝对地址。</summary>
    public static string AbsUrl(string baseUrl, string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return url;
        return (baseUrl ?? "").TrimEnd('/') + "/" + url.TrimStart('/');
    }

    /// <summary>无条件追加一行到 logs\shell-update.log（不同文去重，供"这次到底走了哪条路"取证）。</summary>
    public static void Log(string root, string line)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.Combine(root, "logs"));
            File.AppendAllText(System.IO.Path.Combine(root, "logs", "shell-update.log"),
                DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") + " " + line + Environment.NewLine);
        }
        catch { }
    }

    /// <summary>门禁/断言用：读 shell-update.log 末 n 行。</summary>
    public static string[] LogTailForTest(string root, int n = 200)
    {
        try
        {
            var p = System.IO.Path.Combine(root, "logs", "shell-update.log");
            if (!File.Exists(p)) return Array.Empty<string>();
            var all = File.ReadAllLines(p);
            return all.Length <= n ? all : all[^n..];
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>
    /// **运行期真实入口**：命中规则通过后下载壳并发落 pending 标记（不碰界面、不退出）。
    /// url 或 sha 缺失就记一行日志返回 false——宁可这轮不更新，也不猜 sha。
    /// </summary>
    public static bool TryFromLatest(string root, bool serverHit, bool localSwitchOn,
        string? shellUrl, string? expectedSha, string version = "")
    {
        // 本次不再命中灰度（被撤销/未命中）、本地开关关闭、或服务端没有给期望 SHA：
        // 旧 pending 已经不能代表最新目标，必须先作废，避免退出时把旧壳装上去。
        if (!serverHit) { InvalidatePending(root, "not_hit"); return false; }
        if (!localSwitchOn) { InvalidatePending(root, "local_switch_off"); return false; }
        if (string.IsNullOrWhiteSpace(expectedSha))
        {
            InvalidatePending(root, "expected_empty");
            ClientLogOnce(root, "shell_update_skipped=no_url_or_sha");
            return false;
        }
        if (string.IsNullOrWhiteSpace(shellUrl))
        {
            ClientLogOnce(root, "shell_update_skipped=no_url_or_sha");
            return false;
        }

        // 已经有 pending 且文件还在、自身 sha 对得上，并且与**本次最新期望**的版本/SHA 一致
        // → **别再下一遍**；否则作废旧标记并重下，不能把旧版本留到退出时安装。
        // 自动检查是每 5 分钟一次，下载 148MB 要 6–12 分钟，不拦就会反复下一整包、把用户带宽打满。
        try
        {
            var existing = ReadPending(root);
            if (existing is not null)
            {
                bool sameTarget = string.Equals(existing.Sha256, expectedSha, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existing.Version ?? "", version ?? "", StringComparison.OrdinalIgnoreCase);
                bool fileOk = sameTarget && File.Exists(existing.Path) &&
                    string.Equals(Sha256Of(existing.Path), existing.Sha256, StringComparison.OrdinalIgnoreCase);
                if (fileOk)
                {
                    Log(root, "shell_stage_skip=pending_exists ver=" + existing.Version);
                    return true;
                }
                Log(root, "shell_pending_cleared reason=" + (sameTarget ? "pending_file_invalid" : "target_mismatch")
                    + " old_ver=" + existing.Version + " new_ver=" + version);
                ClearPending(root);
            }
        }
        catch { }

        try
        {
            Directory.CreateDirectory(TempDir);
            var dst = System.IO.Path.Combine(TempDir, "GTA6Box.exe.new");
            // 下载阶段必须有日志：真机上"没有日志"被当成"没触发"，实际它正在下 148MB（实测 18MB 时被当成没动）
            Log(root, "shell_download_begin ver=" + version + " url=" + shellUrl);
            using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            using (var resp = http.GetAsync(shellUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                if (!resp.IsSuccessStatusCode)
                {
                    Log(root, "shell_download_fail status=" + (int)resp.StatusCode);
                    Report(root, "download_failed");
                    return false;
                }
                using var fs = File.Create(dst);
                resp.Content.CopyToAsync(fs).GetAwaiter().GetResult();
            }
            try
            {
                var len = new FileInfo(dst).Length;
                Log(root, "shell_download_done bytes=" + len);
            }
            catch { }
            // 校验交给 StagePending（统一一处，别自己再算一遍）
            return StagePending(root, dst, expectedSha, version);
        }
        catch (Exception dlEx)
        {
            Log(root, "shell_download_fail error=" + dlEx.GetType().Name);
            Report(root, "download_failed");
            return false;
        }
    }

    /// <summary>
    /// 自测/门禁用：本地起一个 HttpListener 把"新壳"通过 HTTP 提供出去，然后走**真实**的
    /// `TryFromLatest`（命中规则 → 下载 → sha 校验 → 落 pending 整条链）。
    /// 不直接调 `StagePending`——那正是上一轮"库写好了但没接线"漏掉的地方。
    /// </summary>
    public static bool ServeAndStage(string root, string filePath, string expectedSha, string version = "test")
    {
        if (!File.Exists(filePath)) { ClientLogOnce(root, "serve_skip=no_file"); return false; }
        var listener = new System.Net.HttpListener();
        int port;
        try
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start(); port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
        }
        catch (Exception ex) { ClientLogOnce(root, "serve_skip=listener:" + ex.GetType().Name); return false; }

        var serve = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                var ctx = await listener.GetContextAsync().ConfigureAwait(false);
                var bytes = File.ReadAllBytes(filePath);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                ctx.Response.Close();
            }
            catch { }
        });

        try
        {
            return TryFromLatest(root, serverHit: true, localSwitchOn: true,
                shellUrl: $"http://127.0.0.1:{port}/shell.exe", expectedSha: expectedSha, version: version);
        }
        finally
        {
            try { listener.Stop(); listener.Close(); } catch { }
            try { serve.Wait(3000); } catch { }
        }
    }

    private static void ClientLogOnce(string root, string line)    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.Combine(root, "logs"));
            var p = System.IO.Path.Combine(root, "logs", "shell-update.log");
            var text = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") + " " + line + Environment.NewLine;
            if (!File.Exists(p) || !File.ReadAllText(p).Contains(line)) File.AppendAllText(p, text);
        }
        catch { }
    }


    // ── 2. 失败上报（四种 detail）─────────────────────────────────────
    /// <summary>detail 取值：sha_mismatch / no_variant / boot_timeout / crash，或 RESULT FAIL 后的真实原因（backup_failed / revert_done / revert_failed 等）。</summary>
    public static void Report(string root, string detail)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FallbackPath(root))!);
            File.AppendAllText(FallbackPath(root),
                JsonSerializer.Serialize(new { kind = "shell_fallback", detail, at = DateTime.Now.ToString("s") }) + Environment.NewLine);
        }
        catch (Exception ex)
        {
            // 上报本身失败也必须留痕，否则"失败没人知道"
            ClientLogOnce(root, "report_failed:" + ex.GetType().Name + " detail=" + detail);
        }
    }

    // ── 3. 退出时：生成批处理并交棒（替换器 = %TEMP% 下的批处理）────────────
    /// <summary>
    /// 生成 swap.bat 并启动。批处理每步写 %TEMP%\gta6box-shell\gtaswap.log（纯 ASCII，末行 RESULT OK/FAIL）。
    /// 返回 false 表示没生成（例如 pending 失效），调用方照常退出即可。
    /// </summary>
    public static bool LaunchSwapper(string root, string targetExe, bool launchShell = true)
    {
        var pending = ReadPending(root);
        if (pending is null) return false;
        if (!File.Exists(pending.Path)) { ClearPending(root); return false; }
        if (!string.Equals(Sha256Of(pending.Path), pending.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            Report(root, "sha_mismatch");
            ClearPending(root);
            return false;
        }

        try
        {
            // 批处理里的 copy/move/start 一律用绝对路径，不依赖 cmd 当前目录。
            targetExe = System.IO.Path.GetFullPath(targetExe);
            var pendingPath = System.IO.Path.GetFullPath(pending.Path);
            Directory.CreateDirectory(TempDir);
            try { File.Delete(SwapLogPath); } catch { }
            try { File.Delete(HandledPath); } catch { }
            var bat = System.IO.Path.Combine(TempDir, "swap.bat");
            var backupDir = System.IO.Path.Combine(root, "backup");
            Directory.CreateDirectory(backupDir);
            var backup = System.IO.Path.GetFullPath(System.IO.Path.Combine(backupDir, "shell-pending-swap.exe"));

            // 每一步都用**绝对路径直写**日志，不用 `set LOG=...`：真机端到端里那种写法整份日志
            // 一行都没出来（目录在、文件空），导致 CleanupOnStart 永远读不到末行，
            // boot_timeout / crash 两种 shell_fallback 实际是死的（熔断指标少一半）。
            string L(string s) => "echo " + s + " >> \"" + SwapLogPath + "\"";
            var lines = new List<string>
            {
                "@echo off",
                // 父目录必须自己兜：真机端到端里那个目录被别人清掉过一次，cmd 不会自动建目录，
                // 结果 bat 照跑、备份和替换都成功，但每一条 >> 日志全写失败（P1-A 就是这么来的）。
                "if not exist \"" + TempDir + "\" mkdir \"" + TempDir + "\" >nul 2>&1",
                L("STEP start"),
                // ① 先确认全机没有别的壳进程（老板要"只有一个"）；杀不掉就放弃，旧壳保留
                "taskkill /F /IM GTA6Box.exe >nul 2>&1",
                "taskkill /F /IM gta6box-shell.exe >nul 2>&1",
                "taskkill /F /IM gta6box-shell-wpf.exe >nul 2>&1",
                "timeout /t 3 /nobreak >nul",
                // ② 备份永远在替换之前：备份失败 = 不替换
                "copy /y \"" + targetExe + "\" \"" + backup + "\" >nul 2>&1",
                "if errorlevel 1 ( " + L("RESULT FAIL backup_failed") + " & exit /b 3 )",
                L("STEP backup_done"),
                // ③ 同名替换
                "move /y \"" + pendingPath + "\" \"" + targetExe + "\" >nul 2>&1",
                "if errorlevel 1 ( " + L("RESULT FAIL no_variant") + " & exit /b 4 )",
                L("STEP move_done"),
            };
            // ④ 起新壳（断言里可以关掉，避免验日志时真弹一个窗口；生产恒为 true）
            var exeName = System.IO.Path.GetFileName(targetExe);
            // launchShell=false 只跳过「启动 + 探活」，探活/回滚代码仍写进 bat 供断言检查文本，
            // 但运行流用 goto 绕过它，保持 ShellSwapLogAssert 的免启动直通语义。
            if (!launchShell) lines.Add("goto swap_verify_ok");
            // 先标探活中：新壳启动后会读 gtaswap.log，见到这个中间态不能误报 crash。
            lines.Add(L("STEP verify_pending"));
            if (launchShell) lines.Add("start \"\" \"" + targetExe + "\"");
            // start 成功不等于新壳能起来：等 5 秒再按进程名探活。
            // timeout 在无控制台/输入被重定向时会立即失败，用 ping 兜底保证真的等够 5 秒。
            lines.Add("timeout /t 5 /nobreak >nul 2>&1 || ping -n 6 127.0.0.1 >nul");
            lines.Add("tasklist /FI \"IMAGENAME eq " + exeName + "\" | find /I \"" + exeName + "\" >nul");
            lines.Add("if errorlevel 1 goto swap_revert");
            lines.Add(":swap_verify_ok");
            lines.Add(L("STEP verify_done"));
            lines.Add(L("RESULT OK"));
            lines.Add("del \"%~f0\" >nul 2>&1");
            lines.Add("exit /b 0");
            // 探活失败：把替换前的备份覆盖回目标；如实记录回滚成功还是失败。
            lines.Add(":swap_revert");
            lines.Add("copy /y \"" + backup + "\" \"" + targetExe + "\" >nul 2>&1");
            lines.Add("if errorlevel 1 goto swap_revert_failed");
            lines.Add(L("RESULT FAIL revert_done"));
            lines.Add("exit /b 5");
            lines.Add(":swap_revert_failed");
            lines.Add(L("RESULT FAIL revert_failed"));
            lines.Add("exit /b 6");

            File.WriteAllLines(bat, lines, new UTF8Encoding(false));   // 纯 ASCII 内容
            // 先留一份 bat 副本再执行：失败时有真实内容可查，不靠猜
            try
            {
                Directory.CreateDirectory(System.IO.Path.Combine(root, "logs"));
                File.Copy(bat, System.IO.Path.Combine(root, "logs",
                    "swap-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff") + ".bat"), true);
            }
            catch { }
            var psi = new ProcessStartInfo("cmd.exe", "/c \"" + bat + "\"")
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }

    /// <summary>测试用：读出刚生成的 swap.bat 文本（不存在返回空串）。</summary>
    public static string SwapBatText()
    {
        try
        {
            var bat = System.IO.Path.Combine(TempDir, "swap.bat");
            return File.Exists(bat) ? File.ReadAllText(bat) : "";
        }
        catch { return ""; }
    }

    /// <summary>测试用：替换日志路径。</summary>
    public static string SwapLogFileForTest => SwapLogPath;

    /// <summary>测试用：清掉替换日志与"已处理"标记（模拟"这一轮还没换过壳"）。</summary>
    public static void ResetSwapLogForTest()
    {
        try { File.Delete(SwapLogPath); } catch { }
        try { File.Delete(HandledPath); } catch { }
    }

    // ── 4. 启动期：清残留 + 读日志回写 ─────────────────────────────
    /// <summary>
    /// 启动时调用。返回 null = 一切正常；非 null = 上一次替换的失败原因（detail），
    /// 调用方据此写 shell_fallback 并在界面给一行可见提示，**禁止静默**。
    /// </summary>
    public static string? CleanupOnStart(string root)
    {
        // 残留清理：只清"本次启动之前就存在"的 .new / .part，且**跳过 pending 记录里的那个文件**。
        // 老写法无脑清 root 顶层 *.new，只要将来有人把 pending 目标放进 root 就会把要用的文件删掉，
        // 旧壳 ClientUpdater 的 .new 也在安装根，两条链路并存时会互相清——碰巧安全不算设计安全。
        try
        {
            var pendingExe = ReadPending(root)?.Path ?? "";
            DateTime startedAt;
            try { startedAt = Process.GetCurrentProcess().StartTime; }
            catch { startedAt = DateTime.Now; }
            foreach (var pat in new[] { "*.new", "*.part" })
            {
                foreach (var f in Directory.GetFiles(root, pat, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (pendingExe.Length > 0 &&
                            string.Equals(Path.GetFullPath(f), Path.GetFullPath(pendingExe), StringComparison.OrdinalIgnoreCase))
                        {
                            Log(root, "cleanup_skip=pending path=" + f);
                            continue;
                        }
                        if (File.GetLastWriteTime(f) >= startedAt)
                        {
                            Log(root, "cleanup_skip=fresh path=" + f);
                            continue;
                        }
                        File.Delete(f);
                        Log(root, "cleanup_removed path=" + Path.GetFileName(f));
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex) { Log(root, "cleanup_error=" + ex.GetType().Name); }

        string? detail = null;
        bool sawSwapLog = false;
        try
        {
            if (File.Exists(SwapLogPath))
            {
                // **不删 gtaswap.log**：它是熔断（boot_timeout / crash）唯一的输入，
                // 删掉等于自己把证据抹掉；改用 handled 标记记住"这份日志已处理过"，
                // 所以"再启动一次壳"也能读到它，且不会被重复上报。
                var stamp = File.GetLastWriteTimeUtc(SwapLogPath).Ticks.ToString();
                var handled = "";
                try { handled = File.Exists(HandledPath) ? File.ReadAllText(HandledPath).Trim() : ""; } catch { }
                if (handled != stamp)
                {
                    var all = File.ReadAllLines(SwapLogPath);
                    var last = all.LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
                    // 新壳已被 start 拉起、替换器仍在 5 秒探活窗口内：这份日志还没到终态，
                    // 不能当失败处理（否则每次成功换壳的新进程都会误报一次 crash / 清 pending）。
                    if (string.Equals(last, "STEP verify_pending", StringComparison.OrdinalIgnoreCase))
                    {
                        Log(root, "swap_log_pending last=" + last);
                    }
                    else
                    {
                        sawSwapLog = true;
                        if (!last.StartsWith("RESULT OK", StringComparison.OrdinalIgnoreCase))
                        {
                            // 原样记录 RESULT FAIL 后面的真实原因；没有该标记的残缺日志仍归 crash。
                            const string failMark = "RESULT FAIL";
                            var failAt = last.IndexOf(failMark, StringComparison.OrdinalIgnoreCase);
                            var reason = failAt >= 0 ? last[(failAt + failMark.Length)..].Trim() : "";
                            detail = reason.Length > 0 ? reason : "crash";
                            // 归档日志便于回溯
                            try
                            {
                                Directory.CreateDirectory(System.IO.Path.Combine(root, "logs"));
                                File.Copy(SwapLogPath, System.IO.Path.Combine(root, "logs",
                                    "gtaswap-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log"), true);
                            }
                            catch { }
                        }
                        try { File.WriteAllText(HandledPath, stamp); } catch { }
                        Log(root, "swap_log_handled last=" + (last.Length == 0 ? "(empty)" : last));
                    }
                }
                else Log(root, "swap_log_already_handled");
            }
        }
        catch { }
        if (detail is not null) Report(root, detail);

        // **只有真读到过替换日志才清 pending**：没有日志说明这次根本没换过壳。
        // 无条件清会吞掉"已下载好、等用户退出"的更新——用户在下完到退出这段里崩溃重启一次，
        // 更新就静默丢失且永远查不到（真机端到端第一次就是这么被自己清掉的）。
        if (sawSwapLog) ClearPending(root);
        else Log(root, "cleanup_keep_pending=no_swap_log");
        return detail;
    }

    /// <summary>
    /// 纯决策核心（门禁直接调，不依赖真起进程）：
    /// 备份 → 替换 → 验证；验证失败或备份失败都**把备份放回去**。
    /// </summary>
    public static SwapOutcome TrySwap(string targetExe, string newExe, string backupDir, Func<bool> verify)
    {
        try
        {
            if (!File.Exists(newExe)) return SwapOutcome.NoVariant;
            Directory.CreateDirectory(backupDir);
            var backup = System.IO.Path.Combine(backupDir, "shell-before-swap-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".exe");
            File.Copy(targetExe, backup, true);              // 备份失败会抛 → BackupFailed
            try
            {
                File.Copy(newExe, targetExe, true);          // 同名替换
            }
            catch { return SwapOutcome.NoVariant; }           // 被占用：旧壳未被破坏

            bool ok;
            try { ok = verify(); } catch { ok = false; }
            if (!ok)
            {
                try { File.Copy(backup, targetExe, true); } catch { }
                return SwapOutcome.VerifyFailed;
            }
            return SwapOutcome.Ok;
        }
        catch (IOException) { return SwapOutcome.BackupFailed; }
        catch { return SwapOutcome.BackupFailed; }
    }
}
