using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [ROLLOUT] 壳灰度的**生产路径**断言（PM 点名的两处）：
///   ① `client.wpf_rollout` 命中判定与服务端同式（allowlist / all / percent 分桶），
///      字段缺失/未知 mode/percent&lt;=0 一律不命中——缺失即 0%，绝不当默认放行。
///   ② `UpdatePage` 拿到 `/api/latest` 之后真的会走 `TryFromLatest`（下载 → sha 校验 → 落 pending）。
///      这里用 `ApiClient.BaseOverride` 指本地 mock 服务端，让页面走**真实入口**，不直接调函数。
///   ③ `CleanupOnStart` 不得把自己要用的 `.new` 清掉：跳过 pending 记录里的路径，只清"本次启动之前"的残留。
/// </summary>
internal static class ShellRolloutAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;
        fails += RolloutMath(log);
        fails += CleanupGuard(log);
        fails += UpdatePageWiring(log);
        fails += ExitPath(log);
        return fails;
    }

    // ── ⑤ 端到端钩子：`--exit-after-ms` 必须走 ExitApp 本体 ──────────
    private static int ExitPath(List<string> log)
    {
        int fails = 0;
        if (System.Windows.Application.Current is not App app)
        {
            SelfTest.Skipped++;
            log.Add("[SWAP] ⑭ SKIP 取不到 App 实例，本条未执行（计入 skipped）");
            return 0;
        }
        int before = App.TrayInvoked.Count(x => x == "退出");
        app.ExitForTest();
        int after = App.TrayInvoked.Count(x => x == "退出");
        // 只有 ExitApp() 会记这一条：记上了 = 走的是同一条路；门禁态它记录后 return，进程仍在
        bool samePath = after == before + 1;
        log.Add($"[SWAP] ⑭ --exit-after-ms 走的是 ExitApp 路径 -> TrayInvoked「退出」{before}->{after}"
            + $" 门禁态未退出=True {(samePath ? "PASS" : "FAIL")}");
        if (!samePath) fails++;
        return fails;
    }

    // ── ① 命中判定（纯函数，零副作用）────────────────────────────────
    private static int RolloutMath(List<string> log)
    {
        int fails = 0;
        static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;
        const string dev = "dev_a8972211d3";

        var allow = ShellUpdater.WpfRolloutHit(
            J("{\"mode\":\"percent\",\"percent\":5,\"allowlist\":[\"dev_a8972211d3\"]}"), dev);
        log.Add($"[ROLLOUT] ①allowlist 含本机 -> {allow} {(allow ? "PASS" : "FAIL")}");
        if (!allow) fails++;

        var all = ShellUpdater.WpfRolloutHit(J("{\"mode\":\"all\",\"percent\":0,\"allowlist\":[]}"), dev);
        log.Add($"[ROLLOUT] ②mode=all -> {all} {(all ? "PASS" : "FAIL")}");
        if (!all) fails++;

        var missing = ShellUpdater.WpfRolloutHit(default, dev);
        log.Add($"[ROLLOUT] ③wpf_rollout 缺失 -> {missing}（期望 False，缺失即 0%） {(missing ? "FAIL" : "PASS")}");
        if (missing) fails++;

        var unknown = ShellUpdater.WpfRolloutHit(J("{\"mode\":\"vip\",\"percent\":100}"), dev);
        log.Add($"[ROLLOUT] ④未知 mode=vip -> {unknown}（期望 False） {(unknown ? "FAIL" : "PASS")}");
        if (unknown) fails++;

        var zero = ShellUpdater.WpfRolloutHit(J("{\"mode\":\"percent\",\"percent\":0,\"allowlist\":[]}"), dev);
        log.Add($"[ROLLOUT] ⑤percent=0 -> {zero}（期望 False） {(zero ? "FAIL" : "PASS")}");
        if (zero) fails++;

        // 分桶边界：bucket 与 100-bucket 必须一命中一不命中（不依赖本机 id 的具体值）
        var b = ShellUpdater.BucketOf(dev);
        var inBucket = ShellUpdater.WpfRolloutHit(J($"{{\"mode\":\"percent\",\"percent\":{b + 1},\"allowlist\":[]}}"), dev);
        var outBucket = ShellUpdater.WpfRolloutHit(J($"{{\"mode\":\"percent\",\"percent\":{b},\"allowlist\":[]}}"), dev);
        bool edge = b is >= 0 and < 100 && inBucket && !outBucket;
        log.Add($"[ROLLOUT] ⑥分桶边界 bucket={b} percent={b + 1}命中={inBucket} percent={b}命中={outBucket} {(edge ? "PASS" : "FAIL")}");
        if (!edge) fails++;

        var abs = ShellUpdater.AbsUrl("https://chuanpiao.ltd/gta6", "/c/GTA6Box-2026.12.11.exe");
        bool absOk = abs == "https://chuanpiao.ltd/gta6/c/GTA6Box-2026.12.11.exe";
        log.Add($"[ROLLOUT] ⑦相对 url 拼 base -> {abs} {(absOk ? "PASS" : "FAIL")}");
        if (!absOk) fails++;

        var absKeep = ShellUpdater.AbsUrl("https://chuanpiao.ltd/gta6", "https://x/y.exe");
        log.Add($"[ROLLOUT] ⑧绝对 url 不被改写 -> {absKeep} {(absKeep == "https://x/y.exe" ? "PASS" : "FAIL")}");
        if (absKeep != "https://x/y.exe") fails++;

        return fails;
    }

    // ── ③ 残留清理不得清掉 pending 目标 ──────────────────────────────
    private static int CleanupGuard(List<string> log)
    {
        int fails = 0;
        var root = Path.Combine(Path.GetTempPath(), "gta6box-rollout-clean");
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        Directory.CreateDirectory(Path.Combine(root, "data"));

        var pendingTarget = Path.Combine(root, "target.new");      // pending 记录的路径（放 root 顶层，最坏情况）
        var stale = Path.Combine(root, "stale.new");               // 真残留：启动前就存在
        var fresh = Path.Combine(root, "fresh.part");              // 本次运行期间写的
        File.WriteAllText(pendingTarget, "PENDING");
        File.WriteAllText(stale, "STALE");
        File.WriteAllText(fresh, "FRESH");
        try
        {
            File.SetLastWriteTime(pendingTarget, DateTime.Now.AddHours(-1));
            File.SetLastWriteTime(stale, DateTime.Now.AddHours(-1));
        }
        catch { }
        File.WriteAllText(ShellUpdater.PendingPath(root),
            JsonSerializer.Serialize(new ShellUpdater.Pending(pendingTarget, "sha", "v", DateTime.Now.ToString("s"))));

        var detail = ShellUpdater.CleanupOnStart(root);
        bool keptPending = File.Exists(pendingTarget);
        bool removedStale = !File.Exists(stale);
        bool keptFresh = File.Exists(fresh);
        var tail = ShellUpdater.LogTailForTest(root);
        bool logged = tail.Any(l => l.Contains("cleanup_skip=pending"));

        log.Add($"[ROLLOUT] ⑨清理跳过 pending 目标={keptPending} 清掉老残留={removedStale}"
            + $" 保留本次新文件={keptFresh} 留痕={logged} {(keptPending && removedStale && keptFresh && logged ? "PASS" : "FAIL")}");
        if (!(keptPending && removedStale && keptFresh && logged)) fails++;
        log.Add($"[ROLLOUT] ⑩清理返回值 detail={(detail is null ? "null" : detail)}");

        try { Directory.Delete(root, true); } catch { }
        return fails;
    }

    // ── ② UpdatePage 生产入口（本地 mock 服务端，走真实 ApiClient）────────
    private static int UpdatePageWiring(List<string> log)
    {
        int fails = 0;
        var root = Path.Combine(Path.GetTempPath(), "gta6box-rollout-page");
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        Directory.CreateDirectory(Path.Combine(root, "data"));

        var shell = Path.Combine(Path.GetTempPath(), "gta6box-rollout-new.bin");
        File.WriteAllText(shell, "NEW-SHELL-ROLLOUT");
        var bytes = File.ReadAllBytes(shell);
        var sha = ShellUpdater.Sha256Of(shell);
        File.WriteAllText(Path.Combine(root, "data", "device.json"),
            JsonSerializer.Serialize(new DeviceIdentity { Fingerprint = "rollout-fixed", DeviceId = "dev_rollout_test", Token = "", FirstSeen = "" }));
        File.WriteAllText(Path.Combine(root, "current.txt"), "1.0.0");

        var oldOverride = ApiClient.BaseOverride;
        var oldAllow = Environment.GetEnvironmentVariable("GTA6BOX_SHELL_STAGE_ALLOW");
        var oldTemp = ShellUpdater.TempDirOverride;
        var swapDir = Path.Combine(Path.GetTempPath(), "gta6box-rollout-swapdir");
        MockServer? srv = null;
        try
        {
            // 断言与生产隔离：下载目标别共用 %TEMP%\gta6box-shell，否则并发时会互相删/踩
            try { if (Directory.Exists(swapDir)) Directory.Delete(swapDir, true); } catch { }
            ShellUpdater.TempDirOverride = swapDir;
            // 门禁默认离线（TryStageShellAsync 在 UITEST 下自我短路），这一条要验链才显式打开
            Environment.SetEnvironmentVariable("GTA6BOX_SHELL_STAGE_ALLOW", "1");
            srv = new MockServer(bytes);
            ApiClient.BaseOverride = srv.Base;
            // 第一次开始就把"这个端口"记住：URL 给绝对地址，省得再拼 base（相对拼接已在 ⑦ 单独验过）
            srv.LatestJson = LatestJson(srv.Base, sha, bytes.Length, "{\"mode\":\"percent\",\"percent\":100,\"allowlist\":[]}");

            var page = new UpdatePage { Root = root };
            // LatestProbe 保持 null → 走真实 /api/latest（指向 mock）；UpdateRunner 给假实现，不联网做真更新
            page.UpdateRunner = (ct, prog) => Task.FromResult(new ClientRunView(false, true, null, "", 0, null, null, 0));
            page.BeginUpdate();
            bool firstDone = WaitFor(() => !page.Busy, 20000);
            if (!firstDone)
            {
                fails++;
                log.Add("[ROLLOUT] FAIL ⑪ UpdatePage 等待 Busy 结束超时（20000ms）");
            }

            var pending = ShellUpdater.ReadPending(root);
            bool staged = firstDone && pending is not null && pending.Sha256 == sha;
            log.Add($"[ROLLOUT] ⑪UpdatePage 真实入口落 pending={staged}（等待完成={firstDone} sha 匹配={pending?.Sha256 == sha}） {(staged ? "PASS" : "FAIL")}");
            if (!staged) fails++;

            var tail = ShellUpdater.LogTailForTest(root);
            bool hitLogged = tail.Any(l => l.Contains("shell_stage hit=True"));
            log.Add($"[ROLLOUT] ⑫命中留痕 shell_stage hit=True -> {hitLogged} {(hitLogged ? "PASS" : "FAIL")}");
            if (!hitLogged) fails++;

            // 未命中（percent=0）→ 同一入口不许放行
            try { File.Delete(ShellUpdater.PendingPath(root)); } catch { }
            srv.LatestJson = LatestJson(srv.Base, sha, bytes.Length, "{\"mode\":\"percent\",\"percent\":0,\"allowlist\":[]}");
            var page2 = new UpdatePage { Root = root };
            page2.UpdateRunner = (ct, prog) => Task.FromResult(new ClientRunView(false, true, null, "", 0, null, null, 0));
            page2.BeginUpdate();
            bool secondDone = WaitFor(() => !page2.Busy, 20000);
            if (!secondDone)
            {
                fails++;
                log.Add("[ROLLOUT] FAIL ⑬ UpdatePage 等待 Busy 结束超时（20000ms）");
            }
            bool blocked = secondDone && ShellUpdater.ReadPending(root) is null;
            log.Add($"[ROLLOUT] ⑬percent=0 经同一入口不放行 -> pending 不存在={blocked} 等待完成={secondDone} {(blocked ? "PASS" : "FAIL")}");
            if (!blocked) fails++;
        }
        catch (Exception ex)
        {
            log.Add($"[ROLLOUT] ⑪-⑬ 异常 {ex.GetType().Name}: {ex.Message} FAIL");
            fails++;
        }
        finally
        {
            ApiClient.BaseOverride = oldOverride;
            Environment.SetEnvironmentVariable("GTA6BOX_SHELL_STAGE_ALLOW", oldAllow);
            ShellUpdater.TempDirOverride = oldTemp;
            try { srv?.Dispose(); } catch { }
            try { Directory.Delete(swapDir, true); } catch { }
            try { File.Delete(shell); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
        return fails;
    }

    private static string LatestJson(string baseUrl, string sha, int size, string rollout) =>
        "{\"schema\":1,\"latest\":\"9999.1.1\",\"rollout\":\"all\",\"revoked\":[],\"total_bytes\":0,\"files\":[],"
        + "\"client\":{\"version\":\"9999.1.1\",\"url\":\"" + baseUrl + "/shell.exe\",\"sha256\":\"" + sha
        + "\",\"size\":" + size + ",\"wpf_rollout\":" + rollout + "}}";

    /// <summary>本地 mock 服务端：/api/latest 返 JSON，其余路径返壳字节。</summary>
    private sealed class MockServer : IDisposable
    {
        private readonly HttpListener _l = new();
        public string LatestJson = "{}";
        public int Port { get; }
        public string Base => $"http://127.0.0.1:{Port}";

        public MockServer(byte[] shell)
        {
            var t = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            t.Start(); Port = ((IPEndPoint)t.LocalEndpoint).Port; t.Stop();
            _l.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _l.Start();
            var body = shell;
            Task.Run(async () =>
            {
                while (_l.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _l.GetContextAsync().ConfigureAwait(false); } catch { return; }
                    try
                    {
                        byte[] payload;
                        if (ctx.Request.Url!.AbsolutePath.EndsWith("/api/latest", StringComparison.OrdinalIgnoreCase))
                            payload = Encoding.UTF8.GetBytes(LatestJson);
                        else payload = body;
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/octet-stream";
                        ctx.Response.ContentLength64 = payload.Length;
                        await ctx.Response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
                        ctx.Response.Close();
                    }
                    catch { }
                }
            });
        }

        public void Dispose() { try { _l.Stop(); _l.Close(); } catch { } }
    }

    private static bool WaitFor(Func<bool> cond, int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (cond()) return true;
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                () => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            System.Threading.Thread.Sleep(20);
        }
        return cond();
    }
}
