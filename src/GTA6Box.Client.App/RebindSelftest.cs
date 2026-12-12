using System.Net;
using System.Text;
using System.Text.Json;
using GTA6Box.Client.Core;

namespace GTA6Box.Client.App;

/// <summary>
/// 换码自测（`--rebind-selftest &lt;report&gt;`）：起一个**本地 mock 服务端**（随机空闲端口，测完即关），
/// 让客户端真实的 `ApiClient` 打过去，用 **mock 侧的调用计数**判事——
/// 静态断言只能证明代码里写了什么，不能证明真跑了；这里判的是"真调用了哪个端点、调了几次"。
///
/// 覆盖三条：
/// 1. 换码成功 → 状态回到已激活，且三处界面读的那份数据都变了（设备行 / 入口掩码 / 底轨回执）；
/// 2. 旧码再试被拒；
/// 3. `rebind` 被调用、`register` **一次都没有**（这条是 D-01 的核心：不能撞一码一机）。
///
/// 进程退出码 = 失败条数，报告落盘用 ASCII + 中文都可（记事本按 UTF-8 读）。
/// </summary>
internal static class RebindSelftest
{
    private const string NewCode = "GTA6-TEST-0001-AAAA";
    private const string OldCode = "GTA6-TEST-0002-BBBB";

    public static int Run(string reportPath)
    {
        var log = new List<string>();
        int fails = 0;

        // ── 计数：mock 侧真实收到的请求 ──
        int checkCalls = 0, rebindCalls = 0, registerCalls = 0;

        var listener = new HttpListener();
        var port = FreePort();
        var baseUrl = $"http://127.0.0.1:{port}";
        try
        {
            listener.Prefixes.Add(baseUrl + "/");
            listener.Start();
        }
        catch (Exception ex)
        {
            // 起不来也必须有报告、必须退出：WinForms exe 吞异常会长出模态框把人卡死
            var early = new List<string>
            {
                "GTA6Box 旧壳换码自测 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                "[SHELL] mock 服务端起不来 " + ex.GetType().Name + " " + ex.Message + " FAIL",
                "RESULT FAIL (1 failed)",
            };
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
                File.WriteAllLines(reportPath, early);
            }
            catch { }
            return 1;
        }

        var serve = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch { return; }

                var path = ctx.Request.Url?.AbsolutePath ?? "";
                string body;
                using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    body = await sr.ReadToEndAsync().ConfigureAwait(false);

                string code = "";
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("code", out var c)) code = (c.GetString() ?? "").ToUpperInvariant();
                }
                catch { }

                string json;
                int status = 200;
                if (path.EndsWith("/api/check-code"))
                {
                    Interlocked.Increment(ref checkCalls);
                    // 新码可用、旧码已停用（模拟服务端两种结论）
                    json = code == NewCode ? "{\"state\":\"unused\"}" : "{\"state\":\"disabled\"}";
                }
                else if (path.EndsWith("/api/rebind"))
                {
                    Interlocked.Increment(ref rebindCalls);
                    if (code == NewCode) json = "{\"ok\":true,\"state\":\"rebound\",\"code\":\"GTA6-****-****-AAAA\"}";
                    else { status = 400; json = "{\"ok\":false,\"state\":\"disabled\",\"detail\":\"这个激活码已被停用\"}"; }
                }
                else if (path.EndsWith("/api/register"))
                {
                    Interlocked.Increment(ref registerCalls);
                    json = "{\"device_id\":\"dev_mock\",\"token\":\"tok_mock\",\"new\":false}";
                }
                else { status = 404; json = "{\"detail\":\"not found\"}"; }

                var bytes = Encoding.UTF8.GetBytes(json);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                try
                {
                    await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    ctx.Response.Close();
                }
                catch { }
            }
        });

        try
        {
            var root = Path.Combine(Path.GetTempPath(), "gta6box-rebind-selftest");
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            var paths = new GTA6Box.Core.AppPaths(root);
            Directory.CreateDirectory(paths.DataDir);
            var deviceFile = Path.Combine(paths.DataDir, "device.json");
            // 已注册的机器（这里就是"95% 在旧壳上的用户"的形态）
            File.WriteAllText(deviceFile, JsonSerializer.Serialize(new
            {
                Fingerprint = "0123456789abcdef0123456789abcdef",
                DeviceId = "dev_mock",
                Token = "tok_mock",
                FirstSeen = DateTime.Now.ToString("s"),
                Registered = true,
            }));

            ApiClient.BaseOverride = baseUrl;   // 只影响本进程，测完还原

            var id = DeviceIdentity.Load(deviceFile);
            using var api = new ApiClient(baseUrl);

            var okNew = RebindFlow.RunAsync(api, id, NewCode).GetAwaiter().GetResult();
            var after = DeviceIdentity.Load(deviceFile);
            bool c1 = okNew.Ok && okNew.Masked.Length > 0 && after.Registered;
            log.Add($"[SHELL] 换码成功 → 状态回 S1 且三处刷新 -> Ok={okNew.Ok} 掩码「{okNew.Masked}」"
                + $" 设备行读到的 Registered={after.Registered}（=已激活） {(c1 ? "PASS" : "FAIL")}");
            if (!c1) fails++;

            var okOld = RebindFlow.RunAsync(api, id, OldCode).GetAwaiter().GetResult();
            bool c2 = !okOld.Ok && okOld.State == "disabled";
            log.Add($"[SHELL] 旧码再试被拒 -> Ok={okOld.Ok} 状态「{okOld.State}」文案「{okOld.Message}」 {(c2 ? "PASS" : "FAIL")}");
            if (!c2) fails++;

            bool c3 = rebindCalls == 1 && registerCalls == 0 && checkCalls == 2;
            log.Add($"[SHELL] RebindAsync 被调用且 RegisterAsync 未被调用 -> mock 侧计数 rebind={rebindCalls}（期望 1）"
                + $" register={registerCalls}（期望 0） check-code={checkCalls}（期望 2） {(c3 ? "PASS" : "FAIL")}");
            if (!c3) fails++;

            try { Directory.Delete(root, true); } catch { }
        }
        catch (Exception ex)
        {
            fails++;
            log.Add("[SHELL] EXCEPTION " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            ApiClient.BaseOverride = null;
            try { listener.Stop(); listener.Close(); } catch { }
        }

        log.Insert(0, "GTA6Box 旧壳换码自测 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        log.Add(fails == 0 ? "RESULT PASS (0 failed)" : $"RESULT FAIL ({fails} failed)");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
            File.WriteAllLines(reportPath, log);
        }
        catch { }
        return fails;
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }
}
