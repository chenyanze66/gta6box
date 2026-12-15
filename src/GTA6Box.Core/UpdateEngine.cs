using System.Runtime.InteropServices;

namespace GTA6Box.Core;

public enum FileChange { Add, Modify, Same }

public sealed record FilePlan(ManifestFile File, FileChange Change, long BytesToFetch);

public sealed record UpdatePlan(
    string? CurrentVersion,
    string TargetVersion,
    string TargetDir,
    IReadOnlyList<FilePlan> Files,
    long BytesToFetch,
    bool UpToDate,
    string? BlockedReason);

public sealed record ApplyProgress(string Phase, string? File, long DoneBytes, long TotalBytes, int FileIndex, int FileCount);

public sealed record ApplyResult(
    bool Success,
    string? Error,
    long BytesFetched,
    int FilesWritten,
    string? PreviousVersion,
    string? AppliedVersion)
{
    public static ApplyResult Fail(string error, string? current = null, string? target = null)
        => new(false, error, 0, 0, current, target);
}

/// <summary>更新引擎：计划 -> 下载（续传）-> 校验 -> 原子切换 -> 回滚 / 看门狗。</summary>
public sealed class UpdateEngine
{
    private readonly AppPaths _paths;
    private readonly IByteSource _source;

    public UpdateEngine(AppPaths paths, IByteSource source)
    {
        _paths = paths;
        _source = source;
    }

    public async Task<UpdatePlan> PlanAsync(Manifest manifest, CancellationToken ct = default)
    {
        var current = _paths.ReadCurrent();
        var targetDir = _paths.VersionDir(manifest.Latest);
        var sameDir = string.Equals(current, manifest.Latest, StringComparison.OrdinalIgnoreCase) && Directory.Exists(targetDir);
        var currentDir = current is null ? null : _paths.VersionDir(current);
        if (currentDir is not null && !Directory.Exists(currentDir)) currentDir = null;

        var plans = new List<FilePlan>(manifest.Files.Count);
        long bytes = 0;

        foreach (var file in manifest.Files)
        {
            var rel = Manifest.SafeRelative(file.RelativePath);

            if (sameDir)
            {
                var local = Path.Combine(targetDir, rel);
                var ok = File.Exists(local) && new FileInfo(local).Length == file.Size
                         && string.Equals(await FileHasher.Sha256Async(local, ct).ConfigureAwait(false), file.Sha256,
                             StringComparison.OrdinalIgnoreCase);
                plans.Add(new FilePlan(file, ok ? FileChange.Same : FileChange.Modify, ok ? 0 : file.Size));
                if (!ok) bytes += file.Size;
                continue;
            }

            if (currentDir is not null)
            {
                var local = Path.Combine(currentDir, rel);
                if (File.Exists(local) && new FileInfo(local).Length == file.Size
                    && string.Equals(await FileHasher.Sha256Async(local, ct).ConfigureAwait(false), file.Sha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    plans.Add(new FilePlan(file, FileChange.Same, 0));
                    continue;
                }
            }

            var existsInTarget = File.Exists(Path.Combine(targetDir, rel));
            plans.Add(new FilePlan(file, existsInTarget ? FileChange.Modify : FileChange.Add,
                file.Optional ? 0 : file.Size));
            if (!file.Optional) bytes += file.Size;
        }

        var upToDate = sameDir && plans.All(p => p.Change == FileChange.Same);
        string? blocked = null;
        if (manifest.Revoked.Contains(manifest.Latest, StringComparer.OrdinalIgnoreCase))
            blocked = "版本 " + manifest.Latest + " 已被服务端吊销";
        if (manifest.Min is not null && current is not null && string.CompareOrdinal(current, manifest.Min) < 0)
            blocked ??= "当前版本 " + current + " 低于最低支持版本 " + manifest.Min;

        return new UpdatePlan(current, manifest.Latest, targetDir, plans, bytes, upToDate, blocked);
    }

    public async Task<ApplyResult> ApplyAsync(Manifest manifest, IProgress<ApplyProgress>? progress = null,
        CancellationToken ct = default)
    {
        _paths.EnsureLayout();
        var plan = await PlanAsync(manifest, ct).ConfigureAwait(false);
        if (plan.BlockedReason is not null)
            return ApplyResult.Fail(plan.BlockedReason, plan.CurrentVersion, plan.TargetVersion);
        if (plan.UpToDate)
            return new ApplyResult(true, null, 0, 0, plan.CurrentVersion, plan.TargetVersion);

        Directory.CreateDirectory(plan.TargetDir);

        var toFetch = plan.Files.Where(p => p.Change != FileChange.Same && !p.File.Optional).ToList();
        long fetched = 0;
        var written = 0;

        for (var i = 0; i < toFetch.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = toFetch[i];
            var rel = Manifest.SafeRelative(item.File.RelativePath);
            var part = Path.Combine(_paths.PartialDir(manifest.Latest), rel) + ".part";
            var dest = Path.Combine(plan.TargetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(part)!);

            progress?.Report(new ApplyProgress("download", item.File.RelativePath, fetched, plan.BytesToFetch, i, toFetch.Count));
            var alreadyFetched = fetched;
            long thisRun;
            try
            {
                thisRun = await _source.FetchAsync(item.File, part,
                    n => progress?.Report(new ApplyProgress("download", item.File.RelativePath,
                        alreadyFetched + n, plan.BytesToFetch, i, toFetch.Count)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // 保留 .part，下次拿到名额接着续传
                return new ApplyResult(false, "下载失败: " + item.File.RelativePath + " (" + ex.Message + ")",
                    fetched, written, plan.CurrentVersion, plan.TargetVersion);
            }
            fetched += thisRun;

            var size = new FileInfo(part).Length;
            if (size != item.File.Size)
            {
                // 长度对不上说明这份 .part 不可信；留着会永久卡在同一个坏件上
                TryDelete(part);
                return new ApplyResult(false,
                    "大小不符: " + item.File.RelativePath + " 期望 " + item.File.Size + " 实际 " + size,
                    fetched, written, plan.CurrentVersion, plan.TargetVersion);
            }

            var hash = await FileHasher.Sha256Async(part, ct).ConfigureAwait(false);
            if (!string.Equals(hash, item.File.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(part);
                return new ApplyResult(false, "sha256 不匹配: " + item.File.RelativePath,
                    fetched, written, plan.CurrentVersion, plan.TargetVersion);
            }

            progress?.Report(new ApplyProgress("verify", item.File.RelativePath, fetched, plan.BytesToFetch, i, toFetch.Count));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Move(part, dest, overwrite: true);
            written++;
        }

        // 未变化的文件：硬链接进新版本目录（跨盘或非 NTFS 时退回复制）
        if (!SameVersion(plan.CurrentVersion, plan.TargetVersion) && plan.CurrentVersion is not null)
        {
            var currentDir = _paths.VersionDir(plan.CurrentVersion);
            foreach (var item in plan.Files.Where(p => p.Change == FileChange.Same))
            {
                var rel = Manifest.SafeRelative(item.File.RelativePath);
                var from = Path.Combine(currentDir, rel);
                var to = Path.Combine(plan.TargetDir, rel);
                if (File.Exists(to))
                {
                    var matches = new FileInfo(to).Length == item.File.Size
                                  && string.Equals(await FileHasher.Sha256Async(to, ct).ConfigureAwait(false),
                                      item.File.Sha256, StringComparison.OrdinalIgnoreCase);
                    if (matches) continue;
                    // 目标位置已有同名坏/旧文件：删掉后重新链接或复制
                    TryDelete(to);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                if (!TryHardLink(from, to)) File.Copy(from, to, overwrite: true);
            }
        }

        // 提交边界：到这里所有文件已下载/校验/落位。此前 ct 取消 → 抛 OCE，不碰 current.txt（旧版本仍可用）；
        // 从这里开始不再观察 ct —— 成功切换后迟到的撤销/取消不能把安装判为未完成。
        ct.ThrowIfCancellationRequested();

        File.WriteAllText(Path.Combine(plan.TargetDir, ".manifest.json"), manifest.ToJson());
        File.WriteAllText(Path.Combine(plan.TargetDir, ".pending"), DateTimeOffset.Now.ToString("O"));

        var previous = plan.CurrentVersion;
        if (previous is not null && !SameVersion(previous, plan.TargetVersion)) _paths.WritePrev(previous);
        _paths.WriteCurrent(plan.TargetVersion);
        CleanupVersions(plan.TargetVersion, previous);
        CleanupDownloads();

        // 旧版本残留的 .pending / bootfail 清掉，避免看门狗误判
        foreach (var dir in Directory.GetDirectories(_paths.VersionsDir))
        {
            if (string.Equals(Path.GetFileName(dir), plan.TargetVersion, StringComparison.OrdinalIgnoreCase)) continue;
            TryDelete(Path.Combine(dir, ".pending"));
            TryDelete(Path.Combine(dir, "bootfail.txt"));
        }

        return new ApplyResult(true, null, fetched, written, previous, plan.TargetVersion);
    }


    /// <summary>整包模式：下载 payload.zip（可续传）→ 解压 → 校验 → 原子切换。</summary>
    public async Task<ApplyResult> ApplyArchiveAsync(Manifest manifest, IProgress<ApplyProgress>? progress = null,
        CancellationToken ct = default)
    {
        var current = _paths.ReadCurrent();
        string? blocked = null;
        if (manifest.Revoked.Contains(manifest.Latest, StringComparer.OrdinalIgnoreCase))
            blocked = "版本 " + manifest.Latest + " 已被服务端吊销";
        if (manifest.Min is not null && current is not null && string.CompareOrdinal(current, manifest.Min) < 0)
            blocked ??= "当前版本 " + current + " 低于最低支持版本 " + manifest.Min;
        if (blocked is not null)
            return ApplyResult.Fail(blocked, current, manifest.Latest);

        var a = manifest.Archive;
        if (a is null || string.IsNullOrWhiteSpace(a.Url))
            return new ApplyResult(false, "manifest 没有 archive 信息", 0, 0, current, manifest.Latest);

        _paths.EnsureLayout();
        var targetDir = _paths.VersionDir(manifest.Latest);
        var tmpDir = targetDir + ".tmp";
        var workDir = Path.Combine(_paths.DataDir, "update");
        Directory.CreateDirectory(workDir);
        var part = Path.Combine(workDir, manifest.Latest + ".zip.part");
        var zip = Path.Combine(workDir, manifest.Latest + ".zip");

        if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);

        // 上次可能在「已下完并校验 → 解压/提交前」被取消：完整 zip 还在（.part 已被挪成 .zip）。
        // 只要大小和 SHA-256 对得上，就把 zip 挪回 .part 走同一段后续逻辑（FetchAsync 见 have>=size 直接返回 0），不重下整包。
        if (File.Exists(zip))
        {
            bool zipOk = false;
            try
            {
                zipOk = (a.Size <= 0 || new FileInfo(zip).Length == a.Size)
                        && string.Equals(await FileHasher.Sha256Async(zip, ct).ConfigureAwait(false), a.Sha256,
                            StringComparison.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException) { throw; }
            catch { zipOk = false; }
            if (zipOk)
            {
                if (File.Exists(part)) TryDelete(part);
                File.Move(zip, part, overwrite: true);
            }
            else TryDelete(zip);
        }

        var file = new ManifestFile
        {
            RelativePath = "payload-" + ArchiveTag(a.Url) + ".part",
            Size = a.Size,
            Sha256 = a.Sha256,
            Url = a.Url,
        };

        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        var fetched = 0L;
        progress?.Report(new ApplyProgress("download", ArchiveLabel(a.Url), have, a.Size, 0, 1));
        fetched = await _source.FetchAsync(file, part, got =>
        {
            progress?.Report(new ApplyProgress("download", ArchiveLabel(a.Url), have + got, a.Size, 0, 1));
        }, ct).ConfigureAwait(false);

        var len = new FileInfo(part).Length;
        if (a.Size > 0 && len != a.Size)
            return new ApplyResult(false, "压缩包大小不符（期望 " + a.Size + "，实际 " + len + "）",
                fetched, 0, current, manifest.Latest);

        var hash = await FileHasher.Sha256Async(part, ct).ConfigureAwait(false);
        if (!string.Equals(hash, a.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(part);
            return new ApplyResult(false, "压缩包 sha256 不匹配", fetched, 0, current, manifest.Latest);
        }
        if (File.Exists(zip)) File.Delete(zip);
        File.Move(part, zip);

        progress?.Report(new ApplyProgress("extract", "解压运行环境", 0, 1, 0, 1));
        Directory.CreateDirectory(tmpDir);
        System.IO.Compression.ZipFile.ExtractToDirectory(zip, tmpDir);
        ct.ThrowIfCancellationRequested();   // 解压本身不可中断（同步 API），但解压后立刻响应取消：不进入提交段

        progress?.Report(new ApplyProgress("verify", "校验解压结果", 0, 1, 0, 1));
        // 整包模式不再逐文件校验：manifest 的文件清单只对应 NVIDIA 包，AMD 包必然对不上。
        // 压缩包自身的 sha256 上面已校验，解压后只检查关键文件存在且非空。
        var keyFiles = new[] { "play.ps1", Path.Combine("bin", "vodka.exe"), "runtime.json", "quality-preset.ps1" };
        var missing = new List<string>();
        foreach (var keyRel in keyFiles)
        {
            var keyPath = Path.Combine(tmpDir, keyRel);
            // quality-preset.ps1 兼容旧包：不存在不强制，存在则必须非空。
            if (keyRel == "quality-preset.ps1" && !File.Exists(keyPath)) continue;
            if (!File.Exists(keyPath)) { missing.Add(keyRel + "(缺失)"); continue; }
            if (new FileInfo(keyPath).Length == 0) missing.Add(keyRel + "(为空)");
        }
        if (missing.Count > 0)
        {
            TryDeleteDir(tmpDir);
            return ApplyResult.Fail("解压后缺少关键文件: " + string.Join(", ", missing), current, manifest.Latest);
        }
        progress?.Report(new ApplyProgress("verify", "解压完成，关键文件齐全", 1, 1, 1, 1));

        // 提交边界：此前 ct 取消 → 抛 OCE，不切换 current.txt（旧版本仍可用；zip 留在盘上供下次复用）；
        // 从这里开始不再观察 ct —— 成功切换后迟到的撤销/取消不能把安装判为未完成。
        ct.ThrowIfCancellationRequested();

        // 先备份旧目录再切换；切换失败把旧目录移回去，避免 force 重装失败后连当前版本都没了
        var backupDir = targetDir + ".bak";
        var hadTarget = Directory.Exists(targetDir);
        if (hadTarget)
        {
            if (Directory.Exists(backupDir)) TryDeleteDir(backupDir);
            Directory.Move(targetDir, backupDir);
        }
        try
        {
            Directory.Move(tmpDir, targetDir);
        }
        catch
        {
            if (hadTarget && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
            {
                try { Directory.Move(backupDir, targetDir); } catch { }
            }
            throw;
        }
        TryDeleteDir(backupDir);
        TryDelete(zip);

        File.WriteAllText(Path.Combine(targetDir, ".manifest.json"), manifest.ToJson());
        // 标记整包安装：清单 files 与实际解压树可能不一致，回滚时跳过逐文件校验
        File.WriteAllText(Path.Combine(targetDir, ".archive"), DateTimeOffset.Now.ToString("O"));
        File.WriteAllText(Path.Combine(targetDir, ".pending"), DateTimeOffset.Now.ToString("O"));

        var previous = current;
        if (previous is not null && !SameVersion(previous, manifest.Latest)) _paths.WritePrev(previous);
        _paths.WriteCurrent(manifest.Latest);
        CleanupVersions(manifest.Latest, previous);
        CleanupDownloads();

        foreach (var dir in Directory.GetDirectories(_paths.VersionsDir))
        {
            if (string.Equals(Path.GetFileName(dir), manifest.Latest, StringComparison.OrdinalIgnoreCase)) continue;
            TryDelete(Path.Combine(dir, ".pending"));
            TryDelete(Path.Combine(dir, "bootfail.txt"));
        }

        return new ApplyResult(true, null, fetched, manifest.Files.Count, previous, manifest.Latest);
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    /// <summary>后台补下可选文件（DLSS 组件等）。</summary>
    public async Task<(int fetched, string? error)> DownloadOptionalAsync(Manifest manifest,
        IProgress<ApplyProgress>? progress = null, CancellationToken ct = default)
    {
        var dir = _paths.VersionDir(manifest.Latest);
        if (!Directory.Exists(dir)) return (0, "版本目录不存在");
        var todo = new List<ManifestFile>();
        foreach (var file in manifest.Files.Where(f => f.Optional))
        {
            var local = Path.Combine(dir, Manifest.SafeRelative(file.RelativePath));
            var ok = File.Exists(local) && new FileInfo(local).Length == file.Size
                     && string.Equals(await FileHasher.Sha256Async(local, ct).ConfigureAwait(false), file.Sha256,
                         StringComparison.OrdinalIgnoreCase);
            if (!ok) todo.Add(file);
        }
        if (todo.Count == 0) return (0, null);

        long total = todo.Sum(f => f.Size);
        long done = 0;
        var count = 0;
        for (var i = 0; i < todo.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = todo[i];
            var rel = Manifest.SafeRelative(file.RelativePath);
            var part = Path.Combine(_paths.PartialDir(manifest.Latest), rel) + ".part";
            var dest = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(part)!);
            var already = done;
            progress?.Report(new ApplyProgress("extra", file.RelativePath, done, total, i, todo.Count));
            long got;
            try
            {
                got = await _source.FetchAsync(file, part,
                    n => progress?.Report(new ApplyProgress("extra", file.RelativePath, already + n, total, i,
                        todo.Count)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return (count, "补下载失败: " + rel + " (" + ex.Message + ")"); }
            done += got;
            if (new FileInfo(part).Length != file.Size)
            {
                TryDelete(part);
                return (count, "补下载大小不符: " + rel);
            }
            var hash = await FileHasher.Sha256Async(part, ct).ConfigureAwait(false);
            if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(part);
                return (count, "补下载 sha256 不匹配: " + rel);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Move(part, dest, overwrite: true);
            count++;
        }
        return (count, null);
    }

    public async Task<bool> VerifyTreeAsync(string dir, Manifest manifest, CancellationToken ct = default,
        Action<string>? onProblem = null)
    {
        foreach (var file in manifest.Files)
        {
            var local = Path.Combine(dir, Manifest.SafeRelative(file.RelativePath));
            if (!File.Exists(local))
            {
                if (file.Optional) continue;
                onProblem?.Invoke("缺文件: " + file.RelativePath);
                return false;
            }
            if (new FileInfo(local).Length != file.Size)
            {
                onProblem?.Invoke("大小不符: " + file.RelativePath);
                return false;
            }
            var hash = await FileHasher.Sha256Async(local, ct).ConfigureAwait(false);
            if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                onProblem?.Invoke("sha256 不匹配: " + file.RelativePath);
                return false;
            }
        }
        return true;
    }

    /// <summary>回滚失败时清掉启动失败标记，避免看门狗每分钟空转、永远走不到下载。</summary>
    public void ClearBootMarkers()
    {
        var dirs = new List<string>();
        var cur = _paths.ReadCurrent();
        if (!string.IsNullOrEmpty(cur)) dirs.Add(_paths.VersionDir(cur));
        try { dirs.AddRange(Directory.GetDirectories(Path.Combine(_paths.Root, "versions"))); } catch { }
        foreach (var d in dirs.Distinct())
        {
            TryDelete(Path.Combine(d, ".pending"));
            TryDelete(Path.Combine(d, "bootfail.txt"));
        }
    }

    public async Task<ApplyResult> RollbackAsync(string reason, CancellationToken ct = default)
    {
        var current = _paths.ReadCurrent();
        var previous = _paths.ReadPrev();
        if (previous is null) return ApplyResult.Fail("没有可回滚的上一版本", current, previous);

        var prevDir = _paths.VersionDir(previous);
        if (!Directory.Exists(prevDir)) return ApplyResult.Fail("上一版本目录不存在: " + prevDir, current, previous);

        var manifestFile = Path.Combine(prevDir, ".manifest.json");
        // 整包安装的版本带 .archive 标记，其 manifest.files 不适用于实际解压树，跳过逐文件校验；
        // 旧安装没有标记，维持原来的逐文件校验。current/prev 指针与目录检查仍在上面执行。
        var isArchive = File.Exists(Path.Combine(prevDir, ".archive"));
        if (!isArchive && File.Exists(manifestFile))
        {
            Manifest saved;
            try { saved = Manifest.Parse(await File.ReadAllTextAsync(manifestFile, ct).ConfigureAwait(false)); }
            catch (Exception ex) { return ApplyResult.Fail("上一版 manifest 读不了: " + ex.Message, current, previous); }

            var ok = await VerifyTreeAsync(prevDir, saved, ct).ConfigureAwait(false);
            if (!ok) return ApplyResult.Fail("上一版本自身校验失败，不能回滚到它", current, previous);
        }

        if (current is not null)
        {
            var badDir = _paths.VersionDir(current);
            if (Directory.Exists(badDir))
                File.WriteAllText(Path.Combine(badDir, ".bad"), DateTimeOffset.Now.ToString("O") + " " + reason);
        }

        _paths.WriteCurrent(previous);
        _paths.WritePrev(null);   // 清掉，避免来回弹
        return new ApplyResult(true, reason, 0, 0, current, previous);
    }

    /// <summary>待确认版本：优先看当前生效版本，老版本残留的 .pending 不能被误判。</summary>
    public string? PendingVersion()
    {
        if (!Directory.Exists(_paths.VersionsDir)) return null;
        var current = _paths.ReadCurrent();
        if (current is not null && File.Exists(Path.Combine(_paths.VersionDir(current), ".pending")))
            return current;
        foreach (var dir in Directory.GetDirectories(_paths.VersionsDir))
        {
            if (File.Exists(Path.Combine(dir, ".pending"))) return Path.GetFileName(dir);
        }
        return null;
    }

    public void ConfirmBoot(string version)
    {
        var dir = _paths.VersionDir(version);
        TryDelete(Path.Combine(dir, ".pending"));
        TryDelete(Path.Combine(dir, "bootfail.txt"));
    }

    public int RecordBootFailure(string version)
    {
        var file = Path.Combine(_paths.VersionDir(version), "bootfail.txt");
        var count = 0;
        if (File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), out var parsed)) count = parsed;
        count++;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, count.ToString());
        return count;
    }

    public bool ShouldWatchdogRollback(int threshold = 2)
    {
        var pending = PendingVersion();
        if (pending is null) return false;
        var file = Path.Combine(_paths.VersionDir(pending), "bootfail.txt");
        if (!File.Exists(file)) return false;
        return int.TryParse(File.ReadAllText(file).Trim(), out var n) && n >= threshold;
    }

    /// <summary>清掉空的下载临时目录（不删未完成的 .part）。</summary>
    public void CleanupDownloads()
    {
        if (!Directory.Exists(_paths.DownloadsDir)) return;
        foreach (var dir in Directory.GetDirectories(_paths.DownloadsDir))
        {
            try
            {
                if (Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length == 0)
                    Directory.Delete(dir, recursive: true);
            }
            catch { }
        }
    }

    /// <summary>清垃圾：半截的 *.tmp 版本目录、不属于当前版本的下载残留。</summary>
    public void CleanupStale(string keep)
    {
        try
        {
            if (Directory.Exists(_paths.VersionsDir))
            {
                foreach (var dir in Directory.GetDirectories(_paths.VersionsDir))
                {
                    var name = Path.GetFileName(dir);
                    if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                        try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }
            var upd = Path.Combine(_paths.DataDir, "update");
            if (Directory.Exists(upd))
            {
                foreach (var file in Directory.GetFiles(upd))
                {
                    var n = Path.GetFileName(file);
                    if (!n.StartsWith(keep, StringComparison.OrdinalIgnoreCase))
                        try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }
    }

    public void CleanupVersions(string keep, string? alsoKeep = null)
    {
        if (!Directory.Exists(_paths.VersionsDir)) return;
        foreach (var dir in Directory.GetDirectories(_paths.VersionsDir))
        {
            var name = Path.GetFileName(dir);
            if (string.Equals(name, keep, StringComparison.OrdinalIgnoreCase)) continue;
            if (alsoKeep is not null && string.Equals(name, alsoKeep, StringComparison.OrdinalIgnoreCase)) continue;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>进度里显示的包名：payload.zip / payload-amd.zip。</summary>
    private static string ArchiveLabel(string url)
    {
        try
        {
            var name = Path.GetFileName(new Uri(url).AbsolutePath);
            return string.IsNullOrWhiteSpace(name) ? "运行环境包" : name;
        }
        catch { return "运行环境包"; }
    }

    private static string ArchiveTag(string url)
    {
        var name = ArchiveLabel(url);
        return name.Contains("amd", StringComparison.OrdinalIgnoreCase) ? "amd" : "nvidia";
    }

    private static bool SameVersion(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);

    private static bool TryHardLink(string existing, string newFile)
    {
        try { return CreateHardLinkW(newFile, existing, IntPtr.Zero); }
        catch { return false; }
    }
}
