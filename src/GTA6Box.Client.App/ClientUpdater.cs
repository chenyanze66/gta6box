using System.Diagnostics;
using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Client.App;

/// <summary>客户端自身更新：从 manifest.client 判断版本，下载校验后自替换重启。</summary>
public static class ClientUpdater
{
    public static async Task<string?> CheckAsync(string root, string server, Action<string> log,
        CancellationToken ct = default)
    {
        try
        {
            // 客户端 67 MB，服务器上行只有 ~300 KB/s，60 秒根本下不完
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            var json = await http.GetStringAsync(server.TrimEnd('/') + "/api/latest", ct).ConfigureAwait(false);
            var manifest = Manifest.Parse(json);
            var info = manifest.Client;
            if (info is null || string.IsNullOrWhiteSpace(info.Url)) return null;

            if (GTA6Box.Client.Core.GameLauncher.IsRunning())
            {
                log("游戏运行中，跳过客户端自更新");
                return null;
            }
            var current = UpdateClient.ClientVersion;
            if (Compare(info.Version, current) <= 0) return null;

            log("发现客户端新版本 " + info.Version + "（当前 " + current + "）");
            var dir = Path.Combine(root, "data", "update");
            Directory.CreateDirectory(dir);
            var part = Path.Combine(dir, "GTA6Box.new.exe.part");
            var tmp = Path.Combine(dir, "GTA6Box.new.exe");
            if (File.Exists(tmp)) File.Delete(tmp);

            var ident = DeviceIdentity.Load(Path.Combine(root, "data", "device.json"));
            Exception? lastError = null;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    var have = File.Exists(part) ? new FileInfo(part).Length : 0;
                    using var req = new HttpRequestMessage(HttpMethod.Get, info.Url);
                    if (ident is not null)
                    {
                        req.Headers.TryAddWithoutValidation("X-Device-Id", ident.DeviceId);
                        req.Headers.TryAddWithoutValidation("X-Device-Token", ident.Token);
                    }
                    if (have > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);

                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);
                    if (have > 0 && resp.StatusCode != System.Net.HttpStatusCode.PartialContent)
                    {
                        // 服务器不支持续传，从头来
                        if (File.Exists(part)) File.Delete(part);
                        have = 0;
                    }
                    resp.EnsureSuccessStatusCode();
                    await using var fs = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create,
                        FileAccess.Write, FileShare.None, 81920, true);
                    // 逐块读，30 秒没数据就当作断流，退出本次尝试（外层会续传重试）
                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var buf = new byte[81920];
                    while (true)
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        idle.CancelAfter(TimeSpan.FromSeconds(30));
                        int n;
                        try { n = await src.ReadAsync(buf, idle.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new TimeoutException("下载 30 秒没有数据，重试");
                        }
                        if (n == 0) break;
                        await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    }
                    lastError = null;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    log("客户端下载中断（第 " + attempt + " 次）：" + ex.Message + "，续传重试");
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                }
            }
            if (lastError is not null || !File.Exists(part))
                return "客户端更新失败: " + (lastError?.Message ?? "下载未完成");
            if (File.Exists(tmp)) File.Delete(tmp);
            File.Move(part, tmp);

            var len = new FileInfo(tmp).Length;
            if (info.Size > 0 && len != info.Size)
            {
                File.Delete(tmp);
                return "客户端下载大小不符（期望 " + info.Size + "，实际 " + len + "）";
            }
            var hash = await FileHasher.Sha256Async(tmp, ct).ConfigureAwait(false);
            if (!string.Equals(hash, info.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(tmp);
                return "客户端校验失败";
            }

            log("客户端下载完成，准备替换并重启");
            Apply(root, tmp, log);
            return "applied";
        }
        catch (Exception ex)
        {
            return "客户端更新失败: " + ex.Message;
        }
    }

    /// <summary>等自己退出后替换 exe 再拉起来（Windows 不能覆盖正在运行的 exe）。</summary>
    /// <summary>等自己退出后替换 exe 再拉起来（Windows 不能覆盖正在运行的 exe）。</summary>
    private static void Apply(string root, string newExe, Action<string> log)
    {
        var oldExe = Environment.ProcessPath ?? Path.Combine(root, "GTA6Box.exe");
        var script = Path.Combine(Path.GetTempPath(), "gta6box-selfupdate.cmd");
        var logFile = Path.Combine(root, "logs", "update.log");
        try { Directory.CreateDirectory(Path.GetDirectoryName(logFile)!); } catch { }
        // 关键：循环等待旧进程退出（最多 60 秒），移动成功才启动；失败也不删旧 exe
        var body = string.Join("\r\n", new[]
        {
            "@echo off",
            "setlocal",
            "set NEW=" + newExe,
            "set OLD=" + oldExe,
            "set LOG=" + logFile,
            "for /L %%i in (1,1,60) do (",
            "  move /y \"%NEW%\" \"%OLD%\" >nul 2>&1 && goto moved",
            "  ping 127.0.0.1 -n 2 >nul",
            ")",
            "echo %date% %time% 替换失败，60 秒内旧进程未退出 >> \"%LOG%\"",
            "goto start",
            ":moved",
            "echo %date% %time% 客户端已替换为 %~nx0 >> \"%LOG%\"",
            ":start",
            "start \"\" \"%OLD%\" --tray --root \"" + root + "\"",
            "del \"%~f0\"",
        });
        try { File.WriteAllText(script, body, System.Text.Encoding.Default); } catch { }
        try
        {
            var psi = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = "/c \"" + script + "\"",
            };
            Process.Start(psi);
            log("客户端更新：已启动替换脚本，程序即将退出");
        }
        catch (Exception ex) { log("客户端更新：启动替换脚本失败 " + ex.Message); }
        // 立刻退出，让出文件锁；不用 Application.Exit（可能被托盘消息拦）
        Environment.Exit(0);
    }

    private static int Compare(string a, string b)
    {
        static int[] Parts(string v) => v.Split('.')
            .Select(x => int.TryParse(x, out var n) ? n : 0)
            .Concat(new[] { 0, 0, 0, 0 }).Take(4).ToArray();
        var pa = Parts(a);
        var pb = Parts(b);
        for (var i = 0; i < 4; i++)
        {
            if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
        }
        return 0;
    }
}
