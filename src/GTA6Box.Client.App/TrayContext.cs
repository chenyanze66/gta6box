using System.Diagnostics;
using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Client.App;

public sealed class TrayContext : ApplicationContext
{
    private readonly string _root;
    private readonly NotifyIcon _icon;
    private readonly System.Windows.Forms.Timer _timer;
    private MainForm? _form;
    private PerformanceWatcher? _perf;
    private bool _busy;

    public TrayContext(string root, bool showOnStart = false)
    {
        _root = root;
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开面板", null, (_, _) => ShowForm());
        menu.Items.Add("启动游戏", null, (_, _) => LaunchGame());
        menu.Items.Add("关闭游戏", null, (_, _) => CloseGame());
        var promptItem = new ToolStripMenuItem("键位提示：" + PromptModeText());
        promptItem.Click += (_, _) => { CyclePromptMode(); promptItem.Text = "键位提示：" + PromptModeText(); };
        menu.Items.Add(promptItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Quit());

        _icon = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Visible = true,
            Text = "GTA6Box",
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => ShowForm();

        _timer = new System.Windows.Forms.Timer { Interval = 5 * 60 * 1000 };
        _timer.Tick += async (_, _) => await TickAsync().ConfigureAwait(false);
        _timer.Start();

        // 单独的心跳：60 秒一次，后台「程序运行中」才能准
        _hb = new System.Windows.Forms.Timer { Interval = 60 * 1000 };
        _hb.Tick += async (_, _) => await SendHeartbeatAsync(true).ConfigureAwait(false);
        _hb.Start();
        _ = SendHeartbeatAsync(true);

        // 启动 30 秒后先跑一次，避免和开机自启抢磁盘
        var first = new System.Windows.Forms.Timer { Interval = 30 * 1000 };
        first.Tick += async (_, _) =>
        {
            first.Stop();
            first.Dispose();
            await TickAsync().ConfigureAwait(false);
        };
        first.Start();

        // 帧数自检：读 play.log 尾部，呈现帧低于 60 时提示一次
        _perf = new PerformanceWatcher(_root, msg => _icon.ShowBalloonTip(8000, "GTA6Box 帧数偏低", msg, ToolTipIcon.Warning));

        _icon.ShowBalloonTip(4000, "GTA6Box", "后台运行中，会自动同步更新", ToolTipIcon.Info);
        if (showOnStart) ShowForm();

        // 自动化测试用：启动 3 秒后自动点一次「启动游戏」
        if (Environment.GetEnvironmentVariable("GTA6BOX_AUTOLAUNCH") == "1")
        {
            var auto = new System.Windows.Forms.Timer { Interval = 3000 };
            auto.Tick += (_, _) =>
            {
                auto.Stop();
                auto.Dispose();
                try { LaunchGame(); } catch (Exception ex) { Shell.Log(_root, "自动启动失败: " + ex.Message); }
            };
            auto.Start();
        }

        // 再次双击桌面图标：第二个实例发信号，这里把面板叫出来
        try
        {
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Global\GTA6Box-Show");
            _marshal = new Control();
            _ = _marshal.Handle;   // 在 UI 线程上创建句柄，之后用它把调用排回 UI 线程
            _waiter = new Thread(() =>
            {
                while (true)
                {
                    _showSignal.WaitOne();
                    try
                    {
                        if (_marshal is { IsDisposed: false, IsHandleCreated: true })
                            _marshal.BeginInvoke(new Action(() => { try { ShowForm(); } catch { } }));
                    }
                    catch { }
                }
            })
            { IsBackground = true, Name = "show-signal" };
            _waiter.Start();
        }
        catch { }
    }

    public string Root => _root;

    /// <summary>把面板叫出来（第二个实例发信号时也会走这里）。</summary>
    public void ShowForm()
    {
        if (_form is null || _form.IsDisposed)
        {
            _form = new MainForm(_root, LaunchGame, CloseGame, () => TickAsync(), ExtractGame, PickArchiveDir,
            ScanAll, CancelExtract, CyclePrompts, Uninstall);
            _form.FormClosed += (_, _) => { _form = null; };
            _form.Show();
        }
        else
        {
            _form.Show();
            _form.WindowState = FormWindowState.Normal;
            _form.Activate();
        }
    }

    private EventWaitHandle? _showSignal;
    private Thread? _waiter;
    private Control? _marshal;
    private System.Windows.Forms.Timer? _hb;

    private async Task TickAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            // 按本机硬件生成/维护启动参数（放在用户目录，更新不会覆盖）
            try
            {
                SettingsProfile.Ensure(_root);
                var hw = HardwareDetect.Load(_root);
                // 老缓存里没有 CPU/内存字段，重测一次
                if (hw is null || string.IsNullOrEmpty(hw.Cpu)) hw = HardwareDetect.Detect(_root);
                if (hw is not null)
                {
                    ApiClient.GpuText = hw.Describe();
                    ApiClient.CpuText = hw.Host();
                    ApiClient.RamMb = hw.RamMb;
                    if (Environment.GetEnvironmentVariable("GTA6BOX_GPU") is null)
                        Shell.Log(_root, "本机硬件: " + hw.Describe() + " | " + hw.Host());
                }
            }
            catch { }

            // 启动先把上次留下的半截版本/下载残渣清掉
            try
            {
                var pathsClean = new AppPaths(_root);
                var curClean = pathsClean.ReadCurrent() ?? "";
                new UpdateEngine(pathsClean, new LocalDirectorySource(pathsClean.Root)).CleanupStale(curClean);
            }
            catch { }

            // 一启动就找：既没游戏也没压缩包时，全盘扫一次（不等更新下载完）
            if (!_scanTried)
            {
                _scanTried = true;
                try
                {
                    var cfg0 = AppConfig.Load(_root);
                    var probe = GameLocator.Locate(cfg0.GameDir, null, cfg0.ArchiveDir);
                    Shell.Log(_root, "启动判断: game=" + (cfg0.GameDir ?? "-") + " archive="
                                     + (cfg0.ArchiveDir ?? "-") + " status=" + probe.Status);
                    if (probe.Status == GameStatus.NotFound) ScanAll();
                }
                catch (Exception ex) { Shell.Log(_root, "启动判断失败: " + ex.Message); }
            }

            var record = await Shell.TickAsync(_root, null).ConfigureAwait(true);
            if (record is { Status: "updated" })
            {
                try { _icon.ShowBalloonTip(6000, "GTA6Box 运行环境已就绪", "已更新到 " + (record.To ?? "") + "，可以启动游戏", ToolTipIcon.Info); } catch { }
            }
            _form?.RefreshStatus(record);

            // 运行时描述：换内核只改 payload 的 runtime.json
            try
            {
                var rt = RuntimeInfo.Load(new AppPaths(_root));
                GameLauncher.GameProcessNames = rt.Processes;
            }
            catch { }

            // 心跳：告诉后台程序正在运行
            _ = SendHeartbeatAsync(true);

            // 没解压完 / 上次解压失败：每次启动自动再试一次
            TryAutoExtract();


            // 客户端自身更新：有新版就下载替换并重启
            var cfg = AppConfig.Load(_root);
            var clientResult = await ClientUpdater.CheckAsync(_root, cfg.Server, m => Shell.Log(_root, m))
                .ConfigureAwait(true);
            if (clientResult is not null && clientResult != "applied")
                Shell.Log(_root, clientResult);
            if (record.Status == "updated")
                _icon.ShowBalloonTip(4000, "GTA6Box", "已更新到 " + record.To, ToolTipIcon.Info);
            else if (record.Status == "failed")
                _icon.ShowBalloonTip(4000, "GTA6Box", "更新失败：" + record.Error, ToolTipIcon.Warning);
        }
        finally { _busy = false; }
    }

    private bool _warnedMemory;

    /// <summary>提交上限快用完了（16G 内存 + 小分页文件常见），启动前提醒一次。</summary>
    private void WarnIfMemoryTight()
    {
        if (_warnedMemory) return;
        var freeGb = MemoryInfo.CommitFree / 1073741824.0;
        var ramGb = MemoryInfo.TotalPhysical / 1073741824.0;
        if (freeGb >= 3.5 && ramGb >= 15) return;
        _warnedMemory = true;
        var msg = "内存偏紧，游戏可能闪退。\n\n"
                  + "物理内存：" + ramGb.ToString("F0") + " GB\n"
                  + "可提交内存剩余：" + freeGb.ToString("F1") + " GB\n\n"
                  + "建议：把虚拟内存（分页文件）调到 30 GB，放在空闲空间大的盘，然后重启。\n"
                  + "路径：此电脑 → 属性 → 高级系统设置 → 性能设置 → 高级 → 虚拟内存";
        Shell.Log(_root, "内存偏紧: 剩余 " + freeGb.ToString("F1") + " GB / 物理 " + ramGb.ToString("F0") + " GB");
        MessageBox.Show(msg, "GTA6Box", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void LaunchGame()
    {
        WarnIfMemoryTight();
        try
        {
            var paths = new AppPaths(_root);
            var cfg = AppConfig.Load(_root);
            var loc = GameLocator.Locate(cfg.GameDir, null, cfg.ArchiveDir);
            if (loc.Status != GameStatus.Found || loc.ExePath is null)
            {
                MessageBox.Show("没找到游戏本体：" + loc.Status + "，请在设置里选目录", "GTA6Box");
                return;
            }
            if (GameLauncher.IsRunning()) { MessageBox.Show("游戏已经在跑了", "GTA6Box"); return; }

            var payload = paths.ReadCurrent() is { } ver ? paths.VersionDir(ver) : cfg.PayloadDir;

            // 把这台机器的启动参数套进 payload（用户改过的设置优先，更新不会冲掉）
            SettingsProfile.ApplyToPayload(_root, payload, m => Shell.Log(_root, m));

            StartSensProxy(payload);

            // 启动脚本：优先用 payload 的 runtime.json，其次配置里的 LaunchScript
        var rtInfo = RuntimeInfo.Load(new AppPaths(_root));
        var scriptName = string.IsNullOrWhiteSpace(rtInfo.LaunchScript) ? cfg.LaunchScript : rtInfo.LaunchScript;
        GameLauncher.GameProcessNames = rtInfo.Processes;
        var psi = GameLauncher.BuildStart(payload, loc.ExePath, scriptName, true, 6);
            // 把 play.ps1 的输出存到 play.log，出问题能直接看到原因
            var playLog = Path.Combine(payload, "logs", "play.log");
            try { Directory.CreateDirectory(Path.GetDirectoryName(playLog)!); File.WriteAllText(playLog, "== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 启动 ==" + Environment.NewLine); } catch { }
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            var proc = new Process { StartInfo = psi };
            void AppendPlayLog(string? s)
            {
                if (string.IsNullOrWhiteSpace(s)) return;
                try { File.AppendAllText(playLog, s + Environment.NewLine); } catch { }
            }
            proc.OutputDataReceived += (_, e) => AppendPlayLog(e.Data);
            proc.ErrorDataReceived += (_, e) => AppendPlayLog(e.Data);
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            Shell.Log(_root, "拉起游戏 pid=" + proc?.Id + " 运行时=" + rtInfo.Name + " 脚本=" + scriptName);

            var watch = new System.Windows.Forms.Timer { Interval = 3000 };
            var ticks = 0;
            var startedAt = DateTime.UtcNow;
            var okReported = false;
            watch.Tick += async (_, _) =>
            {
                ticks++;
                var running = GameLauncher.IsRunning();
                var elapsed = (DateTime.UtcNow - startedAt).TotalSeconds;

                // 兼容性统计：跑满 60 秒算成功；60 秒内消失算崩溃；之后退出算正常退出
                if (running && !okReported && elapsed >= 60)
                {
                    okReported = true;
                    var id0 = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
                    _ = new UpdateClient(paths, cfg, id0, m => Shell.Log(_root, m))
                        .ReportGameAsync("game_ok", null, "gpu=" + (ApiClient.GpuText ?? ""));
                    Shell.Log(_root, "游戏运行正常（已上报兼容性）");
                }
                if (!running)
                {
                    var id1 = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
                    var client = new UpdateClient(paths, cfg, id1, m => Shell.Log(_root, m));
                    if (!okReported && elapsed < 60)
                        _ = client.ReportGameAsync("game_crash", elapsed, LastDarnerLog());
                    else if (okReported)
                        // 退出也带 darner 日志尾部：闪退时只有这里能看到原因
                _ = client.ReportGameAsync("game_exit", elapsed, LastDarnerLog());
                }
                if (!running && _sensProxy is not null)
                {
                    StopSensProxy();   // 游戏没了就收掉热键代理（它退出时不落盘，值由定时保存保证）
                }
                // 冷启动要跑 nvidia-smi、存档备份、UAC 提权、缓存迁移，3 秒判定太短会误判失败
                if (GameLauncher.IsRunning())
                {
                    var id = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
                    new UpdateClient(paths, cfg, id, m => Shell.Log(_root, m)).ConfirmBoot();
                    watch.Stop();
                    return;
                }
                // 脚本已经退出且没有游戏进程 → 立刻判失败；否则最多等 120 秒
                var scriptGone = false;
                try { scriptGone = proc.HasExited; } catch { }
                if (!scriptGone && elapsed < 120) return;
                var idFail = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
                await new UpdateClient(paths, cfg, idFail, m => Shell.Log(_root, m))
                    .ReportBootFailureAsync(CancellationToken.None).ConfigureAwait(true);
                _icon.ShowBalloonTip(4000, "GTA6Box", "游戏没起来，已记一次启动失败", ToolTipIcon.Warning);
                watch.Stop();
            };
            watch.Start();
        }
        catch (Exception ex)
        {
            StopSensProxy();
            MessageBox.Show("启动失败：" + ex.Message, "GTA6Box");
        }
    }

    /// <summary>用户点「解压游戏本体」：先确认再开始。</summary>
    public void ExtractGame() => StartExtract(auto: false);

    private bool _scanning;
    private bool _scanTried;

    /// <summary>全盘扫描：找不到游戏/压缩包时把整块盘翻一遍。</summary>
    /// <summary>取消解压：杀掉 unrar，已解出的部分保留。</summary>
    public void CancelExtract()
    {
        try { _extractCts?.Cancel(); } catch { }
        GTA6Box.Client.Core.GameExtractor.KillLeftover();
        Shell.Log(_root, "用户取消解压");
        try { _form?.SetExtracting(false); } catch { }
    }

    public void ScanAll()
    {
        if (_scanning) return;
        _scanning = true;
        Task.Run(async () =>
        {
            try
            {
                Shell.Log(_root, "开始全盘扫描（找已解压的游戏本体或分卷压缩包）");
                _form?.SetTransientStatus("全盘扫描中…");
                var result = await GameScanner.ScanAsync(
                    (dirs, current) => BeginInvokeOnUi(() =>
                        _form?.SetTransientStatus("全盘扫描中 · 已看 " + dirs + " 个目录")),
                    CancellationToken.None,
                    m => Shell.Log(_root, m)).ConfigureAwait(false);

                BeginInvokeOnUi(() =>
                {
                    _form?.SetTransientStatus(null);
                    var cfg = AppConfig.Load(_root);
                    if (result.Status == GameStatus.Found && result.GameDir is not null)
                    {
                        cfg.GameDir = result.GameDir;
                        cfg.Save(_root);
                        Shell.Log(_root, "全盘扫描命中游戏目录: " + result.GameDir);
                        _icon.ShowBalloonTip(5000, "GTA6Box", "已找到游戏本体：" + result.GameDir, ToolTipIcon.Info);
                    }
                    else if (result.Status == GameStatus.NeedsExtract && result.ArchiveDir is not null)
                    {
                        cfg.ArchiveDir = result.ArchiveDir;
                        cfg.Save(_root);
                        Shell.Log(_root, "全盘扫描命中压缩包: " + result.ArchiveDir
                                         + "（" + result.PartCount + " 卷），准备解压");
                        _icon.ShowBalloonTip(5000, "GTA6Box",
                            "找到压缩包（" + result.PartCount + " 卷），开始解压", ToolTipIcon.Info);
                        StartExtract(auto: true);
                    }
                    else
                    {
                        Shell.Log(_root, "全盘扫描完成：扫了 " + result.DirsScanned + " 个目录，没找到游戏或压缩包");
                        _icon.ShowBalloonTip(6000, "GTA6Box 没找到游戏",
                            "整盘扫描了 " + result.DirsScanned + " 个目录。可点「选择压缩包位置」手动指定。",
                            ToolTipIcon.Warning);
                    }
                    _form?.RefreshStatus(Shell.ReadLast(_root));
                });
            }
            catch (Exception ex)
            {
                Shell.Log(_root, "全盘扫描失败: " + ex.Message);
                BeginInvokeOnUi(() => _form?.SetTransientStatus(null));
            }
            finally { _scanning = false; }
        });
    }

    /// <summary>用户指定放着分卷 rar 的文件夹，然后立即开始解压。</summary>
    public void PickArchiveDir()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择放游戏本体压缩包的文件夹（里面有 part1.rar / part01.rar 这些分卷）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        var cfg = AppConfig.Load(_root);
        if (!string.IsNullOrWhiteSpace(cfg.ArchiveDir) && Directory.Exists(cfg.ArchiveDir))
            dlg.SelectedPath = cfg.ArchiveDir;
        if (dlg.ShowDialog() != DialogResult.OK) return;

        var dir = dlg.SelectedPath;
        var parts = GameExtractor.PartFiles(dir);
        if (parts.Count == 0)
        {
            MessageBox.Show("这个文件夹里没找到分卷。\n\n请选择放 part1.rar / part01.rar 那一堆文件的地方。",
                "GTA6Box", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        cfg.ArchiveDir = dir;
        cfg.Save(_root);
        Shell.Log(_root, "指定压缩包目录: " + dir + "（" + parts.Count + " 卷）");
        _form?.RefreshStatus(Shell.ReadLast(_root));
        StartExtract(auto: false);
    }

    private bool _autoExtractTried;
    private bool _extracting;
    private CancellationTokenSource? _extractCts;
    private string? _extractPhase;
    private int _extractPercent;
    private string? _extractFile;

    /// <summary>每次启动最多自动尝试一次；失败就等下一次启动再试，直到解压成功。</summary>
    private void TryAutoExtract()
    {
        if (_autoExtractTried || _extracting) return;
        try
        {
            var paths = new AppPaths(_root);
            if (paths.ReadCurrent() is null) return;   // 运行环境还没就绪，先别解压

            var cfg = AppConfig.Load(_root);
            var loc = GameLocator.Locate(cfg.GameDir, null, cfg.ArchiveDir);
            _autoExtractTried = true;                   // 本次启动只试一次
            if (loc.Status != GameStatus.NeedsExtract || loc.ArchiveDir is null) return;

            Shell.Log(_root, "检测到压缩包但游戏本体未就绪，自动开始解压（失败下次启动再试）");
            StartExtract(auto: true);
        }
        catch (Exception ex) { Shell.Log(_root, "自动解压检查失败: " + ex.Message); }
    }

    private void StartExtract(bool auto)
    {
        if (_extracting) return;
        var cfg = AppConfig.Load(_root);
        var loc = GameLocator.Locate(cfg.GameDir, null, cfg.ArchiveDir);
        if (loc.Status == GameStatus.Found)
        {
            if (!auto) MessageBox.Show("已经解压好了，不需要再解压：\n" + loc.GameDir, "GTA6Box");
            return;
        }
        if (loc.Status != GameStatus.NeedsExtract || loc.ArchiveDir is null)
        {
            if (!auto) MessageBox.Show("没找到压缩包。请先选游戏目录，或把 49 卷放到同一文件夹。", "GTA6Box");
            return;
        }

        var parent = Path.GetDirectoryName(loc.ArchiveDir.TrimEnd(Path.DirectorySeparatorChar))
                     ?? loc.ArchiveDir;
        var target = Path.Combine(parent, "extracted");
        var plan = GameExtractor.Plan(loc.ArchiveDir, target, 500L * 1024 * 1024 * 1024);
        if (!plan.CanExtract)
        {
            if (auto) Shell.Log(_root, "自动解压跳过：" + (plan.Reason ?? "未知原因"));
            else MessageBox.Show("现在不能解压：\n\n" + plan.Describe() + "\n\n" + (plan.Reason ?? ""), "GTA6Box");
            return;
        }

        if (!auto)
        {
            var confirm = MessageBox.Show(
                "准备解压到：\n" + plan.TargetDir + "\n\n" + plan.Describe()
                + "\n\n解压过程中请不要关闭程序。开始吗？", "GTA6Box 解压",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes) return;
        }
        else
        {
            _icon.ShowBalloonTip(4000, "GTA6Box", "检测到压缩包，正在自动解压游戏本体", ToolTipIcon.Info);
        }

        _extracting = true;
        Shell.Log(_root, "开始解压 " + plan.ArchiveDir + " → " + plan.TargetDir
                         + "（" + plan.Describe() + "）");

        // 解压进度也上报后台（每 3 秒一次，避免刷接口）
        var hbPaths = new AppPaths(_root);
        var hbId = DeviceIdentity.Load(Path.Combine(hbPaths.DataDir, "device.json"));
        var hbServer = cfg.Server;
        var lastReport = DateTime.MinValue;
        void ReportExtract(string phase, int percent, string? file)
        {
            try
            {
                if (string.IsNullOrEmpty(hbId.DeviceId)) return;
                var now = DateTime.UtcNow;
                if (phase == "extract" && (now - lastReport).TotalSeconds < 3) return;
                lastReport = now;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var api = new ApiClient(hbServer);
                        await api.ReportExtractAsync(hbId.DeviceId, hbId.Token, phase, percent, file,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { }
                });
            }
            catch { }
        }
        Task.Run(async () =>
        {
          try
          {
            // 解压心跳：unrar 大文件可能几十秒不报进度，定时重写最后一次状态
            var extractHeartbeat = new System.Threading.Timer(_ =>
            {
                try { GTA6Box.Client.Core.ProgressFile.Write(_root, _extractPhase ?? "extract", _extractPercent, _extractFile, 0, 0); } catch { }
            }, null, 2000, 2000);
            var progress = new Progress<ExtractProgress>(p =>
            {
                // 面板实时显示：解压中 xx% · 文件名
                _extractPhase = p.Phase == "extract" ? "extract" : "extract_verify";
                _extractPercent = p.Percent;
                _extractFile = p.Current is null ? null : Path.GetFileName(p.Current);
                ProgressFile.Write(_root, p.Phase == "extract" ? "extract" : "extract_verify",
                    p.Percent, p.Current is null ? null : Path.GetFileName(p.Current), p.Done, 0);
                if (p.Phase == "extract" && p.Percent % 10 == 0)
                    Shell.Log(_root, "解压 " + p.Percent + "%"
                                     + (p.Current is null ? "" : " " + Path.GetFileName(p.Current)));
                ReportExtract(p.Phase == "extract" ? "extract" : "verify", p.Percent,
                    p.Current is null ? null : Path.GetFileName(p.Current));
            });
            var result = await GameExtractor.RunAsync(plan, progress, deleteArchives: true,
                CancellationToken.None).ConfigureAwait(false);
            extractHeartbeat.Dispose();

            BeginInvokeOnUi(() =>
            {
                _extracting = false;
                try { _form?.SetExtracting(false); } catch { }
                if (result.Success)
                {
                    ReportExtract("done", 100, null);
                    // 解压成功：把游戏目录写进配置，用户不用再手动选
                    try
                    {
                        var cfgOk = AppConfig.Load(_root);
                        var rootDir = GameExtractor.GameRoot ?? plan.TargetDir;
                        if (!string.IsNullOrWhiteSpace(rootDir))
                        {
                            cfgOk.GameDir = rootDir;
                            cfgOk.ArchiveDir = null;   // 压缩包已删，清掉旧指向
                            cfgOk.Save(_root);
                            Shell.Log(_root, "已写入游戏目录: " + rootDir);
                        }
                    }
                    catch { }
                    Shell.Log(_root, "解压完成，主程序" + (result.CopiedMaster ? "已自动放入" : "已存在")
                                     + "，压缩包" + (result.ArchivesDeleted ? "已删除" : "保留"));
                    MessageBox.Show("解压完成！\n\n游戏目录：" + (GameExtractor.GameRoot ?? plan.TargetDir)
                        + "\n" + (result.CopiedMaster ? "主程序已自动放好。\n" : "")
                        + (result.ArchivesDeleted ? "压缩包已删除，腾出空间。\n" : "")
                        + "\n现在可以点「启动游戏」了。", "GTA6Box");
                }
                else
                {
                    ReportExtract("failed", 0, result.Error);
                    Shell.Log(_root, "解压失败: " + result.Error);
                    if (auto)
                        _icon.ShowBalloonTip(6000, "GTA6Box 解压未完成", result.Error + "（下次启动会自动再试）",
                            ToolTipIcon.Warning);
                    else
                        MessageBox.Show("解压没有完成：\n\n" + result.Error + "\n\n压缩包都还在，可以修好后再试。",
                            "GTA6Box", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                _extracting = false;
                ProgressFile.Clear(_root);
                _form?.RefreshStatus(Shell.ReadLast(_root));
            });
          }
          catch (Exception ex)
          {
              // 以前这里抛异常会被吞掉，只看到「开始解压」然后就没了
              Shell.Log(_root, "解压异常: " + ex.GetType().Name + ": " + ex.Message);
              _extracting = false;
              ProgressFile.Clear(_root);
              BeginInvokeOnUi(() => _icon.ShowBalloonTip(6000, "GTA6Box 解压失败",
                  ex.Message + "（下次启动会自动再试）", ToolTipIcon.Warning));
          }
        });
    }

    /// <summary>托盘/窗口图标：内嵌的品牌 ICO（多尺寸，任务栏小图标也清楚）。</summary>
    private static Icon LoadAppIcon()
    {
        try
        {
            using var s = typeof(TrayContext).Assembly.GetManifestResourceStream("GTA6Box.App.ico");
            if (s is not null) return new Icon(s, new Size(32, 32));
        }
        catch { }
        return SystemIcons.Application;
    }

    private Process? _sensProxy;

    /// <summary>最近一次运行时日志的最后几行：Larp 在 payload\logs\play.log，Darner 在 %LOCALAPPDATA%\darner\logs。</summary>
    private string LastDarnerLog()
    {
        // 优先按 runtime.json 的 logFile 找（Larp：logs/play.log；Darner：空，走下面的回退）
        try
        {
            var paths = new AppPaths(_root);
            var rt = RuntimeInfo.Load(paths);
            var logPath = rt.ResolveLog(paths);
            if (!string.IsNullOrEmpty(logPath) && File.Exists(logPath))
            {
                var text = ReadTail(logPath, 25, 2000);
                if (text.Length > 0) return "[" + rt.Name + "] " + text;
            }
        }
        catch { }
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "darner", "logs");
            if (!Directory.Exists(dir)) return "";
            var file = Directory.GetFiles(dir, "*.log").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (file is null) return "";
            return ReadTail(file, 25, 2000);
        }
        catch { return ""; }
    }

    private static string ReadTail(string file, int lines, int maxChars)
    {
        var all = File.ReadAllLines(file);
        var tail = all.Length > lines ? all[^lines..] : all;
        var text = string.Join(" | ", tail);
        return text.Length > maxChars ? text[..maxChars] : text;
    }

    /// <summary>拉起鼠标灵敏度热键代理：PgUp/PgDn 加减，退出时把值写回设置。</summary>
    private void StartSensProxy(string payloadDir)
    {
        try
        {
            var script = Path.Combine(_root, "data", "tools", "sens-hotkey.ps1");
            if (!File.Exists(script)) return;
            var main = Path.Combine(payloadDir, "VIctory-RTX", "darner-settings.txt");
            var mirror = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "darner", "darner-settings.txt");
            var user = SettingsProfile.UserPath(_root);
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
        psi.Environment["LARP_PROMPTS"] = string.IsNullOrEmpty(PromptModeOverride()) ? "xbox" : PromptModeOverride();
            foreach (var a in new[]
                     {
                         "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-Settings", main, "-SettingsMirror", mirror, "-UserSettings", user,
                     })
            {
                psi.ArgumentList.Add(a);
            }
            _sensProxy = Process.Start(psi);
            Shell.Log(_root, "灵敏度热键已启用（PgUp 加快 / PgDn 减慢，会自动记住）");
        }
        catch (Exception ex)
        {
            Shell.Log(_root, "灵敏度热键启动失败: " + ex.Message);
        }
    }

    private void StopSensProxy()
    {
        try
        {
            if (_sensProxy is { HasExited: false })
            {
                _sensProxy.Kill(entireProcessTree: true);
                Shell.Log(_root, "灵敏度热键已停止");
            }
        }
        catch { }
        _sensProxy = null;
    }

    private void BeginInvokeOnUi(Action action)
    {
        if (_form is { IsDisposed: false, IsHandleCreated: true })
        {
            _form.BeginInvoke(action);
        }
        else if (_marshal is { IsDisposed: false, IsHandleCreated: true })
        {
            _marshal.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }

    private void CloseGame()
    {
        var ok = GameLauncher.CloseGame(TimeSpan.FromSeconds(30));
        Shell.Log(_root, ok ? "游戏已退出" : "超时强杀");
        StopSensProxy();
    }

    private void Uninstall()
    {
        var answer = MessageBox.Show(
            "确定卸载 GTA6Box？\n\n会移除开机自启和桌面快捷方式。\n点「是」会同时删除安装目录（含已下载的版本文件）。",
            "GTA6Box 卸载", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (answer != DialogResult.Yes) return;

        var keepFiles = MessageBox.Show("是否保留安装目录里的文件？\n点「是」保留，点「否」一并删除。",
            "GTA6Box 卸载", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

        // 卸载前先让后台知道（最多等 3 秒，发不出去也照常卸载）
        try
        {
            var cfg = AppConfig.Load(_root);
            var paths = new AppPaths(_root);
            var id = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
            new UpdateClient(paths, cfg, id, m => Shell.Log(_root, m))
                .ReportUninstallAsync(CancellationToken.None).GetAwaiter().GetResult();
            Shell.Log(_root, "已上报卸载");
        }
        catch { }

        Shell.Uninstall(_root, deleteFiles: keepFiles == DialogResult.No);
        Quit();
    }

    /// <summary>告诉服务端「程序在不在跑」，后台据此显示运行状态。</summary>
    /// <summary>用户在本机选的键位提示模式（auto/keys/xbox/playstation），空表示跟随云端。</summary>
    private string PromptModeOverride()
    {
        try
        {
            var f = Path.Combine(_root, "data", "prompt-mode.txt");
            return File.Exists(f) ? File.ReadAllText(f).Trim() : "";
        }
        catch { return ""; }
    }

    private void CyclePrompts()
    {
        CyclePromptMode();
        try { _form?.SetPromptMode(PromptModeText()); } catch { }
    }

    private string PromptModeText()
    {
        var m = PromptModeOverride();
        return m switch { "auto" => "自动", "keys" => "键盘", "xbox" => "Xbox", "playstation" => "PlayStation", _ => "自动" };
    }

    /// <summary>托盘里点一下循环切换：自动 → 键盘 → Xbox → PlayStation。</summary>
    private void CyclePromptMode()
    {
        var order = new[] { "auto", "keys", "xbox", "playstation" };
        var cur = PromptModeOverride();
        var idx = Array.IndexOf(order, string.IsNullOrEmpty(cur) ? "auto" : cur);
        var next = order[(idx + 1) % order.Length];
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "data"));
            File.WriteAllText(Path.Combine(_root, "data", "prompt-mode.txt"), next);
            Shell.Log(_root, "键位提示切换为: " + next + "（下次启动游戏生效）");
            _icon.ShowBalloonTip(3000, "GTA6Box", "键位提示: " + PromptModeText() + "，下次启动游戏生效", ToolTipIcon.Info);
        }
        catch { }
    }

    private async Task SendHeartbeatAsync(bool running)
    {
        try
        {
            var paths = new AppPaths(_root);
            var id = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
            if (string.IsNullOrEmpty(id.DeviceId)) return;
            var cfg = AppConfig.Load(_root);
            using var api = new ApiClient(cfg.Server);
            var hb = await api.HeartbeatAsync(id.DeviceId, id.Token, running,
                UpdateClient.ClientVersion, paths.ReadCurrent(), CancellationToken.None).ConfigureAwait(false);
            // 云端下发的启动参数落盘，play.ps1 启动时读取
            try
            {
                var ovFile = Path.Combine(paths.DataDir, "launch-overrides.json");
                if (hb.Params is { Count: > 0 })
                    File.WriteAllText(ovFile, System.Text.Json.JsonSerializer.Serialize(hb.Params));
                else if (File.Exists(ovFile)) File.Delete(ovFile);
    // 本地手动选择的键位提示优先于云端默认（用户在托盘切过就以本地为准）
    var pm = PromptModeOverride();
    if (!string.IsNullOrEmpty(pm))
    {
        var cur = File.Exists(ovFile) ? (System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ovFile)) ?? new()) : new();
        cur["LARP_PROMPTS"] = pm;
        File.WriteAllText(ovFile, System.Text.Json.JsonSerializer.Serialize(cur));
    }
            }
            catch { }

            if (running && hb.NeedUpdate)
            {
                if (hb.Position <= 1)
                {
                    // 轮到我了：不等轮询，立刻去要名额
                    _ = Task.Run(async () => { try { await TickAsync().ConfigureAwait(false); } catch { } });
                }
                else
                {
                    try { _form?.SetTransientStatus("排队中，前面还有 " + (hb.Position - 1) + " 台"); } catch { }
                }
            }
        }
        catch { }
    }


    /// <summary>清理旧着色器缓存：只删与当前显卡/驱动不匹配的旧 pipelines 目录，保留正在用的那个。</summary>
    private void CleanOldShaderCache()
    {
        try
        {
            var installRoot = Path.GetFullPath(Path.Combine(_root, "..", ".."));
            var cacheRoot = Path.Combine(installRoot, "cache", "larp");
            if (!Directory.Exists(cacheRoot))
                cacheRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GTA6Box", "cache", "larp");
            var pipeDir = Path.Combine(cacheRoot, "pipelines");
            if (!Directory.Exists(pipeDir))
            {
                MessageBox.Show("还没有着色器缓存，不需要清理。", "GTA6Box");
                return;
            }

            var dirs = new DirectoryInfo(pipeDir).GetDirectories("blobs-*")
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .ToList();
            if (dirs.Count <= 1)
            {
                MessageBox.Show("只有一份缓存（正在使用），不需要清理。", "GTA6Box");
                return;
            }

            // 最新的那份是当前在用的，其余是换显卡/换驱动留下的旧缓存
            var keep = dirs[0];
            var old = dirs.Skip(1).ToList();
            long bytes = 0;
            foreach (var d in old)
                bytes += d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            var gb = bytes / 1024.0 / 1024 / 1024;

            var msg = "保留：" + keep.Name.Substring(0, Math.Min(48, keep.Name.Length)) + "…\n"
                    + "删除：" + old.Count + " 份旧缓存，约 " + gb.ToString("F2") + " GB\n\n"
                    + "这些是之前换显卡或换驱动时留下的，删掉不影响现在使用（下次需要会重新编译）。\n\n确定清理？";
            if (MessageBox.Show(msg, "清理旧着色器缓存", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            var freed = 0L;
            foreach (var d in old)
            {
                try
                {
                    var size = d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
                    d.Delete(true);
                    freed += size;
                }
                catch { }
            }
            Shell.Log(_root, "清理旧着色器缓存：释放 " + (freed / 1024.0 / 1024 / 1024).ToString("F2") + " GB");
            MessageBox.Show("已清理，释放 " + (freed / 1024.0 / 1024 / 1024).ToString("F2") + " GB。", "GTA6Box");
        }
        catch (Exception ex)
        {
            MessageBox.Show("清理失败：" + ex.Message, "GTA6Box");
        }
    }

    private void Quit()
    {
        // 退出前告诉后台：程序已关闭（最多等 3 秒）
        try { SendHeartbeatAsync(false).Wait(TimeSpan.FromSeconds(3)); } catch { }
        try { _hb?.Stop(); } catch { }
        _timer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
        _form?.Close();
        ExitThread();
    }
}