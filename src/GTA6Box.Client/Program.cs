using System.Text;
using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Client;

internal static class Program
{
    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        var opts = Parse(args);
        var command = args.Length > 0 && !args[0].StartsWith("--") ? args[0].ToLowerInvariant() : "help";
        if (command == "help" || args.Contains("--help")) { PrintHelp(); return 0; }

        var root = Get(opts, "root") ?? DefaultRoot();

        AppPaths paths;
        AppConfig cfg;
        DeviceIdentity identity;
        try
        {
            paths = new AppPaths(root);
            paths.EnsureLayout();
            cfg = AppConfig.Load(root);
            if (Get(opts, "server") is { } server) { cfg.Server = server.TrimEnd('/'); cfg.Save(root); }
            identity = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
            if (Get(opts, "fingerprint") is { } fp) identity.Fingerprint = fp;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("错误: 无法准备安装目录 " + root + "（磁盘满/权限不足？）：" + ex.Message);
            return 2;
        }

        void Log(string message) => Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message);
        try { GameExtractor.PrepareBundled(root); } catch { }

        try
        {
            switch (command)
            {
                case "update": return Update(paths, cfg, identity, Log, opts);
                case "status": return Status(paths, cfg, identity);
                case "locate": return Locate(cfg, Log, opts);
                case "launch": return Launch(paths, cfg, identity, Log, opts);
                case "close": return Close(Log);
                case "confirm": return Confirm(paths, cfg, identity, Log);
                case "bootfail": return BootFail(paths, cfg, identity, Log).GetAwaiter().GetResult();
                case "rollback": return Rollback(paths, cfg, identity, Log, opts).GetAwaiter().GetResult();
                case "extract": return Extract(Log, opts);
                case "verify-game": return VerifyGame(Log, opts);
                case "scan": return ScanAll(Log).GetAwaiter().GetResult();
                case "hardware": return Hardware(root, Log);
                case "adopt": return Adopt(Log, opts);
                case "activate": return Activate(paths, cfg, identity, Log, opts).GetAwaiter().GetResult();
                case "claim": return Claim(paths, cfg, identity, Log).GetAwaiter().GetResult();
                case "release": return Release(paths, cfg, identity, Log).GetAwaiter().GetResult();
                default: PrintHelp(); return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("错误: " + ex.Message);
            return 2;
        }
    }

    private static string DefaultRoot()
    {
        var d = Path.Combine("D:" + Path.DirectorySeparatorChar, "GTA6Box");
        if (Directory.Exists("D:" + Path.DirectorySeparatorChar)) return d;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GTA6Box");
    }

    private static int Update(AppPaths paths, AppConfig cfg, DeviceIdentity id, Action<string> log,
        Dictionary<string, string> opts)
    {
        var force = opts.ContainsKey("force");
        var client = new UpdateClient(paths, cfg, id, log);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(60));
        var run = client.RunOnceAsync(force, cts.Token).GetAwaiter().GetResult();

        if (run.Error is not null) { Console.WriteLine("失败: " + run.Error); return 1; }
        if (run.UpToDate) { Console.WriteLine("已是最新: " + run.ToVersion); return 0; }
        if (!run.Updated) { Console.WriteLine("未更新，服务端建议 " + run.RetryAfter + " 秒后再试"); return 3; }
        Console.WriteLine("完成: " + (run.FromVersion ?? "(无)") + " -> " + run.ToVersion
                          + "，下载 " + (run.BytesFetched / 1024.0).ToString("F1") + " KB");
        return 0;
    }

    /// <summary>全盘扫描（排障/支持用）：找游戏本体或分卷压缩包。</summary>
    private static async Task<int> ScanAll(Action<string> log)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await GameScanner.ScanAsync((dirs, cur) =>
        {
            if (dirs % 2000 == 0) log("扫描 " + dirs + " 个目录… " + cur);
        }, CancellationToken.None, log).ConfigureAwait(false);
        sw.Stop();
        Console.WriteLine("结果: " + result.Status);
        if (result.GameDir is not null) Console.WriteLine("游戏目录: " + result.GameDir);
        if (result.ArchiveDir is not null)
            Console.WriteLine("压缩包目录: " + result.ArchiveDir + "（" + result.PartCount + " 卷 / "
                              + (result.PartBytes / 1024.0 / 1024 / 1024).ToString("F1") + " GB）");
        Console.WriteLine("扫描目录: " + result.DirsScanned + "，耗时 " + sw.Elapsed.TotalSeconds.ToString("F1") + " 秒");
        return result.Status == GameStatus.NotFound ? 3 : 0;
    }

    private static int Status(AppPaths paths, AppConfig cfg, DeviceIdentity id)
    {
        Console.WriteLine("安装根目录 : " + paths.Root);
        Console.WriteLine("服务端     : " + cfg.Server);
        Console.WriteLine("当前版本   : " + (paths.ReadCurrent() ?? "(未安装)"));
        Console.WriteLine("上一版本   : " + (paths.ReadPrev() ?? "(无)"));
        var engine = new UpdateEngine(paths, new LocalDirectorySource(paths.Root));
        Console.WriteLine("待确认版本 : " + (engine.PendingVersion() ?? "(无)"));
        Console.WriteLine("设备指纹   : " + id.Fingerprint);
        Console.WriteLine("设备 ID    : " + (id.Registered ? id.DeviceId : "(未注册)"));
        var loc = GameLocator.Locate(cfg.GameDir, null, cfg.ArchiveDir);
        Console.WriteLine("游戏状态   : " + Describe(loc));
        return 0;
    }

    private static string Describe(GameLocation loc) => loc.Status switch
    {
        GameStatus.Found => "已解压 " + loc.GameDir,
        GameStatus.NeedsExtract => "需要解压 (" + loc.PartCount + " 卷 " + (loc.PartBytes / 1024.0 / 1024.0 / 1024.0).ToString("F1") + " GB) " + loc.ArchiveDir,
        _ => "没找到（需要用户指定目录）",
    };

    private static int Locate(AppConfig cfg, Action<string> log, Dictionary<string, string> opts)
    {
        if (opts.ContainsKey("save"))
        {
            var root = Get(opts, "root")!;
            var picked = GameLocator.EnsureSelected(root, cfg, log);
            Console.WriteLine(picked is null ? "没有自动识别到游戏目录" : "已自动选择并保存: " + picked);
            return picked is null ? 5 : 0;
        }

        var loc = GameLocator.Locate(Get(opts, "dir") ?? cfg.GameDir, log, cfg.ArchiveDir);
        Console.WriteLine("状态: " + loc.Status);
        if (loc.GameDir is not null) Console.WriteLine("目录: " + loc.GameDir);
        if (loc.ExePath is not null) Console.WriteLine("主程序: " + loc.ExePath);
        if (loc.ArchiveDir is not null) Console.WriteLine("压缩包: " + loc.ArchiveDir + " (" + loc.PartCount + " 卷)");
        return loc.Status == GameStatus.Found ? 0 : (loc.Status == GameStatus.NeedsExtract ? 4 : 5);
    }

    private static int Launch(AppPaths paths, AppConfig cfg, DeviceIdentity id, Action<string> log,
        Dictionary<string, string> opts)
    {
        var loc = GameLocator.Locate(cfg.GameDir, log);
        if (loc.Status != GameStatus.Found || loc.ExePath is null)
        {
            Console.WriteLine("不能启动：" + Describe(loc));
            return 4;
        }
        if (GameLauncher.IsRunning()) { Console.WriteLine("游戏已经在跑了"); return 0; }

        var payload = paths.ReadCurrent() is { } ver ? paths.VersionDir(ver) : cfg.PayloadDir;
        var script = Get(opts, "script") ?? cfg.LaunchScript;
        var psi = GameLauncher.BuildStart(payload, loc.ExePath, script, seriesS: true, frameGenX: 6);
        var proc = System.Diagnostics.Process.Start(psi);
        log("已拉起游戏（脚本 " + script + "，pid " + (proc?.Id.ToString() ?? "?") + "）");

        Thread.Sleep(3000);
        if (GameLauncher.IsRunning())
        {
            new UpdateClient(paths, cfg, id, log).ConfirmBoot();
            return 0;
        }
        new UpdateClient(paths, cfg, id, log).ReportBootFailureAsync(CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine("3 秒内没看到游戏进程，已记一次启动失败");
        return 5;
    }

    private static int Close(Action<string> log)
    {
        var ok = GameLauncher.CloseGame(TimeSpan.FromSeconds(30));
        log(ok ? "游戏已正常退出" : "30 秒没退出，已强杀");
        return ok ? 0 : 1;
    }

    private static int Confirm(AppPaths paths, AppConfig cfg, DeviceIdentity id, Action<string> log)
    {
        new UpdateClient(paths, cfg, id, log).ConfirmBoot();
        return 0;
    }

    private static async Task<int> BootFail(AppPaths paths, AppConfig cfg, DeviceIdentity id, Action<string> log)
    {
        await new UpdateClient(paths, cfg, id, log).ReportBootFailureAsync(CancellationToken.None);
        return 0;
    }

    private static async Task<int> Rollback(AppPaths paths, AppConfig cfg, DeviceIdentity id, Action<string> log,
        Dictionary<string, string> opts)
    {
        var engine = new UpdateEngine(paths, new LocalDirectorySource(paths.Root));
        var result = await engine.RollbackAsync(Get(opts, "reason") ?? "manual");
        if (!result.Success) { Console.WriteLine("回滚失败: " + result.Error); return 1; }
        log("已回滚到 " + result.AppliedVersion);
        return 0;
    }

    private static int Extract(Action<string> log, Dictionary<string, string> opts)
    {
        var from = Get(opts, "from") ?? throw new ArgumentException("缺少 --from <压缩包目录>");
        var to = Get(opts, "to") ?? throw new ArgumentException("缺少 --to <解压目标目录>");
        var minFreeGb = int.TryParse(Get(opts, "min-free-gb") ?? "500", out var g) ? g : 500;
        var dryRun = opts.ContainsKey("dry-run");
        var keep = opts.ContainsKey("keep-archives");

        var plan = GameExtractor.Plan(from, to, minFreeGb * 1024L * 1024 * 1024);
        Console.WriteLine("压缩包目录 : " + plan.ArchiveDir);
        Console.WriteLine("目标目录   : " + plan.TargetDir);
        Console.WriteLine("情况       : " + plan.Describe());
        Console.WriteLine("可以解压   : " + plan.CanExtract + (plan.Reason is null ? "" : "（" + plan.Reason + "）"));

        if (dryRun)
        {
            Console.WriteLine("dry-run：不写盘");
            return plan.CanExtract ? 0 : 4;
        }
        if (!plan.CanExtract) return 4;

        var lastPct = -1;
        var progress = new Progress<ExtractProgress>(p =>
        {
            if (p.Phase == "extract" && p.Percent / 5 != lastPct)
            {
                lastPct = p.Percent / 5;
                Console.WriteLine("  [" + p.Percent.ToString().PadLeft(3) + "%] " + (p.Current ?? ""));
            }
            else if (p.Phase != "extract" && p.Current is not null)
            {
                Console.WriteLine("  " + p.Current);
            }
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromHours(6));
        var result = GameExtractor.RunAsync(plan, progress, deleteArchives: !keep, cts.Token)
            .GetAwaiter().GetResult();

        if (!result.Success)
        {
            Console.WriteLine("解压失败: " + result.Error);
            Console.WriteLine("压缩包未删除（失败一律不删）");
            return 1;
        }
        Console.WriteLine("解压成功：" + result.FilesExtracted + " 个文件，清单 " + result.FilesListed
                          + " 项 / " + (result.BytesListed / 1024.0 / 1024 / 1024).ToString("F1") + " GB");
        Console.WriteLine("校验：" + (result.BytesExtracted / 1024.0 / 1024 / 1024).ToString("F1") + " GB 落盘");
        Console.WriteLine("压缩包已删除: " + result.ArchivesDeleted);
        if (GameExtractor.HasMarkers(to)) Console.WriteLine("四件套齐全，可以直接启动");
        else Console.WriteLine("注意：四件套不全（可能主程序在独立的 exe 目录里，需要手工补）");
        return 0;
    }

    private static async Task<int> Activate(AppPaths paths, AppConfig cfg, DeviceIdentity id,
        Action<string> log, Dictionary<string, string> opts)
    {
        var code = Get(opts, "code");
        if (string.IsNullOrWhiteSpace(code)) { log("用法: activate --code GTA6-XXXX-XXXX-XXXX"); return 1; }
        using var api = new ApiClient(cfg.Server);
        try
        {
            var reg = await api.RegisterAsync(id.Fingerprint, UpdateClient.ClientVersion, null,
                CancellationToken.None, code).ConfigureAwait(false);
            id.DeviceId = reg.DeviceId;
            id.Token = reg.Token;
            id.FirstSeen = DateTime.Now.ToString("s");
            id.Save(Path.Combine(paths.DataDir, "device.json"));
            log("激活成功: 设备 " + reg.DeviceId + (reg.IsNew ? "（新绑定）" : "（本机已绑定）"));
            return 0;
        }
        catch (ActivationException ex)
        {
            log("激活失败: " + ex.Message);
            return 3;
        }
    }

    private static int Adopt(Action<string> log, Dictionary<string, string> opts)
    {
        var target = Get(opts, "to");
        var archiveDir = Get(opts, "from") ?? "";
        if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
        {
            log("用法: adopt --from <压缩包目录> --to <解压目录>");
            return 1;
        }

        var gameRoot = GameExtractor.ResolveGameRoot(target);
        log("真实游戏目录: " + gameRoot);
        var masterSrc = GameExtractor.FindMasterExe(archiveDir) ?? "";
        var masterDst = Path.Combine(gameRoot, "game_scarlett_master.exe");
        if (!File.Exists(masterDst) && masterSrc.Length > 0 && File.Exists(masterSrc))
        {
            File.Copy(masterSrc, masterDst, true);
            log("主程序已放入");
        }
        GameExtractor.GameRoot = gameRoot;
        foreach (var m in new[] { "game_scarlett_master.exe", "gameos.xvd", "appxmanifest.xml", "MicrosoftGame.Config" })
            log("  " + (File.Exists(Path.Combine(gameRoot, m)) ? "OK   " : "缺失 ") + m);
        log("四件套齐全: " + GameExtractor.HasMarkers(gameRoot));
        return GameExtractor.HasMarkers(gameRoot) ? 0 : 5;
    }

    private static int Hardware(string root, Action<string> log)
    {
        var hw = HardwareDetect.Detect(root);
        log("显卡  : " + hw.Gpu + "（厂商 " + hw.Vendor + "）");
        log("显存  : " + (hw.VramMb > 0 ? hw.VramMb + " MB" : "未知"));
        log("屏幕  : " + hw.Width + "x" + hw.Height + "@" + hw.RefreshHz + "Hz");
        var path = SettingsProfile.Ensure(root);
        log("参数  : " + path);
        foreach (var line in File.ReadAllLines(path))
        {
            if (line.Contains("FG_TYPE") || line.Contains("MENU_RES") || line.Contains("TEXTURE")
                || line.Contains("MENU_PRESET") || line.Contains("FRAMEGEN") || line.Contains("MENU_FPS"))
                log("        " + line);
        }
        return 0;
    }

    private static int VerifyGame(Action<string> log, Dictionary<string, string> opts)
    {
        var dir = Get(opts, "dir") ?? throw new ArgumentException("缺少 --dir <游戏目录>");
        var ok = GameExtractor.HasMarkers(dir);
        foreach (var m in new[] { "game_scarlett_master.exe", "gameos.xvd", "appxmanifest.xml", "MicrosoftGame.Config" })
        {
            var p = Path.Combine(dir, m);
            Console.WriteLine((File.Exists(p) ? "  OK      " : "  MISSING ") + m);
        }
        Console.WriteLine(ok ? "四件套齐全" : "四件套不全");
        return ok ? 0 : 4;
    }

    private static async Task<int> Claim(AppPaths paths, AppConfig cfg, DeviceIdentity id, Action<string> log)
    {
        using var api = new ApiClient(cfg.Server);
        if (!id.Registered)
        {
            var reg = await api.RegisterAsync(id.Fingerprint, UpdateClient.ClientVersion, paths.ReadCurrent(),
                CancellationToken.None);
            id.DeviceId = reg.DeviceId; id.Token = reg.Token;
            id.Save(Path.Combine(paths.DataDir, "device.json"));
            log("已注册: " + reg.DeviceId);
        }
        var claim = await api.ClaimAsync(id.DeviceId, id.Token, paths.ReadCurrent(), CancellationToken.None);
        if (claim.Granted)
        {
            log("拿到名额: lease=" + claim.Lease + " ttl=" + claim.Ttl + " latest=" + (claim.Manifest?.Latest ?? "?"));
            return 0;
        }
        log("没拿到名额: retry_after=" + claim.RetryAfter + " holder_age=" + claim.HolderAge);
        return 3;
    }

    private static async Task<int> Release(AppPaths paths, AppConfig cfg, DeviceIdentity id, Action<string> log)
    {
        using var api = new ApiClient(cfg.Server);
        if (!id.Registered) { log("还没注册"); return 1; }
        await api.ReportAsync(id.DeviceId, id.Token, "up_to_date", paths.ReadCurrent(), true, "manual release",
            CancellationToken.None);
        log("已释放名额");
        return 0;
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--")) continue;
            var key = a[2..];
            var value = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "1";
            map[key] = value;
        }
        return map;
    }

    private static string? Get(Dictionary<string, string> opts, string key)
        => opts.TryGetValue(key, out var v) ? v : null;

    private static void PrintHelp()
    {
        Console.WriteLine(@"GTA6Box 客户端

  update      [--root 目录] [--server URL] [--force]   注册/申领名额/下载/校验/切换
  status      [--root 目录]                            版本、设备、游戏状态
  locate      [--dir 目录] [--root 安装目录 --save]    找游戏本体；--save 自动识别并写回配置
  launch      [--script play.ps1|VIctory-RTX\scripts\play-nvidia.ps1]
  close                                                优雅关闭游戏
  confirm                                              确认当前版本启动正常（清看门狗）
  bootfail                                             记一次启动失败
  rollback    [--reason 文字]
  extract      --from <压缩包目录> --to <目标目录> [--dry-run] [--keep-archives] [--min-free-gb 500]
  verify-game  --dir <游戏目录>                        检查四件套
  hardware    [--root 安装目录]                        识别硬件 + 生成启动参数（自测用）
  adopt       --from <压缩包目录> --to <解压目录>        解压收尾：找真实根目录、放主程序、查四件套
  activate    --code GTA6-XXXX-XXXX-XXXX                 用激活码绑定这台机器
  claim                                                只申领名额（不下载，用于验证单槽）
  release                                              释放名额");
    }
}
