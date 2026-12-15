using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GTA6Box.Client.Core;
using GTA6Box.Core;
using GTA6Box.Shell.Wpf.Pages;

namespace UpdatePauseTests;

internal static class Program
{
    private const string OldVer = "2026.12.15.0000";
    private const string NewVer = "2026.12.15.9001";
    private static readonly string WorkRoot = Path.Combine(Path.GetTempPath(), "gta6-update-pause-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private static int _pass, _fail;

    private static void Check(bool cond, string name, string? detail = null)
    {
        if (cond) { _pass++; Console.WriteLine("  PASS  " + name); }
        else { _fail++; Console.WriteLine("  FAIL  " + name + (detail is null ? "" : "  -- " + detail)); }
    }

    private static async Task<int> Main()
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Directory.CreateDirectory(WorkRoot);
        try
        {
            var running = new[] { "larp", "darner" }.SelectMany(n => { try { return Process.GetProcessesByName(n); } catch { return Array.Empty<Process>(); } }).ToArray();
            Console.WriteLine("larp/darner processes: " + running.Length);
            if (running.Length > 0)
            {
                Console.WriteLine("ABORT: a larp/darner process is running; RunOnceAsync would skip updates. Close the game and rerun.");
                return 99;
            }

            await TestA_NormalSuccess();
            await TestB_RevokedThenResume();
            await TestC_CallerCancel();
            await TestD_NetworkFailureThenResume();
            await TestE_CommitBoundary();
            await TestF_LateRevokedResponse();
            await TestG_LeaseProbe();
            await TestH_NoProbeOnOldServer();
            await TestJ_ProgressTimeoutSurvivesAndThenRevoked();
            await TestK_SameProgressRetriedAfterFailure();
            TestL_DoneTextClassification();
            TestM_ClientRunOutcomeMapping();
        }
        finally
        {
            try { if (Directory.Exists(WorkRoot)) Directory.Delete(WorkRoot, true); } catch { }
        }
        Console.WriteLine();
        Console.WriteLine("==== RESULT: " + _pass + " passed, " + _fail + " failed ====");
        return _fail == 0 ? 0 : 1;
    }

    // ---------- helpers ----------

    private sealed record Ctx(HttpListenerServer S, UpdateClient Client, AppPaths Paths, AppConfig Cfg, DeviceIdentity Id, string Root, List<string> Logs);

    private static Ctx MakeClient(HttpListenerServer s, TimeSpan? progressTimeout = null, TimeSpan? apiTimeout = null)
    {
        var root = Path.Combine(WorkRoot, "r-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var paths = new AppPaths(root);
        paths.EnsureLayout();
        paths.WriteCurrent(OldVer);
        Directory.CreateDirectory(paths.VersionDir(OldVer));
        File.WriteAllText(Path.Combine(paths.VersionDir(OldVer), "old-marker.txt"), "old");
        var cfg = new AppConfig { Server = s.BaseUrl };
        var id = new DeviceIdentity { Fingerprint = "fp-test", DeviceId = "dev_test", Token = "tok" };
        var logs = new List<string>();
        // 测试注入短超时；生产调用不传这两个参数（null → ApiClient 默认 90s / 进度请求 10s）
        var client = new UpdateClient(paths, cfg, id, m => logs.Add(m), apiTimeout, progressTimeout);
        return new Ctx(s, client, paths, cfg, id, root, logs);
    }

    private static string ProgressFile(Ctx c) => Path.Combine(c.Paths.DataDir, "progress.json");

    private static async Task TestA_NormalSuccess()
    {
        Console.WriteLine("\n[A] normal archive update succeeds");
        using var s = new HttpListenerServer();
        var c = MakeClient(s);
        var run = await c.Client.RunOnceAsync(true, CancellationToken.None);
        Check(run.Updated && run.Error is null, "ClientRun Updated=true", JsonSerializer.Serialize(run));
        Check(run.Outcome == ClientRunOutcome.Updated, "outcome == Updated", run.Outcome.ToString());
        Check(c.Paths.ReadCurrent() == NewVer, "current.txt switched to new", c.Paths.ReadCurrent());
        Check(File.Exists(Path.Combine(c.Paths.VersionDir(NewVer), "play.ps1")) && File.Exists(Path.Combine(c.Paths.VersionDir(NewVer), ".archive")), "new dir extracted + .archive marker");
        Check(s.Reports.Contains("applied"), "applied report sent", string.Join(",", s.Reports));
        Check(!s.Reports.Contains("apply_failed"), "no apply_failed report");
        Check(s.Ranges.Count == 1 && string.IsNullOrEmpty(s.Ranges[0]), "single full GET (no Range)", string.Join("|", s.Ranges));
        Check(s.ProgressCalls.Count >= 1 && s.ProgressCalls.All(p => p.revoked == false), "progress uploaded ok", s.ProgressCalls.Count.ToString());
        Check(!File.Exists(ProgressFile(c)), "progress.json cleared after finish");
    }

    private static async Task TestB_RevokedThenResume()
    {
        Console.WriteLine("\n[B+C] revoked mid-transfer -> cancel, keep old version & partial -> next round acks paused & resumes with Range");
        using var s = new HttpListenerServer();
        s.RevokeOnProgressCall = 1;   // first progress POST -> revoked + server preempt (lease invalid + paused instruction)
        var c = MakeClient(s);
        var run = await c.Client.RunOnceAsync(true, CancellationToken.None);
        Check(!run.Updated && run.Error is not null, "revoked: not reported as success", JsonSerializer.Serialize(run));
        Check(run.Outcome == ClientRunOutcome.LeaseRevoked, "revoked: outcome == LeaseRevoked", run.Outcome.ToString());
        Check(c.Paths.ReadCurrent() == OldVer, "revoked: current.txt stays old", c.Paths.ReadCurrent());
        Check(!Directory.Exists(c.Paths.VersionDir(NewVer)), "revoked: target dir not switched");
        Check(s.Reports.Contains("paused") && !s.Reports.Contains("applied") && !s.Reports.Contains("apply_failed"), "revoked: reports has paused, no applied/apply_failed", string.Join(",", s.Reports));
        var part = Path.Combine(c.Paths.DataDir, "update", NewVer + ".zip.part");
        long partLen = File.Exists(part) ? new FileInfo(part).Length : 0;
        Check(partLen > 0 && partLen < s.Zip.Length, "revoked: partial .part kept (0 < len < zip)", partLen + "/" + s.Zip.Length);
        Check(s.Pending.Any(p => p.kind == "paused"), "mock: paused instruction queued for old owner");
        int progressAtEnd = s.ProgressCalls.Count;
        await Task.Delay(2500);
        Check(s.ProgressCalls.Count == progressAtEnd, "revoked: no late progress requests after RunOnce returned", s.ProgressCalls.Count + " vs " + progressAtEnd);

        // second round: server normal; claim grants a NEW lease; PullInstructions must ack paused & NOT pause new lease
        s.RevokeOnProgressCall = -1;
        var run2 = await c.Client.RunOnceAsync(true, CancellationToken.None);
        Check(s.Acks.Count > 0 && !s.Pending.Any(p => p.kind == "paused"), "paused instruction acked", "acks=" + s.Acks.Count + " pending=" + s.Pending.Count);
        Check(run2.Updated && run2.Error is null, "resume: update completes after re-claim", JsonSerializer.Serialize(run2));
        Check(c.Paths.ReadCurrent() == NewVer, "resume: current.txt -> new");
        var ranged = s.Ranges.LastOrDefault();
        Check(ranged is not null && ranged.StartsWith("bytes=") && ranged != "bytes=0-", "resume: Range request used (resume from breakpoint)", ranged ?? "(null)");
        long rangeStart = 0;
        if (ranged is not null) { var t0 = ranged.Replace("bytes=", "").Split('-')[0]; long.TryParse(t0, out rangeStart); }
        Check(rangeStart > 0 && rangeStart <= partLen, "resume: Range start within (0, partLen]", rangeStart + " / partLen=" + partLen);
        Check(s.Reports.Count(k => k == "applied") == 1, "resume: applied reported exactly once", string.Join(",", s.Reports));
    }

    private static async Task TestC_CallerCancel()
    {
        Console.WriteLine("\n[D] caller cancellation: OperationCanceledException, progress.json cleared, no leftover requests");
        using var s = new HttpListenerServer { ChunkDelayMs = 60 };   // slow so we can cancel mid-transfer
        var c = MakeClient(s);
        using var cts = new CancellationTokenSource();
        var task = c.Client.RunOnceAsync(true, cts.Token);
        var sw = Stopwatch.StartNew();
        while (s.BytesServed < 200_000 && sw.ElapsedMilliseconds < 8000) await Task.Delay(50);
        bool progressBefore = File.Exists(ProgressFile(c));
        cts.Cancel();
        Exception? caught = null;
        ClientRun? run = null;
        try { run = await task; } catch (Exception ex) { caught = ex; }
        Check(caught is OperationCanceledException, "caller cancel -> OperationCanceledException", caught?.GetType().Name ?? "no exception");
        Check(run is null, "caller cancel -> no ClientRun returned");
        Check(progressBefore, "caller cancel -> progress.json existed during download");
        Check(!File.Exists(ProgressFile(c)), "caller cancel -> progress.json cleared after return (no stale 正在下载)");
        Check(c.Paths.ReadCurrent() == OldVer, "caller cancel -> current.txt stays old");
        int reqAtEnd = s.TotalRequests, progAtEnd = s.ProgressCalls.Count;
        await Task.Delay(3000);
        Check(s.TotalRequests == reqAtEnd && s.ProgressCalls.Count == progAtEnd, "caller cancel -> no leftover requests/progress after return", s.TotalRequests + " vs " + reqAtEnd);
        Check(!File.Exists(ProgressFile(c)), "caller cancel -> progress.json not recreated later (no late progress write)");
        Check(!s.Reports.Contains("applied") && !s.Reports.Contains("apply_failed"), "caller cancel -> no applied/apply_failed report", string.Join(",", s.Reports));
        var part = Path.Combine(c.Paths.DataDir, "update", NewVer + ".zip.part");
        Check(File.Exists(part) && new FileInfo(part).Length > 0, "caller cancel -> partial kept");
    }

    private static async Task TestD_NetworkFailureThenResume()
    {
        Console.WriteLine("\n[E] network failure mid-stream -> apply_failed (not success), old version kept; retry resumes");
        using var s = new HttpListenerServer { AbortAfterBytes = 262144 };
        var c = MakeClient(s);
        var run = await c.Client.RunOnceAsync(true, CancellationToken.None);
        Check(!run.Updated && !run.UpToDate && !string.IsNullOrEmpty(run.Error), "net fail: ClientRun not success, has error", JsonSerializer.Serialize(run));
        Check(run.Outcome == ClientRunOutcome.Failed, "net fail: outcome == Failed", run.Outcome.ToString());
        Check(c.Paths.ReadCurrent() == OldVer, "net fail: current stays old");
        Check(s.Reports.Contains("apply_failed") && !s.Reports.Contains("applied"), "net fail: apply_failed reported, no applied", string.Join(",", s.Reports));
        var part = Path.Combine(c.Paths.DataDir, "update", NewVer + ".zip.part");
        Check(File.Exists(part) && new FileInfo(part).Length > 0, "net fail: partial kept");
        s.AbortAfterBytes = 0;
        var run2 = await c.Client.RunOnceAsync(true, CancellationToken.None);
        Check(run2.Updated && c.Paths.ReadCurrent() == NewVer, "net fail then retry: success", JsonSerializer.Serialize(run2));
        Check(s.Ranges.LastOrDefault()?.StartsWith("bytes=") == true, "net fail then retry: resumed with Range", s.Ranges.LastOrDefault() ?? "");
        Check(s.Reports.Count(k => k == "applied") == 1, "net fail then retry: applied once", string.Join(",", s.Reports));
    }

    private sealed class ActionProgress<T> : IProgress<T>
    {
        private readonly Action<T> _a; public ActionProgress(Action<T> a) => _a = a; public void Report(T v) => _a(v);
    }

    private static async Task TestE_CommitBoundary()
    {
        Console.WriteLine("\n[F] commit boundary: cancel requested just before commit (on final verify report) -> no switch; zip kept for reuse");
        using var s = new HttpListenerServer();
        var root = Path.Combine(WorkRoot, "r-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = new AppPaths(root); paths.EnsureLayout(); paths.WriteCurrent(OldVer);
        using var cts = new CancellationTokenSource();
        bool sawBoundaryReport = false;
        var prog = new ActionProgress<ApplyProgress>(p =>
        {
            if (p.Phase == "verify" && (p.File ?? "").Contains("解压完成")) { sawBoundaryReport = true; cts.Cancel(); }
        });
        var engine = new UpdateEngine(paths, new HttpByteSource(s.BaseUrl + "/f/" + NewVer + "/") { DeviceId = "dev_test", DeviceToken = "tok" });
        var manifest = new Manifest { Latest = NewVer, Mode = "archive", Archive = new ArchiveInfo { Size = s.Zip.Length, Sha256 = s.ZipSha, Url = s.BaseUrl + "/f/" + NewVer + "/payload.zip" } };
        bool oce = false;
        try { await engine.ApplyArchiveAsync(manifest, prog, cts.Token); }
        catch (OperationCanceledException) { oce = true; }
        Check(sawBoundaryReport, "progress reached final verify report");
        Check(oce, "cancelled at commit boundary -> OperationCanceledException");
        Check(paths.ReadCurrent() == OldVer, "boundary: current.txt unchanged");
        Check(!Directory.Exists(paths.VersionDir(NewVer)), "boundary: new version dir not created");
        var zip = Path.Combine(paths.DataDir, "update", NewVer + ".zip");
        Check(File.Exists(zip) && new FileInfo(zip).Length == s.Zip.Length, "boundary: complete zip kept (reusable)");
        int fetchesBefore = s.FetchCount;
        var res2 = await engine.ApplyArchiveAsync(manifest, null, CancellationToken.None);
        Check(res2.Success && paths.ReadCurrent() == NewVer, "retry from kept zip succeeds", res2.Error ?? "");
        Check(s.FetchCount == fetchesBefore, "retry reused kept zip (no additional /f HTTP fetch)", s.FetchCount + " vs " + fetchesBefore);
    }

    private static async Task TestF_LateRevokedResponse()
    {
        Console.WriteLine("\n[G] late/hanging revoked response: server delays revoked response past commit -> still success");
        using var s = new HttpListenerServer { ChunkDelayMs = 40, DelayRevokedMs = 8000, RevokeOnFirstProgressDelay = true };
        var c = MakeClient(s);
        var sw = Stopwatch.StartNew();
        var run = await c.Client.RunOnceAsync(true, CancellationToken.None);
        sw.Stop();
        Check(run.Updated && run.Error is null, "delayed revoked response did not flip installed success", JsonSerializer.Serialize(run) + " ms=" + sw.ElapsedMilliseconds);
        Check(run.Outcome == ClientRunOutcome.Updated, "outcome == Updated");
        Check(c.Paths.ReadCurrent() == NewVer, "current.txt -> new");
        Check(s.Reports.Contains("applied"), "applied reported", string.Join(",", s.Reports));
        int repCount = s.Reports.Count; await Task.Delay(2500);
        Check(s.Reports.Count == repCount && c.Paths.ReadCurrent() == NewVer, "after late response: no extra report / no flip");
    }

    private static async Task TestG_LeaseProbe()
    {
        Console.WriteLine("\n[H] lease probe: with lease_probe=true, stalled download gets no-growth progress probes; run completes");
        using var s = new HttpListenerServer { StallAfterBytes = 524288, StallMs = 13000 };
        var c = MakeClient(s);
        var run = await c.Client.RunOnceAsync(true, CancellationToken.None);
        Check(run.Updated, "probe run completes after stall", JsonSerializer.Serialize(run));
        var dones = s.ProgressCalls.Select(p => p.done).ToList();
        bool dup = dones.Count >= 2 && dones.Zip(dones.Skip(1)).Any(x => x.First == x.Second);
        Check(dup, "probes observed: same done value sent more than once (no-growth probe)", string.Join(",", dones));
        Check(s.ProgressCalls.All(p => p.revoked == false), "all probes answered ok");
    }

    private static async Task TestH_NoProbeOnOldServer()
    {
        Console.WriteLine("\n[I] old server (lease_probe missing): no no-growth probes are sent (compat)");
        using var s = new HttpListenerServer { LeaseProbe = false, StallAfterBytes = 524288, StallMs = 10000 };
        var c = MakeClient(s);
        var run = await c.Client.RunOnceAsync(true, CancellationToken.None);
        Check(run.Updated, "old-server run completes", JsonSerializer.Serialize(run));
        var dones = s.ProgressCalls.Select(p => p.done).ToList();
        bool dup = dones.Count >= 2 && dones.Zip(dones.Skip(1)).Any(x => x.First == x.Second);
        Check(!dup, "no duplicate (no-growth) progress sent when lease_probe missing", string.Join(",", dones));
    }

    // ---------- 2026-12-15 round 2 additions ----------

    private static async Task TestJ_ProgressTimeoutSurvivesAndThenRevoked()
    {
        Console.WriteLine("\n[J] progress request timeout is transient (short timeout injected): monitor survives, later revoked stops download");
        // 慢一点下载（每 64KB 140ms → ~9s）：保证第二次进度尝试（退避 2s 后）发生在下载完成/提交之前
        using var s = new HttpListenerServer { ChunkDelayMs = 140 };
        s.ProgressScript.Add("hang");      // 1st progress call: hangs (client-side per-request timeout cuts it)
        s.ProgressScript.Add("revoked");   // 2nd: revoked -> must stop
        var c = MakeClient(s, progressTimeout: TimeSpan.FromMilliseconds(300));
        var sw = Stopwatch.StartNew();
        var run = await c.Client.RunOnceAsync(true, CancellationToken.None);
        sw.Stop();
        Check(!run.Updated && run.Error is not null, "timeout->revoked: update not success", JsonSerializer.Serialize(run));
        Check(run.Outcome == ClientRunOutcome.LeaseRevoked, "timeout->revoked: outcome == LeaseRevoked", run.Outcome.ToString());
        Check(c.Paths.ReadCurrent() == OldVer, "timeout->revoked: current stays old");
        Check(s.ProgressCalls.Count >= 2, "at least two progress attempts (first hung, then retried)", s.ProgressCalls.Count.ToString());
        Check(s.ProgressCalls.Count >= 2 && s.ProgressCalls[1].revoked, "second attempt answered revoked (monitoring survived the timeout)");
        Check(s.Reports.Contains("paused") && !s.Reports.Contains("applied"), "reports paused, no applied", string.Join(",", s.Reports));
        Check(sw.Elapsed < TimeSpan.FromSeconds(60), "finished using injected short timeout (not 90s)", sw.ElapsedMilliseconds + "ms");
    }

    private static async Task TestK_SameProgressRetriedAfterFailure()
    {
        Console.WriteLine("\n[K] ordinary progress failure: same progress is retried (old server / no lease_probe, stalled download)");
        using var s = new HttpListenerServer { LeaseProbe = false, StallAfterBytes = 524288, StallMs = 12000 };
        s.ProgressScript.Add("fail500");   // 1st progress attempt fails with HTTP 500; next attempt must retry same done
        var c = MakeClient(s);
        var run = await c.Client.RunOnceAsync(true, CancellationToken.None);
        Check(run.Updated, "run succeeds after progress failure", JsonSerializer.Serialize(run));
        var dones = s.ProgressCalls.Select(p => p.done).ToList();
        Check(dones.Count >= 2 && dones[0] == dones[1], "same done value retried after failed progress", string.Join(",", dones.Take(5)));
        Check(s.Reports.Count(k => k == "applied") == 1, "applied once");
    }

    private static void TestL_DoneTextClassification()
    {
        Console.WriteLine("\n[L] UpdatePage.DoneText: game-running / waiting / revoked / generic error / updated / up-to-date");
        const string revokedMsg = "服务端已收回下载名额，本次已停止（已保留断点）";
        string tRevoked = UpdatePage.DoneText(new ClientRunView(false, false, revokedMsg, "Revoked", 30, "a", null, 0, "LeaseRevoked"));
        Check(tRevoked == revokedMsg && !tRevoked.Contains("游戏运行中"), "lease revoked shows revoked message (not 游戏运行中)", tRevoked);

        string tGame = UpdatePage.DoneText(new ClientRunView(false, false, null, "GameRunning", 300, "a", "a", 0, "GameRunning"));
        Check(tGame == "游戏运行中，退出后再更新", "game running shows its own text", tGame);

        string tWait = UpdatePage.DoneText(new ClientRunView(false, false, null, "Waiting", 15, "a", null, 0, "WaitingForSlot"));
        Check(tWait.Contains("等待") || tWait.Contains("排队"), "waiting-for-slot shows waiting text", tWait);
        Check(!tWait.Contains("游戏运行中"), "waiting-for-slot is not mistaken for game running", tWait);

        string tErr = UpdatePage.DoneText(new ClientRunView(false, false, "sha256 不匹配: bin/larp.exe", "Hash", 0, null, null, 0, "Failed"));
        Check(tErr == "文件校验失败：sha256 不匹配: bin/larp.exe", "generic error uses kind + message / plain error", tErr);

        string tOk = UpdatePage.DoneText(new ClientRunView(true, false, null, "", 0, "a", "b", 0, "Updated"));
        Check(tOk == "已更新到 b", "updated text", tOk);

        string tUp = UpdatePage.DoneText(new ClientRunView(false, true, null, "", 0, "b", "b", 0, "UpToDate"));
        Check(tUp == "已是最新版本", "up-to-date text", tUp);

        // 兼容旧构造（Outcome 默认空串）：RetryAfter>0 不再被等同于游戏运行中
        string tLegacyRetry = UpdatePage.DoneText(new ClientRunView(false, false, null, "", 120, "a", null, 0));
        Check(!tLegacyRetry.Contains("游戏运行中"), "RetryAfter>0 alone is not treated as game running", tLegacyRetry);
        string tLegacyRevoked = UpdatePage.DoneText(new ClientRunView(false, false, revokedMsg, "Revoked", 30, "a", null, 0));
        Check(tLegacyRevoked == revokedMsg, "legacy constructor (no Outcome) still classifies revoked by ErrorKind", tLegacyRevoked);
    }

    private static void TestM_ClientRunOutcomeMapping()
    {
        Console.WriteLine("\n[M] ClientRun.Outcome is backward compatible (default Unknown) for old constructor calls");
        var legacy = new ClientRun(false, false, "x", 0, "a", null, 0);
        Check(legacy.Outcome == ClientRunOutcome.Unknown, "old 7-arg constructor still compiles; Outcome defaults Unknown");
        Check(legacy.Error == "x", "old fields unchanged");
    }
}

// ===================== local mock server =====================
internal sealed class HttpListenerServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _sync = new();
    public readonly string BaseUrl;
    public readonly string Version = "2026.12.15.9001";
    public readonly byte[] Zip;
    public readonly string ZipSha;

    public int ChunkDelayMs = 40;
    public int ChunkSize = 65536;
    public int AbortAfterBytes = 0;
    public int RevokeOnProgressCall = -1;   // 1-based: that progress call returns revoked & simulates preempt
    public int DelayRevokedMs = 0;
    public bool RevokeOnFirstProgressDelay = false;
    public int StallAfterBytes = 0;
    public int StallMs = 0;
    public bool LeaseProbe = true;
    /// <summary>按 progress 调用序号（1-based）的脚本动作：hang / fail500 / revoked；超出脚本后走默认逻辑。</summary>
    public readonly List<string> ProgressScript = new();

    public readonly List<string> Reports = new();
    public readonly List<(long done, long total, bool revoked)> ProgressCalls = new();
    public readonly List<(int id, string kind)> Pending = new();
    public readonly List<int> Acks = new();
    public readonly List<string> Ranges = new();
    private readonly List<(string method, string path)> _requests = new();
    private string _lease = "";
    private bool _leaseValid;
    private int _leaseSeq;
    private int _pendingId = 1;
    private long _bytesServed;
    private int _fetchCount;

    public int TotalRequests { get { lock (_sync) return _requests.Count; } }
    public int FetchCount { get { lock (_sync) return _fetchCount; } }
    public long BytesServed => Interlocked.Read(ref _bytesServed);

    public HttpListenerServer()
    {
        using (var ms = new MemoryStream())
        {
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            {
                AddEntry(z, "play.ps1", Encoding.UTF8.GetBytes("# mock play.ps1\n"));
                var big = new byte[4 * 1024 * 1024];
                new Random(42).NextBytes(big);
                AddEntry(z, "bin/vodka.exe", big);
                AddEntry(z, "runtime.json", Encoding.UTF8.GetBytes("{\"name\":\"larp\",\"version\":\"mock\"}"));
                AddEntry(z, "quality-preset.ps1", Encoding.UTF8.GetBytes("# mock preset\n"));
            }
            Zip = ms.ToArray();
        }
        ZipSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Zip)).ToLowerInvariant();

        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        BaseUrl = "http://127.0.0.1:" + port;
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    private static void AddEntry(ZipArchive z, string name, byte[] data)
    {
        var e = z.CreateEntry(name, CompressionLevel.NoCompression);
        using var s = e.Open();
        s.Write(data, 0, data.Length);
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private static string ReadBody(HttpListenerRequest req)
    {
        using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    private static void Json(HttpListenerResponse resp, object o, int code = 200)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o));
        resp.StatusCode = code;
        resp.ContentType = "application/json";
        resp.ContentLength64 = bytes.Length;
        try { resp.OutputStream.Write(bytes, 0, bytes.Length); resp.OutputStream.Close(); } catch { }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request; var resp = ctx.Response;
        try
        {
            var path = req.Url!.AbsolutePath;
            lock (_sync) _requests.Add((req.HttpMethod, path));
            if (req.HttpMethod == "GET" && path.StartsWith("/f/"))
            {
                await ServeFileAsync(req, resp);
                return;
            }
            switch (path)
            {
                case "/api/pending":
                    { lock (_sync) Json(resp, new { items = Pending.Select(p => new { id = p.id, kind = p.kind, created_at = 1 }).ToArray() }); return; }
                case "/api/ack":
                    {
                        var body = ReadBody(req);
                        using var doc = JsonDocument.Parse(body);
                        var ids = doc.RootElement.GetProperty("ids").EnumerateArray().Select(x => x.GetInt32()).ToList();
                        lock (_sync) { Acks.AddRange(ids); Pending.RemoveAll(p => ids.Contains(p.id)); }
                        Json(resp, new { ok = true }); return;
                    }
                case "/api/claim":
                    {
                        _ = ReadBody(req);
                        string lease; lock (_sync) { _leaseSeq++; lease = "lease-" + _leaseSeq; _lease = lease; _leaseValid = true; }
                        Json(resp, new
                        {
                            granted = true, lease, ttl = 600, lease_probe = LeaseProbe,
                            manifest = new
                            {
                                schema = 1, latest = Version, mode = "archive",
                                archive = new { size = Zip.Length, sha256 = ZipSha, url = BaseUrl + "/f/" + Version + "/payload.zip" },
                                files = Array.Empty<object>(), revoked = Array.Empty<string>(), rollout = "all",
                            },
                        });
                        return;
                    }
                case "/api/progress":
                    {
                        var body = ReadBody(req);
                        using var doc = JsonDocument.Parse(body);
                        var lease = doc.RootElement.GetProperty("lease").GetString() ?? "";
                        long done = doc.RootElement.GetProperty("done").GetInt64();
                        long total = doc.RootElement.GetProperty("total").GetInt64();
                        string? scripted = null; int callIdx;
                        lock (_sync)
                        {
                            callIdx = ProgressCalls.Count + 1;
                            if (callIdx <= ProgressScript.Count) scripted = ProgressScript[callIdx - 1];
                        }
                        if (scripted == "hang")
                        {
                            lock (_sync) ProgressCalls.Add((done, total, false));
                            await Task.Delay(30000);   // client should time out earlier via its per-request timeout
                            Json(resp, new { ok = true, revoked = false, ttl = 600 });
                            return;
                        }
                        if (scripted == "fail500")
                        {
                            lock (_sync) ProgressCalls.Add((done, total, false));
                            Json(resp, new { detail = "injected 500" }, 500);
                            return;
                        }
                        if (scripted == "revoked")
                        {
                            lock (_sync) ProgressCalls.Add((done, total, true));
                            Json(resp, new { ok = false, revoked = true, ttl = 600 });
                            return;
                        }
                        bool revoked = false; int delay = 0;
                        lock (_sync)
                        {
                            bool valid = _leaseValid && lease == _lease;
                            if (!valid) revoked = true;
                            else if (RevokeOnProgressCall > 0 && callIdx >= RevokeOnProgressCall)
                            {
                                revoked = true; _leaseValid = false; Pending.Add((_pendingId++, "paused"));
                                delay = DelayRevokedMs;
                            }
                            else if (RevokeOnFirstProgressDelay)
                            {
                                revoked = true; delay = DelayRevokedMs;   // do NOT clear lease (late/never-delivered response)
                            }
                            ProgressCalls.Add((done, total, revoked));
                        }
                        if (delay > 0) await Task.Delay(delay);
                        Json(resp, new { ok = !revoked, revoked, ttl = 600 });
                        return;
                    }
                case "/api/report":
                    {
                        var body = ReadBody(req);
                        using var doc = JsonDocument.Parse(body);
                        var kind = doc.RootElement.GetProperty("kind").GetString() ?? "";
                        lock (_sync) Reports.Add(kind);
                        Json(resp, new { ok = true }); return;
                    }
                case "/api/register":
                    _ = ReadBody(req); Json(resp, new { device_id = "dev_test", token = "tok", @new = false }); return;
                case "/api/diag":
                    _ = ReadBody(req); Json(resp, new { ok = true }); return;
                default:
                    Json(resp, new { detail = "not found " + path }, 404); return;
            }
        }
        catch (Exception ex)
        {
            try { Json(resp, new { detail = ex.Message }, 500); } catch { }
        }
    }

    private async Task ServeFileAsync(HttpListenerRequest req, HttpListenerResponse resp)
    {
        int start = 0;
        var range = req.Headers["Range"];
        if (!string.IsNullOrEmpty(range) && range!.StartsWith("bytes="))
        {
            var first = range.Substring("bytes=".Length).Split('-')[0];
            int.TryParse(first, out start);
        }
        int abortAfter, stallAfter, stallMs, chunkSize, chunkDelay;
        int total = Zip.Length;
        lock (_sync) { Ranges.Add(range ?? ""); _fetchCount++; abortAfter = AbortAfterBytes; stallAfter = StallAfterBytes; stallMs = StallMs; chunkSize = ChunkSize; chunkDelay = ChunkDelayMs; }
        if (start < 0 || start >= total) { resp.StatusCode = 416; resp.Close(); return; }
        resp.StatusCode = start > 0 ? 206 : 200;
        resp.ContentType = "application/octet-stream";
        resp.Headers["Accept-Ranges"] = "bytes";
        if (start > 0) resp.AddHeader("Content-Range", "bytes " + start + "-" + (total - 1) + "/" + total);
        resp.ContentLength64 = total - start;
        bool stalled = false;
        try
        {
            using var os = resp.OutputStream;
            int pos = start;
            while (pos < total)
            {
                int n = Math.Min(chunkSize, total - pos);
                await os.WriteAsync(Zip, pos, n);
                await os.FlushAsync();
                pos += n;
                Interlocked.Add(ref _bytesServed, n);
                if (abortAfter > 0 && pos - start >= abortAfter) { resp.Abort(); return; }
                if (!stalled && stallAfter > 0 && pos - start >= stallAfter) { stalled = true; await Task.Delay(stallMs); }
                if (chunkDelay > 0) await Task.Delay(chunkDelay);
            }
            os.Close();
        }
        catch { }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
    }
}
