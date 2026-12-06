using System.Text;
using GTA6Box.Core;

namespace GTA6Box.Cli;

/// <summary>场景测试：全部跑在临时目录，不碰真实安装与用户数据。</summary>
internal static class Selftest
{
    private static int _passed;
    private static int _failed;

    private static readonly string[] Payload =
    {
        "darner.exe",
        "VIctory-RTX/scripts/play-nvidia.ps1",
        "nvidia-sdk/Streamline/bin/x64/sl.interposer.dll",
    };

    public static async Task<int> Run(string? rootArg)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        var baseDir = Environment.GetEnvironmentVariable("GTABOX_WORK");
        if (string.IsNullOrWhiteSpace(baseDir)) baseDir = Path.GetTempPath();
        var tmp = rootArg is null
            ? Path.Combine(baseDir, "GTA6Box-selftest")
            : Path.GetFullPath(rootArg);

        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        Directory.CreateDirectory(tmp);

        var srcA = Path.Combine(tmp, "src", "1.0.0");
        var srcB = Path.Combine(tmp, "src", "1.0.1");
        var install = Path.Combine(tmp, "install");
        Directory.CreateDirectory(install);

        WritePayload(srcA, darnerMb: 1, seed: 11);
        var m100 = BuildManifest("1.0.0", srcA);
        var m101 = BuildManifest("1.0.1", srcA);

        Console.WriteLine("临时目录: " + tmp);

        Section("S1 首次安装 + 校验 + 待确认标记");
        var paths = new AppPaths(install);
        var counting = new CountingSource(new LocalDirectorySource(srcA));
        var engine = new UpdateEngine(paths, counting);

        Directory.CreateDirectory(paths.DataDir);
        var userConfig = Path.Combine(paths.DataDir, "config.json");
        File.WriteAllText(userConfig, "{\"gameDir\":\"D:/GTA6/extracted\"}");

        var plan = await engine.PlanAsync(m100);
        Check("计划识别为首次安装", plan.CurrentVersion is null);
        Check("全部文件都要下载", plan.Files.All(f => f.Change == FileChange.Add));
        Check("待下载字节 = 清单总量", plan.BytesToFetch == m100.TotalBytes);

        var r1 = await engine.ApplyAsync(m100);
        Check("安装成功", r1.Success, r1.Error);
        Check("写入 3 个文件", r1.FilesWritten == 3, r1.FilesWritten.ToString());
        Check("current = 1.0.0", paths.ReadCurrent() == "1.0.0", paths.ReadCurrent());
        Check("prev 为空", paths.ReadPrev() is null, paths.ReadPrev());
        Check("目录树 hash 全对", await engine.VerifyTreeAsync(paths.VersionDir("1.0.0"), m100));
        Check("写了待确认标记 .pending", File.Exists(Path.Combine(paths.VersionDir("1.0.0"), ".pending")));
        Check("用户配置未被改动", File.ReadAllText(userConfig).Contains("gameDir"));
        engine.ConfirmBoot("1.0.0");
        Check("ConfirmBoot 清掉 .pending", !File.Exists(Path.Combine(paths.VersionDir("1.0.0"), ".pending")));

        Section("S2 已是最新：不重复下载");
        counting.Reset();
        var plan2 = await engine.PlanAsync(m100);
        Check("计划判定已是最新", plan2.UpToDate);
        var r2 = await engine.ApplyAsync(m100);
        Check("重复应用成功且无下载", r2.Success && r2.BytesFetched == 0);
        Check("实际没走下载通道", counting.Total == 0);

        Section("S3 跨版本增量：只下变化的文件");
        CopyTree(srcA, srcB);
        WritePayload(srcB, darnerMb: 1, seed: 11);
        var changedFile = Path.Combine(srcB, Manifest.SafeRelative("VIctory-RTX/scripts/play-nvidia.ps1"));
        File.WriteAllText(changedFile, "# v1.0.1 changed\n# " + new string('x', 2048));
        m101 = BuildManifest("1.0.1", srcB);

        var countingB = new CountingSource(new LocalDirectorySource(srcB));
        var engineB = new UpdateEngine(paths, countingB);
        countingB.Reset();
        var plan3 = await engineB.PlanAsync(m101);
        Check("只 1 个文件要下", plan3.Files.Count(f => f.Change != FileChange.Same) == 1);
        Check("待下载字节 = 改掉那个文件", plan3.BytesToFetch == new FileInfo(changedFile).Length);

        var r3 = await engineB.ApplyAsync(m101);
        Check("升级成功", r3.Success, r3.Error);
        Check("只写 1 个文件", r3.FilesWritten == 1, r3.FilesWritten.ToString());
        Check("current = 1.0.1", paths.ReadCurrent() == "1.0.1", paths.ReadCurrent());
        Check("prev = 1.0.0", paths.ReadPrev() == "1.0.0", paths.ReadPrev());
        Check("新版本树 hash 全对", await engineB.VerifyTreeAsync(paths.VersionDir("1.0.1"), m101));
        Check("旧版本目录保留（回滚点）", Directory.Exists(paths.VersionDir("1.0.0")));
        Check("增量下载量确实小", countingB.Total < m101.TotalBytes / 4);

        Section("S4 下载中断 -> 保留 .part -> 下次续传");
        var paths2 = new AppPaths(Path.Combine(tmp, "install-resume"));
        var failing = new FailingSource(srcA, failAfterBytes: 300_000);
        var engineBroken = new UpdateEngine(paths2, failing);
        var r4a = await engineBroken.ApplyAsync(m100);
        Check("断网时返回失败而不是崩溃", !r4a.Success, r4a.Error);
        var part = Path.Combine(paths2.PartialDir("1.0.0"), Manifest.SafeRelative("darner.exe")) + ".part";
        Check(".part 被保留", File.Exists(part), part);
        var partLen = File.Exists(part) ? new FileInfo(part).Length : 0;
        Check(".part 大小 = 中断点", partLen == 300_000, partLen.ToString());
        Check("未切换版本", paths2.ReadCurrent() is null);

        var counting2 = new CountingSource(new LocalDirectorySource(srcA));
        var engine2 = new UpdateEngine(paths2, counting2);
        var r4b = await engine2.ApplyAsync(m100);
        Check("续传后安装成功", r4b.Success, r4b.Error);
        Check("续传只补了剩下的部分", counting2.Total == m100.TotalBytes - 300_000);
        Check("续传后树 hash 全对", await engine2.VerifyTreeAsync(paths2.VersionDir("1.0.0"), m100));

        Section("S5 下载内容被篡改 -> 校验失败 -> 不切换");
        var srcBad = Path.Combine(tmp, "src", "bad");
        CopyTree(srcA, srcBad);
        FlipBytes(Path.Combine(srcBad, Manifest.SafeRelative("darner.exe")), 64);
        var paths3 = new AppPaths(Path.Combine(tmp, "install-corrupt"));
        var engine3 = new UpdateEngine(paths3, new LocalDirectorySource(srcBad));
        var r5 = await engine3.ApplyAsync(m100);
        Check("返回失败", !r5.Success, r5.Error);
        Check("失败原因是 sha256", r5.Error?.Contains("sha256") == true, r5.Error);
        Check("没有切换版本", paths3.ReadCurrent() is null);
        var badPart = Path.Combine(paths3.PartialDir("1.0.0"), Manifest.SafeRelative("darner.exe")) + ".part";
        Check("坏件被删除（不污染下次续传）", !File.Exists(badPart));

        Section("S6 版本被吊销 -> 拒绝升级；手动回滚");
        var srcC = Path.Combine(tmp, "src", "1.0.2");
        CopyTree(srcB, srcC);
        File.WriteAllText(Path.Combine(srcC, Manifest.SafeRelative("VIctory-RTX/scripts/play-nvidia.ps1")), "# v1.0.2 broken\n");
        var m102 = BuildManifest("1.0.2", srcC);
        m102.Revoked.Add("1.0.2");

        var engineC = new UpdateEngine(paths, new LocalDirectorySource(srcC));
        var r6a = await engineC.ApplyAsync(m102);
        Check("吊销版本被拒绝", !r6a.Success && r6a.Error?.Contains("吊销") == true, r6a.Error);
        Check("版本没被换掉", paths.ReadCurrent() == "1.0.1", paths.ReadCurrent());

        var r6b = await engine.RollbackAsync("S6 测试回滚");
        Check("回滚成功", r6b.Success, r6b.Error);
        Check("回到 1.0.0", paths.ReadCurrent() == "1.0.0", paths.ReadCurrent());
        Check("prev 已清空（不来回弹）", paths.ReadPrev() is null);
        Check("坏版本被标记", File.Exists(Path.Combine(paths.VersionDir("1.0.1"), ".bad")));

        Section("S7 看门狗：新版本启动失败两次 -> 自动回滚");
        var r7a = await engineB.ApplyAsync(m101);
        Check("重新装回 1.0.1", r7a.Success, r7a.Error);
        Check("有待确认标记", engine.PendingVersion() == "1.0.1", engine.PendingVersion());
        Check("1 次失败还不回滚", engine.RecordBootFailure("1.0.1") == 1 && !engine.ShouldWatchdogRollback());
        Check("2 次失败触发回滚判定", engine.RecordBootFailure("1.0.1") == 2 && engine.ShouldWatchdogRollback());
        var r7b = await engine.RollbackAsync("启动看门狗");
        Check("看门狗回滚成功", r7b.Success && paths.ReadCurrent() == "1.0.0", r7b.Error);

        Section("S8 manifest 路径穿越被拒");
        foreach (var bad in new[] { "../evil.txt", "..\\evil.txt", "C:/windows/system32/x.dll", "/abs/x.dll" })
        {
            var thrown = false;
            try { Manifest.SafeRelative(bad); } catch (InvalidDataException) { thrown = true; }
            Check("拒绝 " + bad, thrown);
        }

        Section("S9 更新全程不碰用户数据");
        Check("data/config.json 仍在", File.Exists(userConfig));
        Check("config 内容未变", File.ReadAllText(userConfig).Contains("gameDir"));
        Check("清理旧版本时没删当前版", Directory.Exists(paths.VersionDir("1.0.0")));

        Section("S10 遗留坏 .part：失败一次、清掉后能重装");
        var paths4 = new AppPaths(Path.Combine(tmp, "install-badpart"));
        var badPartPath = Path.Combine(paths4.PartialDir("1.0.0"), Manifest.SafeRelative("darner.exe")) + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(badPartPath)!);
        File.WriteAllBytes(badPartPath, new byte[500_000]);
        var engine4 = new UpdateEngine(paths4, new LocalDirectorySource(srcA));
        var r10a = await engine4.ApplyAsync(m100);
        Check("坏 .part 首次应用失败", !r10a.Success, r10a.Error);
        Check("坏 .part 被删除", !File.Exists(badPartPath));
        var r10b = await engine4.ApplyAsync(m100);
        Check("清掉坏件后重装成功", r10b.Success, r10b.Error);
        Check("重装后 hash 全对", await engine4.VerifyTreeAsync(paths4.VersionDir("1.0.0"), m100));

        Section("S11 下载源提前 EOF：报大小不符并清掉 .part");
        var paths5 = new AppPaths(Path.Combine(tmp, "install-truncated"));
        var engine5 = new UpdateEngine(paths5, new TruncatingSource(srcA, stopAfterBytes: 400_000));
        var r11a = await engine5.ApplyAsync(m100);
        Check("报大小不符", !r11a.Success && r11a.Error?.Contains("大小不符") == true, r11a.Error);
        var truncatedPart = Path.Combine(paths5.PartialDir("1.0.0"), Manifest.SafeRelative("darner.exe")) + ".part";
        Check("截断的 .part 被删除（否则永远卡住）", !File.Exists(truncatedPart));
        var engine5b = new UpdateEngine(paths5, new LocalDirectorySource(srcA));
        Check("换正常源后装好", (await engine5b.ApplyAsync(m100)).Success);

        Section("S12 current.txt 指向不存在的版本：不崩、能重装");
        var paths6 = new AppPaths(Path.Combine(tmp, "install-dirty"));
        Directory.CreateDirectory(paths6.Root);
        File.WriteAllText(paths6.CurrentFile, "9.9.9");
        var engine6 = new UpdateEngine(paths6, new LocalDirectorySource(srcA));
        var plan6 = await engine6.PlanAsync(m100);
        Check("脏指针被原样读出不崩", plan6.CurrentVersion == "9.9.9");
        var r12 = await engine6.ApplyAsync(m100);
        Check("脏指针下仍能装好", r12.Success, r12.Error);
        Check("装好后指针正确", paths6.ReadCurrent() == "1.0.0");
        Check("目录树 hash 全对", await engine6.VerifyTreeAsync(paths6.VersionDir("1.0.0"), m100));

        Console.WriteLine();
        Console.WriteLine("结果: " + _passed + " 通过 / " + _failed + " 失败");
        return _failed == 0 ? 0 : 1;
    }

    private static void Section(string title) => Console.WriteLine("\n--- " + title);

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { _passed++; Console.WriteLine("  PASS  " + name); }
        else
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name + (string.IsNullOrEmpty(detail) ? "" : "  ->  " + detail));
        }
    }

    private static void WritePayload(string dir, int darnerMb, int seed)
    {
        WriteFile(Path.Combine(dir, "darner.exe"), darnerMb * 1024 * 1024, seed);
        WriteFile(Path.Combine(dir, "VIctory-RTX/scripts/play-nvidia.ps1"), 4096, seed + 1);
        WriteFile(Path.Combine(dir, "nvidia-sdk/Streamline/bin/x64/sl.interposer.dll"), 512 * 1024, seed + 2);
    }

    private static void WriteFile(string path, int bytes, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var buffer = new byte[bytes];
        new Random(seed).NextBytes(buffer);
        File.WriteAllBytes(path, buffer);
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to), overwrite: true);
    }

    private static void FlipBytes(string path, int count)
    {
        var bytes = File.ReadAllBytes(path);
        for (var i = 0; i < Math.Min(count, bytes.Length); i++) bytes[i] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
    }

    private static Manifest BuildManifest(string version, string srcRoot)
    {
        var files = new List<ManifestFile>();
        foreach (var rel in Payload)
        {
            var local = Path.Combine(srcRoot, Manifest.SafeRelative(rel));
            var info = new FileInfo(local);
            files.Add(new ManifestFile
            {
                RelativePath = rel,
                Size = info.Length,
                Sha256 = FileHasher.Sha256Async(local).GetAwaiter().GetResult(),
                Url = rel,
            });
        }
        var manifest = new Manifest
        {
            Latest = version,
            Files = files,
            TotalBytes = files.Sum(f => f.Size),
            Rollout = "all",
        };
        manifest.Validate();
        return manifest;
    }

    private sealed class CountingSource(IByteSource inner) : IByteSource
    {
        public long Total { get; private set; }

        public void Reset() => Total = 0;

        public async Task<long> FetchAsync(ManifestFile file, string partPath, Action<long>? onBytes, CancellationToken ct)
        {
            var written = await inner.FetchAsync(file, partPath, onBytes, ct).ConfigureAwait(false);
            Total += written;
            return written;
        }
    }

    /// <summary>只给前 N 字节就 EOF，模拟下载源被截断。</summary>
    private sealed class TruncatingSource(string root, long stopAfterBytes) : IByteSource
    {
        public async Task<long> FetchAsync(ManifestFile file, string partPath, Action<long>? onBytes, CancellationToken ct)
        {
            var src = Path.Combine(root, Manifest.SafeRelative(file.Url));
            Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
            var have = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;

            await using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
            input.Seek(have, SeekOrigin.Begin);
            await using var output = new FileStream(partPath, have > 0 ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);

            var buffer = new byte[1 << 16];
            long written = 0;
            while (written < stopAfterBytes - have)
            {
                var read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0) break;
                var take = (int)Math.Min(read, stopAfterBytes - have - written);
                await output.WriteAsync(buffer.AsMemory(0, take), ct).ConfigureAwait(false);
                written += take;
                onBytes?.Invoke(written);
            }
            return written;
        }
    }

    /// <summary>写到 N 字节后抛异常，模拟断网/关机。</summary>
    private sealed class FailingSource(string root, long failAfterBytes) : IByteSource
    {
        public async Task<long> FetchAsync(ManifestFile file, string partPath, Action<long>? onBytes, CancellationToken ct)
        {
            var src = Path.Combine(root, Manifest.SafeRelative(file.Url));
            Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
            var have = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;

            await using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
            input.Seek(have, SeekOrigin.Begin);
            await using var output = new FileStream(partPath, have > 0 ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);

            var buffer = new byte[1 << 16];
            long written = 0;
            while (true)
            {
                if (written >= failAfterBytes) throw new IOException("模拟断网");
                var read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0) break;
                var take = (int)Math.Min(read, failAfterBytes - written);
                await output.WriteAsync(buffer.AsMemory(0, take), ct).ConfigureAwait(false);
                written += take;
                onBytes?.Invoke(written);
            }
            return written;
        }
    }
}
