using System.Text;
using GTA6Box.Core;

namespace GTA6Box.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        if (args.Length == 0) { PrintHelp(); return 1; }

        var command = args[0].ToLowerInvariant();
        var opts = Parse(args.Skip(1).ToArray());

        try
        {
            switch (command)
            {
                case "selftest": return Selftest.Run(Get(opts, "root")).GetAwaiter().GetResult();
                case "status": return Status(opts);
                case "plan": return PlanCmd(opts);
                case "apply": return ApplyCmd(opts);
                case "rollback": return RollbackCmd(opts);
                case "confirm": return ConfirmCmd(opts);
                case "bootfail": return BootFailCmd(opts);
                case "pack": return PackCmd(opts);
                case "verify": return VerifyCmd(opts);
                case "help" or "-h" or "--help": PrintHelp(); return 0;
                default: Console.Error.WriteLine("未知命令: " + command); PrintHelp(); return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("错误: " + ex.Message);
            return 2;
        }
    }

    private static AppPaths Paths(Dictionary<string, string> opts) => new(Require(opts, "root"));

    /// <summary>manifest 是 http 就走来 HTTP 下载源，否则走本地目录源。</summary>
    private static IByteSource SourceFor(Dictionary<string, string> opts)
    {
        var manifestArg = Require(opts, "manifest");
        if (manifestArg.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            manifestArg.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var cut = manifestArg.LastIndexOf('/');
            var baseUrl = cut > 0 ? manifestArg[..(cut + 1)] : manifestArg + "/";
            return new HttpByteSource(baseUrl);
        }
        return new LocalDirectorySource(SourceDir(opts));
    }

    /// <summary>payload 源目录：--src 指定，缺省用 manifest 所在目录。</summary>
    private static string SourceDir(Dictionary<string, string> opts)
    {
        var src = Get(opts, "src");
        if (src is not null) return src;
        var manifest = Path.GetFullPath(Require(opts, "manifest"));
        return Path.GetDirectoryName(manifest)!;
    }

    private static int Status(Dictionary<string, string> opts)
    {
        var paths = Paths(opts);
        Console.WriteLine("根目录      : " + paths.Root);
        Console.WriteLine("当前版本    : " + (paths.ReadCurrent() ?? "(未安装)"));
        Console.WriteLine("上一版本    : " + (paths.ReadPrev() ?? "(无)"));
        var engine = new UpdateEngine(paths, new LocalDirectorySource(paths.Root));
        Console.WriteLine("待确认版本  : " + (engine.PendingVersion() ?? "(无)"));
        if (Directory.Exists(paths.VersionsDir))
        {
            Console.WriteLine("版本目录:");
            foreach (var dir in Directory.GetDirectories(paths.VersionsDir))
            {
                var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
                var bytes = files.Sum(f => new FileInfo(f).Length);
                var mark = File.Exists(Path.Combine(dir, ".bad")) ? " [已标记坏版本]"
                         : File.Exists(Path.Combine(dir, ".pending")) ? " [待确认]" : "";
                Console.WriteLine("  " + Path.GetFileName(dir).PadRight(12) + " " + files.Length.ToString().PadLeft(4)
                                  + " 文件 " + (bytes / 1024.0 / 1024.0).ToString("F1").PadLeft(8) + " MB" + mark);
            }
        }
        return 0;
    }

    private static int PlanCmd(Dictionary<string, string> opts)
    {
        var paths = Paths(opts);
        var manifest = Manifest.LoadAsync(Require(opts, "manifest")).GetAwaiter().GetResult();
        var engine = new UpdateEngine(paths, SourceFor(opts));
        var plan = engine.PlanAsync(manifest).GetAwaiter().GetResult();
        Console.WriteLine("当前 " + (plan.CurrentVersion ?? "(未安装)") + "  ->  目标 " + plan.TargetVersion);
        if (plan.BlockedReason is not null) Console.WriteLine("阻塞: " + plan.BlockedReason);
        Console.WriteLine("需要下载 " + (plan.BytesToFetch / 1024.0).ToString("F1") + " KB，已是最新=" + plan.UpToDate);
        foreach (var f in plan.Files)
            Console.WriteLine("  " + f.Change.ToString().PadRight(8) + " " + f.File.RelativePath.PadRight(56)
                              + " " + (f.File.Size / 1024.0).ToString("F1").PadLeft(9) + " KB");
        return 0;
    }

    private static int ApplyCmd(Dictionary<string, string> opts)
    {
        var paths = Paths(opts);
        var manifest = Manifest.LoadAsync(Require(opts, "manifest")).GetAwaiter().GetResult();
        var engine = new UpdateEngine(paths, SourceFor(opts));
        var last = -1;
        var progress = new Progress<ApplyProgress>(p =>
        {
            var pct = p.TotalBytes <= 0 ? 100 : (int)(p.DoneBytes * 100 / p.TotalBytes);
            if (pct >= last + 10 || pct == 100)
            {
                last = pct;
                Console.WriteLine("  [" + pct.ToString().PadLeft(3) + "%] " + p.Phase.PadRight(8) + " " + (p.File ?? ""));
            }
        });
        var result = engine.ApplyAsync(manifest, progress).GetAwaiter().GetResult();
        if (!result.Success) { Console.WriteLine("失败: " + result.Error); return 1; }
        Console.WriteLine("完成: " + (result.PreviousVersion ?? "(无)") + " -> " + result.AppliedVersion
                          + "，写入 " + result.FilesWritten + " 个文件，下载 "
                          + (result.BytesFetched / 1024.0).ToString("F1") + " KB");
        return 0;
    }

    private static int RollbackCmd(Dictionary<string, string> opts)
    {
        var paths = Paths(opts);
        var engine = new UpdateEngine(paths, new LocalDirectorySource(paths.Root));
        var reason = Get(opts, "reason") ?? "manual";
        var result = engine.RollbackAsync(reason).GetAwaiter().GetResult();
        if (!result.Success) { Console.WriteLine("回滚失败: " + result.Error); return 1; }
        Console.WriteLine("已回滚: " + result.PreviousVersion + " -> " + result.AppliedVersion + "（" + reason + "）");
        return 0;
    }

    private static int ConfirmCmd(Dictionary<string, string> opts)
    {
        var paths = Paths(opts);
        var version = Get(opts, "version") ?? paths.ReadCurrent();
        if (version is null) { Console.Error.WriteLine("没有当前版本"); return 1; }
        new UpdateEngine(paths, new LocalDirectorySource(paths.Root)).ConfirmBoot(version);
        Console.WriteLine("已确认启动正常: " + version);
        return 0;
    }

    private static int BootFailCmd(Dictionary<string, string> opts)
    {
        var paths = Paths(opts);
        var version = Get(opts, "version") ?? paths.ReadCurrent();
        if (version is null) { Console.Error.WriteLine("没有当前版本"); return 1; }
        var engine = new UpdateEngine(paths, new LocalDirectorySource(paths.Root));
        var count = engine.RecordBootFailure(version);
        Console.WriteLine("记录启动失败 " + version + " 第 " + count + " 次，需要回滚=" + engine.ShouldWatchdogRollback());
        return 0;
    }

    private static int VerifyCmd(Dictionary<string, string> opts)
    {
        var paths = Paths(opts);
        var manifest = Manifest.LoadAsync(Require(opts, "manifest")).GetAwaiter().GetResult();
        var version = Get(opts, "version") ?? paths.ReadCurrent();
        if (version is null) { Console.WriteLine("没有已安装版本"); return 1; }
        var dir = paths.VersionDir(version);
        if (!Directory.Exists(dir)) { Console.WriteLine("版本目录不存在: " + dir); return 1; }

        var bad = 0;
        foreach (var f in manifest.Files)
        {
            var local = Path.Combine(dir, Manifest.SafeRelative(f.RelativePath));
            if (!File.Exists(local)) { Console.WriteLine("  MISSING " + f.RelativePath); bad++; continue; }
            var len = new FileInfo(local).Length;
            if (len != f.Size) { Console.WriteLine("  BADSIZE " + f.RelativePath + " " + len + "/" + f.Size); bad++; continue; }
            var hash = FileHasher.Sha256Async(local).GetAwaiter().GetResult();
            if (!string.Equals(hash, f.Sha256, StringComparison.OrdinalIgnoreCase))
            { Console.WriteLine("  BADHASH " + f.RelativePath); bad++; }
        }
        Console.WriteLine(bad == 0
            ? "OK: " + version + " 的 " + manifest.Files.Count + " 个文件与清单完全一致"
            : "FAIL: " + bad + " 个文件不一致");
        return bad == 0 ? 0 : 1;
    }

    private static int PackCmd(Dictionary<string, string> opts)
    {
        var src = Require(opts, "src");
        var version = Require(opts, "version");
        var outPath = Path.GetFullPath(Require(opts, "out"));
        var excludes = (Get(opts, "exclude") ?? "*.log").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var baseUrl = Get(opts, "base-url")?.TrimEnd('/');
        var excludePaths = (Get(opts, "exclude-path") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Replace('\\', '/').TrimEnd('/'))
            .Where(p => p.Length > 0)
            .ToArray();

        var files = new List<ManifestFile>();
        foreach (var path in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, path).Replace('\\', '/');
            if (string.Equals(Path.GetFullPath(path), outPath, StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileName(path);
            if (excludes.Any(e => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(e, name, ignoreCase: true)))
                continue;
            if (excludePaths.Any(x => rel.Equals(x, StringComparison.OrdinalIgnoreCase)
                                      || rel.StartsWith(x + "/", StringComparison.OrdinalIgnoreCase)))
                continue;
            var info = new FileInfo(path);
            files.Add(new ManifestFile
            {
                RelativePath = rel,
                Size = info.Length,
                Sha256 = FileHasher.Sha256Async(path).GetAwaiter().GetResult(),
                Url = baseUrl is null ? rel : baseUrl + "/" + rel,
                // DLSS/Streamline 组件首装先不下，装好后由客户端后台补，能省 65MB 首装体积
                Optional = rel.StartsWith("nvidia-sdk/", StringComparison.OrdinalIgnoreCase),
            });
        }

        files.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        var manifest = new Manifest
        {
            Latest = version,
            Files = files,
            TotalBytes = files.Sum(x => x.Size),
            Rollout = "gray",
        };

        var clientExe = Get(opts, "client-exe");
        var clientVer = Get(opts, "client-version");
        var clientBase = Get(opts, "client-url-base")?.TrimEnd('/');
        if (clientExe is not null && clientVer is not null && clientBase is not null)
        {
            if (!File.Exists(clientExe)) throw new FileNotFoundException("客户端 exe 不存在: " + clientExe);
            var info = new FileInfo(clientExe);
            manifest.Client = new ClientInfo
            {
                Version = clientVer,
                Url = clientBase + "/c/" + Uri.EscapeDataString(Path.GetFileName(clientExe)),
                Sha256 = FileHasher.Sha256Async(clientExe).GetAwaiter().GetResult(),
                Size = info.Length,
            };
            Console.WriteLine("客户端: " + clientVer + " / " + (info.Length / 1024.0 / 1024.0).ToString("F1")
                              + " MB / " + Path.GetFileName(clientExe));
        }
        manifest.Validate();

        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, manifest.ToJson());
        Console.WriteLine("清单: " + outPath);
        Console.WriteLine("版本 " + version + " / " + files.Count + " 个文件 / "
                          + (manifest.TotalBytes / 1024.0 / 1024.0).ToString("F1") + " MB");
        foreach (var x in files.OrderByDescending(x => x.Size).Take(10))
            Console.WriteLine("  " + (x.Size / 1024.0).ToString("F1").PadLeft(10) + " KB  " + x.RelativePath);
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

    private static string Require(Dictionary<string, string> opts, string key)
        => Get(opts, key) ?? throw new ArgumentException("缺少参数 --" + key);

    private static void PrintHelp()
    {
        Console.WriteLine(@"gta6box — 更新引擎测试台 / 发布工具

用法:
  gta6box selftest [--root <目录>]                    跑全部场景（默认 GTABOX_WORK 或 %TEMP%）
  gta6box status      --root <目录>                    看当前版本 / 版本目录 / 待确认标记
  gta6box plan        --root <目录> --manifest <文件> [--src <payload目录>]
  gta6box apply       --root <目录> --manifest <文件> [--src <payload目录>]
  gta6box verify      --root <目录> --manifest <文件> [--version 版本]
  gta6box rollback    --root <目录> [--reason 文字]
  gta6box confirm     --root <目录> [--version 版本]    确认新版本启动正常（清看门狗标记）
  gta6box bootfail    --root <目录> [--version 版本]    记一次启动失败（看门狗计数）
  gta6box pack        --src <目录> --version 版本 --out <清单.json> [--exclude *.log,*.md]
                      [--exclude-path 相对路径] [--base-url URL]
                      [--client-exe <exe> --client-version 0.1.1 --client-url-base https://域名/gta6]");
    }
}
