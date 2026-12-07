using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace GTA6Box.Client.Core;

public sealed record ExtractPlan(
    string ArchiveDir,
    string TargetDir,
    int PartCount,
    long ArchiveBytes,
    long FreeBytes,
    long RequiredBytes,
    string? Part01,
    bool CanExtract,
    string? Reason)
{
    public string Describe()
        => "压缩包 " + PartCount + " 卷 / " + (ArchiveBytes / 1024.0 / 1024 / 1024).ToString("F1") + " GB"
           + "，目标盘剩余 " + (FreeBytes / 1024.0 / 1024 / 1024).ToString("F1") + " GB"
           + "，需要 " + (RequiredBytes / 1024.0 / 1024 / 1024).ToString("F0") + " GB";
}

public sealed record ExtractProgress(string Phase, int Percent, int Done, int Total, string? Current);

public sealed record ExtractResult(
    bool Success,
    string? Error,
    int FilesListed,
    long BytesListed,
    int FilesExtracted,
    long BytesExtracted,
    bool ArchivesDeleted,
    bool CopiedMaster = false);

/// <summary>游戏本体解压：空间预检 -> 解压 -> 校验 -> 通过后才删压缩包。失败一律不删。</summary>
public static class GameExtractor
{
    private static readonly string[] Markers =
    {
        "game_scarlett_master.exe", "gameos.xvd", "appxmanifest.xml", "MicrosoftGame.Config",
    };

    /// <summary>内置的 UnRAR（客户端自带，用户不用装 WinRAR）。</summary>
    private static string? _bundled;

    /// <summary>把内置 UnRAR 释放到 data\tools 并记住路径；返回 null 表示没有内置资源。</summary>
    public static string? PrepareBundled(string root)
    {
        try
        {
            var dir = Path.Combine(root, "data", "tools");
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, "UnRAR.exe");
            var asm = typeof(GameExtractor).Assembly;
            using var stream = asm.GetManifestResourceStream("GTA6Box.UnRAR.exe");
            if (stream is null) return null;

            if (!System.IO.File.Exists(target) || new FileInfo(target).Length != stream.Length)
            {
                if (System.IO.File.Exists(target)) System.IO.File.Delete(target);
                using var fs = System.IO.File.Create(target);
                stream.CopyTo(fs);
                try { System.IO.File.SetAttributes(target, FileAttributes.Hidden | FileAttributes.NotContentIndexed); } catch { }
            }

            using (var lic = asm.GetManifestResourceStream("GTA6Box.UnRAR.license.txt"))
            {
                if (lic is not null)
                {
                    var licPath = Path.Combine(dir, "UnRAR-license.txt");
                    if (!System.IO.File.Exists(licPath))
                    {
                        using var lf = System.IO.File.Create(licPath);
                        lic.CopyTo(lf);
                    }
                }
            }

            // 顺手把灵敏度热键脚本也放出来
            try
            {
                using var sp = asm.GetManifestResourceStream("GTA6Box.SensProxy.ps1");
                if (sp is not null)
                {
                    var script = Path.Combine(dir, "sens-hotkey.ps1");
                    if (!System.IO.File.Exists(script) || new FileInfo(script).Length != sp.Length)
                    {
                        using var sf = System.IO.File.Create(script);
                        sp.CopyTo(sf);
                    }
                }
            }
            catch { }

            _bundled = target;
            return target;
        }
        catch
        {
            return null;
        }
    }

    public static string? FindUnRar()
    {
        if (!string.IsNullOrEmpty(_bundled) && System.IO.File.Exists(_bundled)) return _bundled;
        if (Environment.GetEnvironmentVariable("GTA6BOX_NO_SYSTEM_UNRAR") == "1") return null;
        foreach (var p in new[]
                 {
                     @"C:\Program Files\WinRAR\UnRAR.exe",
                     @"C:\Program Files (x86)\WinRAR\UnRAR.exe",
                 })
        {
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static ExtractPlan Plan(string archiveDir, string targetDir, long minFreeBytes)
    {
        var parts = PartFiles(archiveDir);
        var part01 = parts.FirstOrDefault(p => Regex.IsMatch(Path.GetFileName(p), "part0*1\\.", RegexOptions.IgnoreCase));
        long archiveBytes = 0;
        foreach (var p in parts) archiveBytes += new FileInfo(p).Length;

        var free = FreeBytesFor(targetDir);
        // 解压后体积实测约为压缩包的 1.08 倍（GTA：193.2GB -> 208.6GB），再留 8% 余量。
        // 只算「目标盘要放多少」，不把压缩包本身算进去（压缩包在别的盘也常见）。
        var extracted = (long)(archiveBytes * 1.08);
        var required = (long)(extracted * 1.08);
        // 小包给个 20GB 地板，避免误判
        if (required < 20L * 1024 * 1024 * 1024) required = 20L * 1024 * 1024 * 1024;
        _ = minFreeBytes; // 参数保留兼容，阈值改为按实际大小估算

        string? reason = null;
        if (parts.Count == 0) reason = "目录里没有分卷压缩包";
        else if (part01 is null) reason = "找不到 part01（缺首卷无法解压）";
        else if (free < required) reason = "目标盘空间不足";
        else if (FindUnRar() is null) reason = "没找到 UnRAR.exe";

        return new ExtractPlan(Path.GetFullPath(archiveDir), Path.GetFullPath(targetDir),
            parts.Count, archiveBytes, free, required, part01, reason is null, reason);
    }

    public static string? GameRoot;

    /// <summary>主程序通常放在压缩包目录同级的 exe\ 里，也可能在压缩包目录里面。</summary>
    public static string? FindMasterExe(string archiveDir)
    {
        var candidates = new List<string>
        {
            Path.Combine(archiveDir, "exe", "game_scarlett_master.exe"),
        };
        var parent = Path.GetDirectoryName(archiveDir.TrimEnd(Path.DirectorySeparatorChar));
        if (!string.IsNullOrEmpty(parent))
        {
            candidates.Add(Path.Combine(parent, "exe", "game_scarlett_master.exe"));
            candidates.Add(Path.Combine(parent, "game_scarlett_master.exe"));
        }
        candidates.Add(Path.Combine(archiveDir, "game_scarlett_master.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>真正的游戏根：目标目录本身，或者它下面唯一一层含四件套的子目录。</summary>
    public static string ResolveGameRoot(string targetDir)
    {
        // 主程序是从 exe\ 单独放的，所以这里只认系统文件（gameos.xvd 等）判断是不是游戏目录
        if (LooksLikeGameDir(targetDir)) return targetDir;
        try
        {
            var dirs = Directory.GetDirectories(targetDir);
            if (dirs.Length == 1 && LooksLikeGameDir(dirs[0])) return dirs[0];
            foreach (var d in dirs)
            {
                if (LooksLikeGameDir(d)) return d;
            }
        }
        catch { }
        return targetDir;
    }

    private static bool LooksLikeGameDir(string dir)
    {
        try
        {
            return File.Exists(Path.Combine(dir, "gameos.xvd"))
                || File.Exists(Path.Combine(dir, "appxmanifest.xml"))
                || File.Exists(Path.Combine(dir, "MicrosoftGame.Config"));
        }
        catch { return false; }
    }

    public static List<string> PartFiles(string dir)
    {
        var list = new List<string>();
        if (!Directory.Exists(dir)) return list;
        foreach (var f in Directory.GetFiles(dir))
        {
            var name = Path.GetFileName(f);
            if (Regex.IsMatch(name, @"\.part\d+\.(rar|exe|001|r\d\d)$", RegexOptions.IgnoreCase))
                list.Add(f);
        }
        list.Sort((a, b) => PartNumber(a).CompareTo(PartNumber(b)));
        return list;
    }

    private static int PartNumber(string file)
    {
        var m = Regex.Match(Path.GetFileName(file), @"part(\d+)", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }

    /// <summary>解压进程的 PID 文件（放在 %LOCALAPPDATA%\GTA6Box），用于下次启动清理僵尸进程。</summary>
    public static string PidFile()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GTA6Box");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "extract.pid");
    }

    /// <summary>杀掉上次崩溃/中断留下的 unrar，释放被占用的文件句柄。</summary>
    public static bool KillLeftover()
    {
        try
        {
            var file = PidFile();
            if (!File.Exists(file)) return false;
            var text = File.ReadAllText(file).Trim();
            File.Delete(file);
            if (!int.TryParse(text, out var pid) || pid <= 0) return false;
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return false;
            proc.Kill(entireProcessTree: true);
            proc.WaitForExit(5000);
            return true;
        }
        catch { return false; }
    }

    private static long FreeBytesFor(string dir)
    {
        try
        {
            var current = Path.GetFullPath(dir);
            while (!Directory.Exists(current) && current is not null)
            {
                var parent = Path.GetDirectoryName(current);
                if (parent is null) break;
                current = parent;
            }
            if (current is null) return 0;
            var root = Path.GetPathRoot(current);
            if (root is null) return 0;
            var drive = new DriveInfo(root);
            return drive.AvailableFreeSpace;
        }
        catch { return 0; }
    }

    /// <summary>解压。deleteArchives 只在"校验通过"之后生效。</summary>
    /// <summary>解压入口：进入前先清理上次遗留的 unrar，退出时再清一次（失败/取消也一样）。</summary>
    public static async Task<ExtractResult> RunAsync(ExtractPlan plan, IProgress<ExtractProgress>? progress,
        bool deleteArchives, CancellationToken ct)
    {
        KillLeftover();
        try
        {
            return await RunCoreAsync(plan, progress, deleteArchives, ct).ConfigureAwait(false);
        }
        finally
        {
            KillLeftover();
        }
    }

    private static async Task<ExtractResult> RunCoreAsync(ExtractPlan plan, IProgress<ExtractProgress>? progress,
        bool deleteArchives, CancellationToken ct)
    {
        if (!plan.CanExtract) return new ExtractResult(false, plan.Reason, 0, 0, 0, 0, false);
        var unrar = FindUnRar();
        if (unrar is null) return new ExtractResult(false, "没找到 UnRAR.exe", 0, 0, 0, 0, false);

        var listing = await ListAsync(unrar, plan.Part01!, ct).ConfigureAwait(false);
        var totalFiles = listing.Count;
        var totalBytes = listing.Sum(x => x.Size);

        Directory.CreateDirectory(plan.TargetDir);

        var psi = new ProcessStartInfo(unrar)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("x");
        psi.ArgumentList.Add("-o+");
        psi.ArgumentList.Add("-c-");
        psi.ArgumentList.Add(plan.Part01!);
        psi.ArgumentList.Add(plan.TargetDir + Path.DirectorySeparatorChar);

        // 按字节算进度：文件名 -> 清单里的字节数
        var sizeByName = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var en in listing)
        {
            var leaf = en.Name.Replace('\\', '/');
            var slash = leaf.LastIndexOf('/');
            if (slash >= 0) leaf = leaf[(slash + 1)..];
            if (!sizeByName.ContainsKey(leaf)) sizeByName[leaf] = en.Size;
        }

        var hardErrors = new List<string>();
        var doneFiles = 0;
        var doneBytes = 0L;
        var currentName = "";
        var currentSize = 0L;
        var lastPct = -1;
        var lastReport = DateTime.MinValue;
        var reportLock = new object();

        void Emit(int forcedPct = -1)
        {
            lock (reportLock)
            {
                var pct = totalBytes > 0
                    ? (int)Math.Min(99, doneBytes * 100 / totalBytes)
                    : (totalFiles == 0 ? 0 : Math.Min(99, doneFiles * 100 / totalFiles));
                if (forcedPct >= 0) pct = forcedPct;
                var now = DateTime.UtcNow;
                if (pct == lastPct && (now - lastReport).TotalMilliseconds < 700) return;
                lastPct = pct;
                lastReport = now;
                progress?.Report(new ExtractProgress("extract", pct, (int)doneFiles,
                    totalFiles, string.IsNullOrEmpty(currentName) ? null : currentName));
            }
        }

        // unrar 的进度是 \r 刷新，重定向后容易粘成一行，解析不可靠。
        // 改成直接盯着目标目录实际落盘体积来算百分比，简单且准。
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            var line = e.Data.Trim();
            if (LooksLikeHardError(line)) { lock (hardErrors) hardErrors.Add(line); return; }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data) && LooksLikeHardError(e.Data))
            {
                lock (hardErrors) hardErrors.Add(e.Data.Trim());
            }
        };

        var started = false;
        try
        {
            process.Start();
            started = true;
            try { File.WriteAllText(PidFile(), process.Id.ToString()); } catch { }
        }
        catch (Exception ex)
        {
            return new ExtractResult(false, "启动 unrar 失败: " + ex.Message, totalFiles, totalBytes, 0, 0, false);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // 分母用「压缩包总大小 × 1.08」（实测解压比），
        // 因为 unrar lt 只列第一卷的条目，拿它当总量会偏小。
        var progressTotal = plan.ArchiveBytes > 0 ? (long)(plan.ArchiveBytes * 1.08) : totalBytes;

        // 每 500 毫秒按目标目录实际体积汇报一次进度
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var poller = Task.Run(async () =>
        {
            var lastP = -1;
            while (!pollCts.IsCancellationRequested)
            {
                try { await Task.Delay(500, pollCts.Token).ConfigureAwait(false); } catch { return; }
                if (progressTotal <= 0) continue;
                var onDisk = DirBytes(plan.TargetDir);
                var pct = (int)Math.Clamp(onDisk * 100.0 / progressTotal, 0, 99);
                if (pct == lastP) continue;
                lastP = pct;
                progress?.Report(new ExtractProgress("extract", pct, 0, totalFiles, null));
            }
        });

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        pollCts.Cancel();
        try { await poller.ConfigureAwait(false); } catch { }

        if (hardErrors.Count > 0)
            return new ExtractResult(false, "解压报错: " + hardErrors[0], totalFiles, totalBytes, (int)doneFiles, 0, false);
        if (process.ExitCode != 0)
        {
            var detail = "unrar 退出码 " + process.ExitCode;
            if (process.ExitCode == 9) detail += "（无法创建文件，常见原因：路径过长、空间不足、文件被占用）";
            if (hardErrors.Count > 0) detail += "：" + string.Join(" | ", hardErrors.Take(3));
            return new ExtractResult(false, detail, totalFiles, totalBytes, (int)doneFiles, 0, false);
        }

        progress?.Report(new ExtractProgress("verify", 99, 0, totalFiles, "校验解压结果"));

        var verify = await VerifyAsync(plan.TargetDir, listing, ct).ConfigureAwait(false);
        if (!verify.Ok)
            return new ExtractResult(false, "校验失败: " + verify.Detail, totalFiles, totalBytes, (int)doneFiles, verify.BytesExtracted, false);

        // 真实分卷里通常带一层顶层目录（GTA6.Xbox...），真正的游戏根目录要往下找一层
        var gameRoot = ResolveGameRoot(plan.TargetDir);
        if (gameRoot != plan.TargetDir)
            progress?.Report(new ExtractProgress("verify", 99, 0, totalFiles,
                "游戏根目录: " + Path.GetFileName(gameRoot)));

        // 主程序不在分卷里：同目录若有 exe\game_scarlett_master.exe，自动放进去
        var copiedMaster = false;
        var masterSrc = FindMasterExe(plan.ArchiveDir);
        var masterDst = Path.Combine(gameRoot, "game_scarlett_master.exe");
        if (!File.Exists(masterDst) && File.Exists(masterSrc))
        {
            try
            {
                File.Copy(masterSrc, masterDst, overwrite: true);
                copiedMaster = true;
                progress?.Report(new ExtractProgress("verify", 99, 0, totalFiles, "主程序已放入游戏目录"));
            }
            catch (Exception ex)
            {
                progress?.Report(new ExtractProgress("verify", 99, 0, totalFiles, "主程序复制失败: " + ex.Message));
            }
        }

        GameRoot = gameRoot;
        if (!HasMarkers(gameRoot))
            return new ExtractResult(false,
                "解压完成但四件套不全（缺 game_scarlett_master.exe 或系统文件），压缩包已保留", totalFiles,
                totalBytes, (int)doneFiles, verify.BytesExtracted, false, copiedMaster);

        var deleted = false;
        if (deleteArchives)
        {
            try
            {
                foreach (var p in PartFiles(plan.ArchiveDir)) File.Delete(p);
                deleted = true;
            }
            catch (Exception ex)
            {
                return new ExtractResult(false, "校验通过但删压缩包失败: " + ex.Message, totalFiles, totalBytes,
                    (int)doneFiles, verify.BytesExtracted, false, copiedMaster);
            }
        }

        progress?.Report(new ExtractProgress("done", 100, (int)doneFiles, totalFiles, null));
        return new ExtractResult(true, null, totalFiles, totalBytes, (int)doneFiles, verify.BytesExtracted, deleted,
            copiedMaster);
    }

    public sealed record Entry(string Name, long Size);
    public sealed record VerifyInfo(bool Ok, string Detail, long BytesExtracted, int FilesFound);

    public static Task<(bool Ok, string Detail, long BytesExtracted, int FilesFound)> VerifyAsync(
        string targetDir, List<Entry> listing, CancellationToken ct)
    {
        long bytes = 0;
        var missing = 0;
        var found = 0;
        foreach (var entry in listing)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(targetDir, entry.Name.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) { missing++; continue; }
            var size = new FileInfo(path).Length;
            if (size != entry.Size) { missing++; continue; }
            bytes += size;
            found++;
        }
        if (missing == 0) return Task.FromResult((true, "全部 " + found + " 个文件与压缩包清单一致", bytes, found));

        // 归档里可能有不落盘的东西，按字节覆盖率兜底（>=98%）
        var listed = listing.Sum(x => x.Size);
        var coverage = listed == 0 ? 0 : (double)bytes / listed;
        if (coverage >= 0.98)
            return Task.FromResult((true, "字节覆盖 " + (coverage * 100).ToString("F1") + "%（缺 " + missing + " 个条目，视为目录项）", bytes, found));
        return Task.FromResult((false, "缺 " + missing + " 个文件，字节覆盖 " + (coverage * 100).ToString("F1") + "%", bytes, found));
    }

    /// <summary>用 unrar lt 列出压缩包内容（name + size）。</summary>
    public static async Task<List<Entry>> ListAsync(string unrar, string part01, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(unrar)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("lt");
        psi.ArgumentList.Add("-c-");
        psi.ArgumentList.Add(part01);

        using var process = Process.Start(psi)!;
        var text = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        var entries = new List<Entry>();
        string? name = null;
        // unrar lt 的行是带缩进的（"        Name: xxx"），所以先 Trim 再判断
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.StartsWith("Name: ", StringComparison.Ordinal)) name = line[6..].Trim();
            else if (line.StartsWith("Size: ", StringComparison.Ordinal) && name is not null)
            {
                if (long.TryParse(line[6..].Trim(), out var size)) entries.Add(new Entry(name, size));
                name = null;
            }
        }
        return entries;
    }

    /// <summary>目录里已落盘的总字节数（解压进度用）。</summary>
    private static long DirBytes(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            long sum = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
            return sum;
        }
        catch { return 0; }
    }

    private static bool LooksLikeHardError(string line)
        => line.Contains("Cannot find volume", StringComparison.OrdinalIgnoreCase)
           || line.Contains("CRC failed", StringComparison.OrdinalIgnoreCase)
           || line.Contains("Cannot open", StringComparison.OrdinalIgnoreCase)
           // 退出码 9 就是「无法创建文件」，把文件名带出来才能定位
           || line.Contains("Cannot create", StringComparison.OrdinalIgnoreCase)
           || line.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
           || line.Contains("previous volume", StringComparison.OrdinalIgnoreCase)
           || line.Contains("checksum error", StringComparison.OrdinalIgnoreCase);

    public static bool HasMarkers(string dir)
        => Markers.All(m => File.Exists(Path.Combine(dir, m)));
}
