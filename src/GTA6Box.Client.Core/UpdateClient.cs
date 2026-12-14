using GTA6Box.Core;

namespace GTA6Box.Client.Core;

public sealed record ClientRun(
    bool Updated,
    bool UpToDate,
    string? Error,
    int RetryAfter,
    string? FromVersion,
    string? ToVersion,
    long BytesFetched);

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
    private volatile bool _paused;

    public UpdateClient(AppPaths paths, AppConfig cfg, DeviceIdentity id, Action<string> log)
    {
        _paths = paths;
        _cfg = cfg;
        _id = id;
        _log = message =>
        {
            ClientLog.Append(paths.Root, message);
            log(message);
        };
        _api = new ApiClient(cfg.Server);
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
            return new ClientRun(false, false, null, 300, cur0, cur0, 0);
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
            return new ClientRun(false, false, null, wait, current, null, 0);
        }

        var manifest = claim.Manifest;
        if (manifest is null)
        {
            await ReportAsync("apply_failed", null, false, "claim 没带 manifest", ct).ConfigureAwait(false);
            return new ClientRun(false, false, "claim 没带 manifest", 0, current, null, 0);
        }

        if (!force && string.Equals(current, manifest.Latest, StringComparison.OrdinalIgnoreCase))
        {
            _log("已是最新 " + current + "，释放名额");
            await ReportAsync("up_to_date", current, true, null, ct).ConfigureAwait(false);
            return new ClientRun(false, true, null, 0, current, current, 0);
        }

        var blocked = ReadBlocked();
        if (blocked is not null && string.Equals(blocked.Version, manifest.Latest, StringComparison.OrdinalIgnoreCase))
        {
            _log("版本 " + manifest.Latest + " 已被本机标记为不可用（" + blocked.Reason + "），等新版本再试");
            await ReportAsync("apply_failed", manifest.Latest, false, "locally blocked", ct).ConfigureAwait(false);
            return new ClientRun(false, true, null, 0, current, current, 0);
        }
        if (blocked is not null) ClearBlock();

        if (_paused)
        {
            _paused = false;
            _log("已被插队，本次跳过下载，等下一轮");
            await ReportAsync("paused", current, false, "preempted by admin boost", ct).ConfigureAwait(false);
            return new ClientRun(false, false, null, 90, current, null, 0);
        }

        _log("开始更新 " + (current ?? "(未安装)") + " -> " + manifest.Latest);
        var source = Source("/f/" + manifest.Latest + "/");
        var engine = new UpdateEngine(_paths, source);

        var lease = claim.Lease ?? "";
        var lastSent = DateTime.MinValue;
        ClearProgress();
        var progress = new Progress<ApplyProgress>(p =>
        {
            WriteProgress(p);
            var now = DateTime.UtcNow;
            if ((now - lastSent).TotalSeconds < 2) return;
            lastSent = now;
            _ = SendProgress(lease, p.DoneBytes, p.TotalBytes);
            _log("  " + p.Phase + " " + Percent(p) + "% " + (p.File ?? ""));
        });

        ApplyResult result;
        try
        {
            // 服务端标了 archive 就走整包：下载一个 zip 再本地解压，省一半带宽
            result = manifest is { Mode: "archive", Archive: not null }
                ? await engine.ApplyArchiveAsync(WithPickedArchive(manifest), progress, ct).ConfigureAwait(false)
                : await engine.ApplyAsync(manifest, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ClearProgress();
            _log("更新异常: " + ex.Message);
            await ReportAsync("apply_failed", manifest.Latest, false, ex.Message, ct).ConfigureAwait(false);
            return new ClientRun(false, false, ex.Message, 0, current, null, 0);
        }
        if (!result.Success)
        {
            ClearProgress();
            _log("更新失败: " + result.Error);
            await ReportAsync("apply_failed", manifest.Latest, false, result.Error, ct).ConfigureAwait(false);
            return new ClientRun(false, false, result.Error, 0, current, null, result.BytesFetched);
        }

        engine.CleanupStale(manifest.Latest);
        ClearProgress();
        await ReportAsync("applied", manifest.Latest, true, "bytes=" + result.BytesFetched, ct)
            .ConfigureAwait(false);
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

        return new ClientRun(true, false, null, 0, current, manifest.Latest, result.BytesFetched);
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

    private async Task SendProgress(string lease, long done, long total)
    {
        try
        {
            if (lease.Length == 0) return;
            await _api.ProgressAsync(_id.DeviceId, _id.Token, lease, done, total, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch { }
    }
}
