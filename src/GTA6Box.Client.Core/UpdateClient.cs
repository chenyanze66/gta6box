using GTA6Box.Core;

namespace GTA6Box.Client.Core;

/// <summary>一次 RunOnceAsync 的明确结果类型（界面据此选文案；旧调用方可忽略此字段）。</summary>
public enum ClientRunOutcome
{
    Unknown = 0,
    Updated,
    UpToDate,
    GameRunning,
    WaitingForSlot,
    LeaseRevoked,
    Failed,
}

public sealed record ClientRun(
    bool Updated,
    bool UpToDate,
    string? Error,
    int RetryAfter,
    string? FromVersion,
    string? ToVersion,
    long BytesFetched,
    ClientRunOutcome Outcome = ClientRunOutcome.Unknown);

public sealed class UpdateClient
{
    /// <summary>客户端版本 = 构建时间戳（YYYY.MM.DD.HHmm），编译时由 csproj 的 BuildStamp 注入。</summary>
    public static string ClientVersion
    {
        get
        {
            try
            {
                var attr = System.Reflection.Assembly.GetEntryAssembly()
                    ?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false);
                if (attr is { Length: > 0 })
                {
                    var value = ((System.Reflection.AssemblyInformationalVersionAttribute)attr[0]).InformationalVersion;
                    var cut = value.IndexOf('+');
                    if (cut > 0) value = value[..cut];
                    if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
                }
                var v = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
                if (v is not null)
                {
                    return v.Major + "." + v.Minor.ToString("D2") + "." + v.Build.ToString("D2")
                           + "." + v.Revision.ToString("D4");
                }
            }
            catch { }
            return "0.0.0.0000";
        }
    }

    private readonly AppPaths _paths;
    private readonly AppConfig _cfg;
    private readonly DeviceIdentity _id;
    private readonly Action<string> _log;
    private readonly ApiClient _api;
    private readonly int _progressTimeoutMs;

    /// <param name="apiTimeout">API HttpClient 超时（null=ApiClient 默认 90s；测试可注入更短）。</param>
    /// <param name="progressTimeout">单次 /api/progress 请求自己的超时（null=10s）；用于测试注入短超时。</param>
    public UpdateClient(AppPaths paths, AppConfig cfg, DeviceIdentity id, Action<string> log,
        TimeSpan? apiTimeout = null, TimeSpan? progressTimeout = null)
    {
        _paths = paths;
        _cfg = cfg;
        _id = id;
        _log = message =>
        {
            ClientLog.Append(paths.Root, message);
            log(message);
        };
        _api = new ApiClient(cfg.Server, apiTimeout);
        _progressTimeoutMs = progressTimeout is { } pt && pt > TimeSpan.Zero
            ? (int)Math.Max(1, Math.Min(int.MaxValue, pt.TotalMilliseconds))
            : 10_000;
    }

    public string DeviceFile => Path.Combine(_paths.DataDir, "device.json");
    public string BlockedFile => Path.Combine(_paths.DataDir, "blocked.json");

    /// <summary>本机把某个版本标记为不可用（看门狗回滚后），避免立刻原地重装同一个坏版本。</summary>
    public sealed record BlockedVersion(string Version, string Reason, string At);

    public BlockedVersion? ReadBlocked()
    {
        try
        {
            if (!File.Exists(BlockedFile)) return null;
            return System.Text.Json.JsonSerializer.Deserialize<BlockedVersion>(File.ReadAllText(BlockedFile));
        }
        catch { return null; }
    }

    public void Block(string version, string reason)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(BlockedFile)!);
        File.WriteAllText(BlockedFile,
            System.Text.Json.JsonSerializer.Serialize(new BlockedVersion(version, reason,
                DateTimeOffset.Now.ToString("O"))));
    }

    public void ClearBlock()
    {
        try { if (File.Exists(BlockedFile)) File.Delete(BlockedFile); } catch { }
    }

    public void SaveIdentity() => _id.Save(DeviceFile);

    public async Task<ClientRun> RunOnceAsync(bool force, CancellationToken ct)
    {
        // 游戏正在运行：绝不下载/切换运行环境，避免把正在玩的人打断
        if (GTA6Box.Client.Core.GameLauncher.IsRunning())
        {
            var cur0 = _paths.ReadCurrent();
            _log("游戏运行中，暂停更新检查（退出游戏后继续）");
            return new ClientRun(false, false, null, 300, cur0, cur0, 0, ClientRunOutcome.GameRunning);
        }

        var current = _paths.ReadCurrent();

        if (!_id.Registered)
        {
            var reg = await _api.RegisterAsync(_id.Fingerprint, ClientVersion, current, ct).ConfigureAwait(false);
            _id.DeviceId = reg.DeviceId;
            _id.Token = reg.Token;
            _id.FirstSeen = DateTimeOffset.Now.ToString("O");
            SaveIdentity();
            _log("已注册设备: " + reg.DeviceId + (reg.IsNew ? " (新设备)" : " (已存在)"));
        }

        await PullInstructionsAsync(ct).ConfigureAwait(false);

        // 看门狗：上次切换后连续启动失败，先回退再谈更新
        var probe = new UpdateEngine(_paths, Source("/f/0/"));
        // 已移除看门狗自动回滚：启动失败只上报，不再自动判坏版本/回退。
        // 原因：3 秒判定误杀过慢启动的机器，导致版本被反复回滚、永远升不上去。

        ClaimResponse claim;
        try
        {
            claim = await _api.ClaimAsync(_id.DeviceId, _id.Token, current, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            // 服务端 401：本地凭据已失效，清掉旧凭据后保留 fingerprint 重新注册，再重试一次 claim
            _log("设备凭据已失效（" + ex.Message + "），重新注册");
            _id.DeviceId = "";
            _id.Token = "";
            SaveIdentity();
            var reg = await _api.RegisterAsync(_id.Fingerprint, ClientVersion, current, ct).ConfigureAwait(false);
            _id.DeviceId = reg.DeviceId;
            _id.Token = reg.Token;
            SaveIdentity();
            _log("已重新注册设备: " + reg.DeviceId + (reg.IsNew ? " (新设备)" : " (已存在)"));
            claim = await _api.ClaimAsync(_id.DeviceId, _id.Token, current, ct).ConfigureAwait(false);
        }
        if (!claim.Granted)
        {
            var wait = claim.RetryAfter ?? 120;
            _log("没拿到下载名额，服务端要求 " + wait + " 秒后再来");
            return new ClientRun(false, false, null, wait, current, null, 0, ClientRunOutcome.WaitingForSlot);
        }

        var manifest = claim.Manifest;
        if (manifest is null)
        {
            await ReportAsync("apply_failed", null, false, "claim 没带 manifest", ct).ConfigureAwait(false);
            return new ClientRun(false, false, "claim 没带 manifest", 0, current, null, 0, ClientRunOutcome.Failed);
        }

        if (!force && string.Equals(current, manifest.Latest, StringComparison.OrdinalIgnoreCase))
        {
            _log("已是最新 " + current + "，释放名额");
            await ReportAsync("up_to_date", current, true, null, ct).ConfigureAwait(false);
            return new ClientRun(false, true, null, 0, current, current, 0, ClientRunOutcome.UpToDate);
        }

        var blocked = ReadBlocked();
        if (blocked is not null && string.Equals(blocked.Version, manifest.Latest, StringComparison.OrdinalIgnoreCase))
        {
            _log("版本 " + manifest.Latest + " 已被本机标记为不可用（" + blocked.Reason + "），等新版本再试");
            await ReportAsync("apply_failed", manifest.Latest, false, "locally blocked", ct).ConfigureAwait(false);
            return new ClientRun(false, true, null, 0, current, current, 0, ClientRunOutcome.UpToDate);
        }
        if (blocked is not null) ClearBlock();

        _log("开始更新 " + (current ?? "(未安装)") + " -> " + manifest.Latest);
        var source = Source("/f/" + manifest.Latest + "/");
        var engine = new UpdateEngine(_paths, source);

        var lease = claim.Lease ?? "";
        ClearProgress();

        // 租约撤销/暂停要真正取消在途 HTTP 读取与文件写入：runCts 是本次更新的内部取消源（调用者的 ct 取消也会级联进来）。
        // 进度由后台泵串行发送（同一时间最多一个在途请求），结束时等待遗留请求退出，避免迟到回调污染下一轮。
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pump = new LeaseProgressPump(this, lease, runCts, claim.LeaseProbe, _progressTimeoutMs);
        pump.Start();

        ApplyResult? result = null;
        string? applyError = null;
        bool leaseCanceled = false;
        OperationCanceledException? callerCanceled = null;
        try
        {
            try
            {
                // 服务端标了 archive 就走整包：下载一个 zip 再本地解压，省一半带宽
                result = manifest is { Mode: "archive", Archive: not null }
                    ? await engine.ApplyArchiveAsync(WithPickedArchive(manifest), pump, runCts.Token).ConfigureAwait(false)
                    : await engine.ApplyAsync(manifest, pump, runCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                callerCanceled = ex;   // 调用者取消：先等 finally 停稳进度泵并清理本轮 progress.json，再抛出
            }
            catch (OperationCanceledException) when (runCts.IsCancellationRequested)
            {
                // 内部取消 = 服务端撤销了租约：引擎只在提交边界之前观察取消 → 旧版本仍可用、current.txt 未切换
                leaseCanceled = true;
            }
            catch (Exception ex)
            {
                // 网络异常 / 校验失败 / 缺本厂商变体等：按安装失败处理，不是取消
                applyError = ex.Message;
            }
        }
        finally
        {
            await pump.StopAsync().ConfigureAwait(false);
        }

        if (callerCanceled is not null)
        {
            // 调用者取消：进度泵已经在 finally 里完全退出；在抛出前清掉本轮进度文件，别把“正在下载”留给界面/下一轮。
            ClearProgress();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(callerCanceled).Throw();
            throw new OperationCanceledException(ct);   // Throw 不返回；仅为满足编译器流分析
        }

        if (leaseCanceled)
        {
            ClearProgress();
            bool revoked = pump.StopReason == LeaseProgressPump.ReasonRevoked;
            _log(revoked
                ? "服务端已撤销本次下载名额，已停止下载（断点保留，版本不切换）"
                : "本次更新已被取消（断点保留，版本不切换）");
            if (revoked)
                await ReportSafeAsync("paused", manifest.Latest, false, "lease revoked").ConfigureAwait(false);
            return new ClientRun(false, false,
                revoked ? "服务端已收回下载名额，本次已停止（已保留断点）" : "本次更新已取消（已保留断点）",
                30, current, null, 0, ClientRunOutcome.LeaseRevoked);
        }
        if (applyError is not null)
        {
            ClearProgress();
            _log("更新异常: " + applyError);
            await ReportSafeAsync("apply_failed", manifest.Latest, false, applyError).ConfigureAwait(false);
            return new ClientRun(false, false, applyError, 0, current, null, 0, ClientRunOutcome.Failed);
        }
        if (result is null || !result.Success)
        {
            ClearProgress();
            var err = result?.Error ?? "未知错误";
            _log("更新失败: " + err);
            await ReportSafeAsync("apply_failed", manifest.Latest, false, err).ConfigureAwait(false);
            return new ClientRun(false, false, err, 0, current, null, result?.BytesFetched ?? 0, ClientRunOutcome.Failed);
        }

        // 提交边界已过（引擎在切换前最后一次 ct 检查）：此后迟到的撤销/取消不影响「安装成功」的结论。
        engine.CleanupStale(manifest.Latest);
        ClearProgress();
        await ReportSafeAsync("applied", manifest.Latest, true, "bytes=" + result.BytesFetched).ConfigureAwait(false);
        _log("更新完成: " + manifest.Latest + "，写入 " + result.FilesWritten + " 个文件（可立即启动）");

        // 可选文件（DLSS 组件等）后台补，不挡启动
        if (manifest.Files.Any(f => f.Optional))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var engine = new UpdateEngine(_paths, Source("/f/" + manifest.Latest + "/"));
                    var progress = new Progress<ApplyProgress>(p =>
                    {
                        if (p.Phase == "extra")
                        {
                            var pct = p.TotalBytes > 0 ? (int)(p.DoneBytes * 100 / p.TotalBytes) : 0;
                            ProgressFile.Write(_paths.Root, "extra", pct, p.File, p.DoneBytes, p.TotalBytes);
                        }
                    });
                    var (n, err) = await engine.DownloadOptionalAsync(manifest, progress, CancellationToken.None)
                        .ConfigureAwait(false);
                    ProgressFile.Clear(_paths.Root);
                    _log(err is null
                        ? "DLSS 组件补下载完成（" + n + " 个文件）"
                        : err);
                }
                catch (Exception ex)
                {
                    _log("DLSS 组件补下载失败: " + ex.Message);
                }
            });
        }

        return new ClientRun(true, false, null, 0, current, manifest.Latest, result.BytesFetched, ClientRunOutcome.Updated);
    }

    /// <summary>带设备鉴权的下载源（服务端只给已注册设备发文件）。</summary>
    private HttpByteSource Source(string path)
        => new(_cfg.Server + path) { DeviceId = _id.DeviceId, DeviceToken = _id.Token };

    /// <summary>游戏运行结果上报：用于后台统计显卡兼容性。</summary>
    public async Task ReportGameAsync(string kind, double? durationS, string? detail,
        CancellationToken ct = default)
    {
        try
        {
            await _api.ReportAsync(_id.DeviceId, _id.Token, kind, _paths.ReadCurrent(), true, detail, ct,
                Diagnostics.Summary(_paths.Root), ClientVersion, _paths.ReadCurrent(), durationS,
                Environment.OSVersion.VersionString).ConfigureAwait(false);
        }
        catch { }
    }

    /// <summary>卸载前上报：后台能看到这台机器被卸载了（尽量发出去，失败也不挡卸载）。</summary>
    public async Task ReportUninstallAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await _api.ReportAsync(_id.DeviceId, _id.Token, "uninstalled", _paths.ReadCurrent(), true,
                "gpu=" + (ApiClient.GpuText ?? ""), timeout.Token,
                Diagnostics.Summary(_paths.Root), ClientVersion, _paths.ReadCurrent(),
                null, Environment.OSVersion.VersionString).ConfigureAwait(false);
        }
        catch { }
    }
    /// <summary>按本机显卡厂商挑 variants 里的包；variants 非空但缺本厂商的包时直接报错，绝不回落默认 archive。</summary>
    private static Manifest WithPickedArchive(Manifest manifest)
    {
        if (manifest.Variants is not { Count: > 0 }) return manifest;
        var vendor = DetectVendor();
        if (vendor is null || !manifest.Variants.TryGetValue(vendor, out var picked) || picked is null)
            throw new InvalidOperationException("没有本机显卡对应的运行环境包");
        manifest.Archive = picked;
        manifest.Mode = "archive";
        return manifest;
    }

    private static string? DetectVendor()
    {
        // PCI 优先：卡名可能被改过（本机实读：name 写 GTX 1050 Ti，PCI 却是 ven_10de&dev_2f04 = 50 系）
        var pci = GpuPci.Read();
        if (pci is not null && pci.Vendor.Length > 0) return pci.Vendor;

        var gpu = (ApiClient.GpuText ?? Environment.GetEnvironmentVariable("GTA6BOX_GPU") ?? string.Empty).ToLowerInvariant();
        if (gpu.Contains("nvidia") || gpu.Contains("geforce") || gpu.Contains("rtx") || gpu.Contains("gtx")) return "nvidia";
        if (gpu.Contains("amd") || gpu.Contains("radeon")) return "amd";
        return null;
    }

    private Task ReportAsync(string kind, string? version, bool ok, string? detail, CancellationToken ct)
        => _api.ReportAsync(_id.DeviceId, _id.Token, kind, version, ok, detail, ct,
            Diagnostics.Summary(_paths.Root), ClientVersion, _paths.ReadCurrent());

    /// <summary>终态上报（applied / apply_failed / paused）：用独立超时令牌，不受本次 run 取消或服务端撤销影响。</summary>
    private async Task ReportSafeAsync(string kind, string? version, bool ok, string? detail)
    {
        try
        {
            using var to = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ReportAsync(kind, version, ok, detail, to.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log("上报 " + kind + " 失败: " + ex.Message);
        }
    }

    /// <summary>拉取服务端指令：retry（解除本地封锁）、diag（上传诊断包）。</summary>
    private async Task PullInstructionsAsync(CancellationToken ct)
    {
        List<PendingItem> items;
        try { items = await _api.PendingAsync(_id.DeviceId, _id.Token, ct).ConfigureAwait(false); }
        catch { return; }
        if (items.Count == 0) return;

        var done = new List<int>();
        foreach (var item in items)
        {
            try
            {
                if (item.Kind == "retry")
                {
                    ClearBlock();
                    _log("收到重试指令：已解除本地版本封锁");
                    done.Add(item.Id);
                }
                else if (item.Kind == "diag")
                {
                    var gz = await Diagnostics.CollectGzBase64Async(_paths.Root, ct).ConfigureAwait(false);
                    await _api.DiagUploadAsync(_id.DeviceId, _id.Token, gz, Diagnostics.Meta(_paths.Root), ct)
                        .ConfigureAwait(false);
                    _log("诊断包已上传（" + (gz.Length / 1024) + " KB base64）");
                    done.Add(item.Id);
                }
                else if (item.Kind == "paused")
                {
                    // 暂停指令是服务端抢占时写给「旧租约主人」的历史通知（preempt 时已清 slot）。
                    // 下一轮开始拉到它：只确认，不再拿它去暂停刚申请到的新租约，否则会被旧指令反复暂停。
                    _log("收到服务端暂停指令（上一轮名额已被收回），已确认，继续正常排队");
                    done.Add(item.Id);
                }
            }
            catch (Exception ex)
            {
                _log("指令 " + item.Kind + " 执行失败: " + ex.Message);
            }
        }
        if (done.Count > 0)
        {
            try { await _api.AckAsync(_id.DeviceId, _id.Token, done, ct).ConfigureAwait(false); }
            catch { }
        }
    }

    /// <summary>游戏正常起来后调用，清掉待确认标记。</summary>
    public void ConfirmBoot()
    {
        var engine = new UpdateEngine(_paths, Source("/f/0/"));
        var current = _paths.ReadCurrent();
        if (current is null) return;
        engine.ConfirmBoot(current);
        _log("已确认 " + current + " 启动正常");
    }

    public async Task ReportBootFailureAsync(CancellationToken ct)
    {
        var current = _paths.ReadCurrent();
        if (current is null) return;
        var engine = new UpdateEngine(_paths, Source("/f/0/"));
        var count = engine.RecordBootFailure(current);
        _log("记录启动失败 " + current + " 第 " + count + " 次");
        await ReportAsync("boot_fail", current, false, "count=" + count, ct).ConfigureAwait(false);
    }

    /// <summary>把当前进度写到 data/progress.json，面板和托盘读它显示。</summary>
    private void WriteProgress(ApplyProgress p)
    {
        try
        {
            var file = Path.Combine(_paths.DataDir, "progress.json");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new
            {
                phase = p.Phase,
                percent = Percent(p),
                file = p.File,
                done = p.DoneBytes,
                total = p.TotalBytes,
                at = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
            }));
        }
        catch { }
    }

    public void ClearProgress()
    {
        try
        {
            var file = Path.Combine(_paths.DataDir, "progress.json");
            if (File.Exists(file)) File.Delete(file);
        }
        catch { }
    }

    private static int Percent(ApplyProgress p)
        => p.TotalBytes <= 0 ? 100 : (int)(p.DoneBytes * 100 / p.TotalBytes);

    /// <summary>
    /// 本次更新的进度泵：串行发送 /api/progress（同一时间最多一个在途请求），
    /// 只有下载阶段且字节有增长才发送（不制造“假进展”）；服务端声明 lease_probe 时，
    /// 额外每 10 秒用相同 done/total 做一次纯租约探活（新服务端不会据此刷新 last_progress）。
    /// 收到 revoked=true → 记原因并取消本次 runCts → 引擎的 HTTP 读取/写入与提交前检查真正取消。
    /// </summary>
    private sealed class LeaseProgressPump : IProgress<ApplyProgress>
    {
        public const int ReasonRevoked = 1;
        private const int ProgressIntervalMs = 2000;
        private const int ProbeIntervalMs = 10000;
        private const int RetryBaseMs = 2000;
        private const int RetryMaxMs = 30000;
        private readonly UpdateClient _owner;
        private readonly string _lease;
        private readonly CancellationTokenSource _runCts;
        private readonly CancellationTokenSource _loopCts;
        private readonly bool _probe;
        private readonly int _requestTimeoutMs;
        private readonly object _lock = new();
        private long _done, _total;
        private bool _hasDownload;
        private int _stopReason;
        private volatile bool _stopped;
        private Task? _loop;

        public LeaseProgressPump(UpdateClient owner, string lease, CancellationTokenSource runCts, bool probe, int requestTimeoutMs)
        {
            _owner = owner;
            _lease = lease ?? "";
            _runCts = runCts;
            _probe = probe && _lease.Length > 0;
            _requestTimeoutMs = Math.Max(1, requestTimeoutMs);
            _loopCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
        }

        public int StopReason => Volatile.Read(ref _stopReason);

        public void Start()
        {
            if (_lease.Length == 0) return;   // 没租约（旧服务端/异常）→ 不发进度
            _loop = Task.Run(() => LoopAsync(_loopCts.Token));
        }

        public void Report(ApplyProgress p)
        {
            if (_stopped) return;    // run 已结束：丢弃迟到回调，别写 progress.json 污染下一轮
            _owner.WriteProgress(p);
            _owner._log("  " + p.Phase + " " + Percent(p) + "% " + (p.File ?? ""));
            // 只有下载字节增长才算“进展”；extract/verify 阶段的 0/1、1/1 不能拿来刷 last_progress
            if (!string.Equals(p.Phase, "download", StringComparison.Ordinal)) return;
            lock (_lock)
            {
                _done = p.DoneBytes;
                _total = p.TotalBytes;
                _hasDownload = true;
            }
        }

        /// <summary>
        /// 串行租约监控循环（每 2s 一拍，同一时间最多一个在途请求）。
        /// · 只有服务端成功回应后才把 done/total 记为“已确认”，并刷新 lastSuccessMs；
        ///   失败/超时不算确认 → 同一进度仍满足 grew，会在下次允许时重试（旧服务端无探活能力也成立）。
        /// · 单次请求用链接令牌 _requestTimeoutMs 截断（HttpClient 默认 90s 太长；超时抛 TaskCanceledException
        ///   但 tk 未取消 → 按可恢复通信失败处理，不会关停监控）。
        /// · 失败退避：2s 起指数翻倍，封顶 30s；只要 run 还活着就一直重试（有界退避，不静默放弃）。
        /// · 仅当 tk 确实已取消（调用者取消 / 撤销后 runCts.Cancel / StopAsync）才退出循环。
        /// </summary>
        private async Task LoopAsync(CancellationToken tk)
        {
            long confirmedDone = -1, confirmedTotal = -1;   // 服务端已确认的进度
            long lastSuccessMs = 0;                          // 上次成功确认时刻（用于探活节拍）
            long nextAttemptMs = 0;                          // 失败退避：在此之前不再发请求
            int failures = 0;
            try
            {
                while (!tk.IsCancellationRequested)
                {
                    try { await Task.Delay(ProgressIntervalMs, tk).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }

                    long done, total; bool has;
                    lock (_lock) { done = _done; total = _total; has = _hasDownload; }
                    if (!has) continue;

                    long nowMs = Environment.TickCount64;
                    bool grew = done != confirmedDone || total != confirmedTotal;
                    bool probeDue = _probe && lastSuccessMs != 0 && nowMs - lastSuccessMs >= ProbeIntervalMs;
                    if (!grew && !probeDue) continue;   // 没有新进度、也不到探活拍
                    if (nowMs < nextAttemptMs) continue; // 上一次失败还在退避窗口内

                    bool revoked;
                    try
                    {
                        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(tk);
                        reqCts.CancelAfter(_requestTimeoutMs);
                        var resp = await _owner._api.ProgressAsync(_owner._id.DeviceId, _owner._id.Token,
                            _lease, done, total, reqCts.Token).ConfigureAwait(false);
                        revoked = resp.Revoked;
                    }
                    catch (OperationCanceledException) when (tk.IsCancellationRequested)
                    {
                        break;   // 只有循环令牌确实取消才退出（调用者取消 / StopAsync / 已处理的撤销）
                    }
                    catch (Exception)
                    {
                        // 单次请求超时（TaskCanceledException 但 tk 未取消）或网络异常：可恢复通信失败。
                        // 不更新 confirmedDone/lastSuccessMs → 同一进度仍会重试；指数退避，封顶 30s。
                        failures++;
                        int backoff = (int)Math.Min(RetryMaxMs, RetryBaseMs * (1L << Math.Min(10, failures - 1)));
                        nextAttemptMs = nowMs + backoff;
                        continue;
                    }

                    // 请求成功：这一刻才把该进度记为“服务端已确认”
                    failures = 0;
                    nextAttemptMs = 0;
                    lastSuccessMs = Environment.TickCount64;
                    confirmedDone = done;
                    confirmedTotal = total;
                    if (revoked)
                    {
                        Interlocked.CompareExchange(ref _stopReason, ReasonRevoked, 0);
                        try { _runCts.Cancel(); } catch { }
                        break;
                    }
                }
            }
            catch { }
        }

        public async Task StopAsync()
        {
            _stopped = true;
            try { _loopCts.Cancel(); } catch { }
            if (_loop is not null)
            {
                try { await _loop.ConfigureAwait(false); } catch { }
            }
            try { _loopCts.Dispose(); } catch { }
        }
    }
}
