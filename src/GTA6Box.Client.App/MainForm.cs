using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Client.App;

/// <summary>状态行状态机：显示文案只由状态决定，不再靠字符串匹配。</summary>
public enum StatusKind { Idle, Queued, Downloading, Updating, Ready, Failed }

public sealed class MainForm : GlassForm
{
    private readonly string _root;
    private readonly Action _onLaunch;
    private readonly Action _onClose;
    private readonly Action _onExtract;
    private readonly Action _onUninstall;
    private GlassButton? _btnPick;
    private GlassButton? _btnLaunch;
    private GlassButton? _btnArchive;
    private GlassButton? _btnScan;
    private readonly Action _onPickArchive;
    private readonly Action _onScan;
    private readonly Action _onCancelExtract;
    private readonly Action _onCyclePrompts;
    private GlassButton _btnExtract = new();
    private GlassButton? _btnCancelExtract;
    private GlassButton? _btnPrompts;
    private readonly Func<Task> _onSync;

    private readonly Label _version = new() { AutoSize = true };
    private readonly Label _game = new() { AutoSize = true };
    private readonly Label _device = new() { AutoSize = true };
    private readonly Label _lastRun = new() { AutoSize = true };
    private readonly Label _clientVer = new() { AutoSize = true };
    private NeonBar? _progressBar;
    private Label? _progressText;
    private GlassCard? _logCard;
    private Label? _stateLine;
    private bool _progressActive;
    private bool _extractingFlag;
    /// <summary>状态行状态机：字符串不再作为状态判断依据。</summary>
    private StatusKind _statusKind = StatusKind.Idle;
    private Panel? _detailsPanel;
    private LinkLabel? _detailsLink;
    private Label? _versionFoot;
    private Label? _contextLine;
    private Label? _stateVer;
    private bool _draggingForm;
    private Point _dragFrom;

    private readonly LogView _log = new();

    public MainForm(string root, Action onLaunch, Action onClose, Func<Task> onSync, Action onExtract,
        Action onPickArchive, Action onScan, Action onCancelExtract, Action onCyclePrompts, Action onUninstall)
    {
        _onPickArchive = onPickArchive;
        _onScan = onScan;
        _onCancelExtract = onCancelExtract;
        _onCyclePrompts = onCyclePrompts;
        _onUninstall = onUninstall;
        _root = root;
        _onLaunch = onLaunch;
        _onClose = onClose;
        _onSync = onSync;
        _onExtract = onExtract;

        Text = "GTA6Box";
        ClientSize = new Size(640, CompactHeight);
        MinimumSize = new Size(560, 420);
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        DoubleBuffered = true;

        // 1. 画面：整屏唯一的"重"元素，靠右取景，左边留空给文字
        var hero = new Panel { Location = new Point(0, 0), Size = new Size(640, 208) };
        hero.Paint += (_, e) =>
        {
            var wall = GlassArt.Wallpaper(hero.Width, hero.Height);
            if (wall is not null) e.Graphics.DrawImage(wall, 0, 0, hero.Width, hero.Height);
            using (var dim = new SolidBrush(Color.FromArgb(70, 10, 13, 17)))
                e.Graphics.FillRectangle(dim, 0, 0, hero.Width, hero.Height);
            using (var left = new System.Drawing.Drawing2D.LinearGradientBrush(
                       new Rectangle(0, 0, hero.Width, hero.Height),
                       Color.FromArgb(215, 10, 13, 17), Color.FromArgb(30, 10, 13, 17), 0f))
                e.Graphics.FillRectangle(left, 0, 0, hero.Width, hero.Height);
            using (var bottom = new System.Drawing.Drawing2D.LinearGradientBrush(
                       new Rectangle(0, hero.Height - 72, hero.Width, 72),
                       Color.FromArgb(0, 15, 18, 22), Color.FromArgb(255, 15, 18, 22), 90f))
                e.Graphics.FillRectangle(bottom, 0, hero.Height - 72, hero.Width, 72);
        };

        var brand = new Label
        {
            Text = "GTA6Box",
            Font = new Font(Theme.UiFont.FontFamily, 26f, FontStyle.Bold),
            ForeColor = Color.White, BackColor = Color.Transparent, AutoSize = true,
            Location = new Point(32, 88),
        };
        var tagline = new Label
        {
            Text = "启动游戏、保持最新版本、出问题能退回上一版",
            Font = new Font(Theme.UiFont.FontFamily, 10.5f),
            ForeColor = Color.FromArgb(255, 163, 169, 184), BackColor = Color.Transparent, AutoSize = true,
            Location = new Point(34, 134),
        };
        hero.Controls.Add(brand);
        hero.Controls.Add(tagline);
        hero.MouseDown += (_, e) =>
        {
            var formPoint = new Point(e.X + hero.Left, e.Y + hero.Top);
            if (HitCaption(formPoint)) return;
            if (e.Button == MouseButtons.Left)
            {
                _dragFrom = formPoint;
                _draggingForm = true;
            }
        };
        hero.Paint += (_, e) => DrawCaptionButtons(e.Graphics);
        hero.MouseMove += (_, e) =>
        {
            if (!_draggingForm) return;
            var p = PointToScreen(new Point(e.X + hero.Left, e.Y + hero.Top));
            Location = new Point(p.X - _dragFrom.X, p.Y - _dragFrom.Y);
        };
        hero.MouseUp += (_, _) => _draggingForm = false;

        // 2. 当前状态：一行，够了
        var stateLine = new Label
        {
            Text = "", AutoSize = true, Location = new Point(32, 232),
            Font = Theme.BodyFont, ForeColor = Theme.Text,
            BackColor = Color.Transparent,
        };
        _stateLine = stateLine;
        var stateVer = new Label
        {
            Text = "", AutoSize = true, Location = new Point(32, 232),
            Font = Theme.MetaFont, ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
        };
        _stateVer = stateVer;

        var hairline = new Panel { Location = new Point(32, 268), Size = new Size(576, 1), BackColor = Theme.Line };

        // 3. 主操作
        _btnLaunch = new GlassButton
        {
            Text = "启动游戏", Primary = true, Big = true,
            Location = new Point(32, 292), Size = new Size(576, 48),
            Font = Theme.ButtonFont,
        };
        _btnLaunch.Click += (_, _) =>
        {
            if (GameLauncher.IsRunning()) _onClose();
            else _onLaunch();
        };

        // 4. 进度：细线 + 百分比，出现在需要的时候
        var progressBar = new NeonBar { Location = new Point(32, 348), Size = new Size(576, 6), Visible = false };
        var progressText = new Label
        {
            Text = "", AutoSize = false, Location = new Point(32, 360), Size = new Size(576, 18),
            ForeColor = Theme.Muted, BackColor = Color.Transparent,
            Font = new Font(Theme.UiFont.FontFamily, 9f), Visible = false,
        };

        // 5. 次操作与详情：文字，不是一堵按钮墙
        var actions = new FlowLayoutPanel
        {
            Location = new Point(32, 380), Size = new Size(576, 24),
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false, BackColor = Color.Transparent,
        };
        var linkDetails = LinkLabel("详情", ToggleDetails);
        var linkLogs = LinkLabel("运行日志", ToggleLog);
        var linkSettings = LinkLabel("设置", OpenSettings);
        _btnPick = new GlassButton { Text = "选择游戏目录", Size = new Size(104, 24), Visible = false, Font = Theme.LabelFont };
        _btnPick.Click += (_, _) => PickGameDir();
        _btnExtract = new GlassButton { Text = "解压游戏本体", Size = new Size(104, 24), Visible = false, Font = Theme.LabelFont };
        _btnExtract.Click += (_, _) => _onExtract();
        _btnArchive = new GlassButton { Text = "选择压缩包位置", Size = new Size(116, 24), Visible = false, Font = Theme.LabelFont };
        _btnArchive.Click += (_, _) => _onPickArchive();
        _btnScan = new GlassButton { Text = "全盘扫描", Size = new Size(84, 24), Visible = false, Font = Theme.LabelFont };
        _btnScan.Click += (_, _) => _onScan();
        actions.Controls.Add(linkDetails);
        actions.Controls.Add(linkLogs);
        actions.Controls.Add(linkSettings);
        actions.Controls.Add(_btnPick);
        actions.Controls.Add(_btnArchive);
        actions.Controls.Add(_btnScan);
        _btnCancelExtract = new GlassButton { Text = "取消解压", Size = new Size(84, 24), Visible = false, Font = Theme.LabelFont };
        _btnCancelExtract.Click += (_, _) => _onCancelExtract();
        actions.Controls.Add(_btnCancelExtract);
        _btnPrompts = new GlassButton { Text = "键位：自动", Size = new Size(96, 24), Font = Theme.LabelFont };
        _btnPrompts.Click += (_, _) => _onCyclePrompts();
        actions.Controls.Add(_btnPrompts);
        actions.Controls.Add(_btnExtract);
        _detailsLink = linkDetails;

        // 6. 详情展开区（默认收起）
        var detailsPanel = new Panel
        {
            Location = new Point(32, 420), Size = new Size(576, 96),
            BackColor = Color.Transparent, Visible = false,
        };
        var grid = new TableLayoutPanel
        {
            Location = new Point(0, 0), Size = new Size(576, 88),
            ColumnCount = 2, RowCount = 4, AutoSize = true, BackColor = Color.Transparent,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(grid, 0, "游戏本体", _game);
        AddRow(grid, 1, "设备", _device);
        AddRow(grid, 2, "上次同步", _lastRun);
        AddRow(grid, 3, "客户端", _clientVer);
        detailsPanel.Controls.Add(grid);
        _detailsPanel = detailsPanel;

        // 「更换激活码」：D-01——S2 被停用的用户必须能自救，而旧壳只在未注册时弹激活窗。
        // 走方案②：不做 S2 判断，**已注册就常显**（不依赖服务端字段、改动最小）。
        // 未注册时不出现这个入口，避免和原激活流程两个入口打架。
        var changeCode = new Button
        {
            Text = "更换激活码",
            Location = new Point(72, 60),
            Size = new Size(110, 26),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent,
            ForeColor = Theme.Muted,
            Font = new Font(Theme.UiFont.FontFamily, 9f),
            Visible = SafeRegistered(),
        };
        changeCode.FlatAppearance.BorderSize = 0;
        changeCode.Click += OnChangeCode;
        _btnChangeCode = changeCode;
        detailsPanel.Controls.Add(changeCode);

        // 7. 日志展开区（默认收起）
        var logCard = new GlassCard
        {
            Location = new Point(32, 420), Size = new Size(576, 180), Visible = false,
            Radius = 12, BorderOnly = true,
        };
        _log.Location = new Point(12, 10);
        _log.Size = new Size(552, 80);
        logCard.Controls.Add(_log);
        _logCard = logCard;

        var context = new Label
        {
            Text = "", AutoSize = true, Location = new Point(32, 414),
            Font = new Font(Theme.UiFont.FontFamily, 9f),
            ForeColor = Color.FromArgb(140, 152, 162, 175), BackColor = Color.Transparent,
        };
        _contextLine = context;

        var versionFoot = new Label
        {
            Text = "", AutoSize = true, Location = new Point(32, CompactHeight - 26),
            Font = new Font("Consolas", 8f), ForeColor = Color.FromArgb(120, 152, 162, 175),
            BackColor = Color.Transparent,
        };
        _versionFoot = versionFoot;

        Controls.AddRange(new Control[] { hero, stateLine, stateVer, hairline, _btnLaunch, actions, context,
            detailsPanel, logCard, progressText, progressBar, versionFoot });

        Resize += (_, _) =>
        {
            var w = ClientSize.Width;
            hero.Width = w;
            hairline.Width = w - 64;
            _btnLaunch.Width = w - 64;
            actions.Width = w - 64;
            detailsPanel.Width = w - 64;
            logCard.Width = w - 64;
            logCard.Height = Math.Max(80, ClientSize.Height - 420 - 44);
            _log.Size = new Size(logCard.Width - 24, logCard.Height - 20);
            progressBar.Width = Math.Max(200, w - 64);
            if (_progressText is not null) _progressText.Width = progressBar.Width;
            versionFoot.Location = new Point(32, ClientSize.Height - 26);
        };

        _progressBar = progressBar;
        _progressText = progressText;
        LoadLog();
        RefreshStatus(Shell.ReadLast(_root));
        RefreshProgress();

        var ticker = new System.Windows.Forms.Timer { Interval = 1000 };
        ticker.Tick += (_, _) => { RefreshProgress(); LoadLog(); UpdateLaunchButton(); };
        ticker.Start();

        // 调试/截图用：GTA6BOX_OPEN=details|log 直接展开对应区域
        var open = Environment.GetEnvironmentVariable("GTA6BOX_OPEN");
        if (string.Equals(open, "settings", StringComparison.OrdinalIgnoreCase))
            Load += (_, _) => OpenSettings();
        else if (string.Equals(open, "details", StringComparison.OrdinalIgnoreCase)) ToggleDetails();
        else if (string.Equals(open, "log", StringComparison.OrdinalIgnoreCase)) ToggleLog();
    }

    private const int CompactHeight = 494;

    /// <summary>收起时紧凑，展开时才变高——避免下半屏一片空白。</summary>
    private void FitHeight()
    {
        // 注意：窗体还没显示时子控件的 Visible 恒为 false，所以用自己的状态位
        var h = CompactHeight;
        if (_detailsOpen) h += 112;
        if (_logOpen) h += 200;
        if (ClientSize.Height != h) ClientSize = new Size(ClientSize.Width, h);
    }

    private bool _detailsOpen;
    private bool _logOpen;

    private void ToggleDetails()
    {
        if (_detailsPanel is null) return;
        _detailsOpen = !_detailsOpen;
        _detailsPanel.Visible = _detailsOpen;
        if (_detailsOpen && _logCard is not null)
        {
            _logOpen = false;
            _logCard.Visible = false;
        }
        FitHeight();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.Bg);   // 只有 hero 区有图，其余是实色
        DrawCaptionButtons(e.Graphics);
    }

    private LinkLabel LinkLabel(string text, Action onClick)
    {
        var link = new LinkLabel
        {
            Text = text, AutoSize = true, LinkColor = Theme.Muted, VisitedLinkColor = Theme.Muted,
            ActiveLinkColor = Theme.Text, Font = Theme.BodyFont, BackColor = Color.Transparent,
            LinkBehavior = LinkBehavior.HoverUnderline, Margin = new Padding(0, 4, 20, 0),
        };
        link.Click += (_, _) => onClick();
        return link;
    }

    private void ToggleLog()
    {
        if (_logCard is null) return;
        _logOpen = !_logOpen;
        _logCard.Visible = _logOpen;
        if (_logOpen)
        {
            _detailsOpen = false;
            if (_detailsPanel is not null) _detailsPanel.Visible = false;
            LoadLog();
        }
        FitHeight();
    }

    private static void AddRow(TableLayoutPanel grid, int row, string caption, Label value)
    {
        var label = new Label
        {
            Text = caption,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            AutoSize = true,
            Font = Theme.LabelFont,
            Anchor = AnchorStyles.Left,
        };
        value.Anchor = AnchorStyles.Left;
        value.ForeColor = Color.FromArgb(205, 212, 222);
        value.BackColor = Color.Transparent;
        if (caption is "版本" or "客户端" or "设备" or "上次同步") value.Font = Theme.MetaFont;
        // 路径很长，用正文字体看着更柔和
        if (caption is "游戏本体") value.Font = new Font(Theme.UiFont.FontFamily, 9.5f);
        grid.Controls.Add(label, 0, row);
        grid.Controls.Add(value, 1, row);
    }

    private static Button MakeButton(string text, Action onClick)
    {
        var button = new Button { Text = text, AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
        button.Click += (_, _) => onClick();
        return button;
    }

    public void RefreshStatus(RunRecord? record)
    {
        var paths = new AppPaths(_root);
        var cfg = AppConfig.Load(_root);
        var loc = GameLocator.Locate(cfg.GameDir, null, cfg.ArchiveDir);

        _version.Text = (paths.ReadCurrent() ?? "(未安装)") +
                        (paths.ReadPrev() is { } prev ? "   上一版 " + prev : "");
        var curPayload = paths.ReadCurrent();
        // 状态机：排队 / 失败 / 下载中 / 就绪，四种来源明确，不再靠文案判断
        if (record?.Status == "queued") SetStatus(StatusKind.Queued, "排队中", null);
        else if (record?.Status is "error" or "failed") SetStatus(StatusKind.Failed, "更新失败，可重试", null);
        else if (curPayload is null) SetStatus(StatusKind.Downloading, "正在下载运行环境", null);
        else SetStatus(StatusKind.Ready, "运行环境已就绪", curPayload);
        if (_versionFoot is not null)
        {
            // 只显示一个版本号：运行环境版本（和后台「版本」列一致）
            var effVer = new GTA6Box.Core.AppPaths(_root).ReadCurrent() ?? UpdateClient.ClientVersion;
            _versionFoot.Text = "GTA6Box " + effVer;
        }
        if (_contextLine is not null)
        {
            _contextLine.Text = record is null
                ? "还没有检查过更新"
                : "上次检查 " + (record.At.Length > 16 ? record.At[11..16] : record.At) + " · " + Describe(record);
        }
        _game.Text = loc.Status switch
        {
            GameStatus.Found => loc.GameDir ?? "",
            GameStatus.NeedsExtract => "检测到压缩包（" + loc.PartCount + " 卷）· 点「解压游戏本体」",
            _ => "没找到，请点「选游戏目录」",
        };
        // 下载器阶段：运行环境还没下来之前，只显示进度，不给任何游戏按钮
        var ready = paths.ReadCurrent() is not null;
        // 只有「运行环境就绪 + 找到游戏 + 没在解压」才显示启动按钮，其余显示状态提示
        var extracting = _extractingFlag;
        var canLaunch = ready && loc.Status == GameStatus.Found && !extracting;
        if (_btnLaunch is not null)
        {
            _btnLaunch.Visible = canLaunch;
            _btnLaunch.Enabled = canLaunch;
        }
        if (_contextLine is not null && !canLaunch)
        {
            if (!ready) _contextLine.Text = "正在下载运行环境，下载完成后会自动提示…";
            else if (extracting) _contextLine.Text = "正在解压游戏本体，完成后会自动提示…";
            else if (loc.Status == GameStatus.NeedsExtract) _contextLine.Text = "检测到压缩包：点「解压游戏本体」开始解压";
            else _contextLine.Text = "还没找到游戏本体：点「选择压缩包位置」或「全盘扫描」";
        }

        _btnExtract.Visible = ready && loc.Status == GameStatus.NeedsExtract;
        if (_btnArchive is not null) _btnArchive.Visible = ready && loc.Status != GameStatus.Found;
        if (_btnScan is not null) _btnScan.Visible = ready && loc.Status != GameStatus.Found;
        if (_btnPick is not null) _btnPick.Visible = ready && loc.Status != GameStatus.Found;
        var id = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
        _device.Text = id.Registered ? id.DeviceId + "  " + id.Fingerprint[..Math.Min(8, id.Fingerprint.Length)] : "(未注册)";
        _clientVer.Text = new GTA6Box.Core.AppPaths(_root).ReadCurrent() ?? UpdateClient.ClientVersion;
        _lastRun.Text = record is null
            ? "还没同步过"
            : record.At.Length > 19 ? record.At[..19].Replace('T', ' ') + "  " + Describe(record) : Describe(record);
    }

    private static string Describe(RunRecord record) => record.Status switch
    {
        "updated" => "已更新到 " + record.To,
        "up-to-date" => "已是最新 " + record.To,
        "queued" => "排队中，服务端建议 " + record.RetryAfter + " 秒后重试",
        "game-running" => "游戏运行中，暂停同步",
        "failed" => "失败：" + record.Error,
        "error" => "异常：" + record.Error,
        _ => record.Status,
    };

    /// <summary>状态行唯一写入口：文本 + 版本 + 颜色都由状态决定。</summary>
    private void SetStatus(StatusKind kind, string text, string? version)
    {
        _statusKind = kind;
        if (_stateLine is null) return;
        _stateLine.Text = text;
        _stateLine.Invalidate();
        if (_stateVer is null) return;
        _stateVer.Text = version ?? "";
        _stateVer.Location = new Point(32 + _stateLine.PreferredWidth + 10, 233);
    }

    /// <summary>外部临时改状态行（全盘扫描进度）。传 null 恢复正常显示。</summary>
    /// <summary>解压中：显示「取消解压」，隐藏其它入口。</summary>
    /// <summary>更新页面上「键位」按钮的文字。</summary>
    public void SetPromptMode(string text)
    {
        if (_btnPrompts is not null) _btnPrompts.Text = "键位：" + text;
    }

    public void SetExtracting(bool extracting)
    {
        _extractingFlag = extracting;
        if (_btnCancelExtract is not null) _btnCancelExtract.Visible = extracting;
        if (_btnExtract is not null) _btnExtract.Visible = !extracting && _btnExtract.Visible;
    }
    private Button? _btnChangeCode;

    /// <summary>本机是否已注册（读 device.json）。换码入口只在已注册时出现。</summary>
    private bool SafeRegistered()
    {
        try
        {
            var paths = new AppPaths(_root);
            return DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json")).Registered;
        }
        catch { return false; }
    }

    /// <summary>
    /// D-01：更换激活码。复用已有的激活窗（换码模式，走 /api/rebind），不新建窗口、不新起接口。
    /// 换完不重启即恢复：我的页设备行 + 这条入口自身 + 底轨三处一起刷新；
    /// 旧码在服务端已停用、绑定清空，这里不做任何"复活"动作。
    /// </summary>
    private void OnChangeCode(object? sender, EventArgs e)
    {
        var paths = new AppPaths(_root);
        var id = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
        if (!id.Registered) return;   // 未注册走原激活流程，这里不掺和

        using var dlg = new ActivationForm(_root, id, null, rebind: true);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var again = DeviceIdentity.Load(Path.Combine(paths.DataDir, "device.json"));
        _device.Text = again.Registered
            ? again.DeviceId + "  " + again.Fingerprint[..Math.Min(8, again.Fingerprint.Length)]
            : "(未注册)";
        if (_btnChangeCode is not null)
            _btnChangeCode.Text = string.IsNullOrEmpty(dlg.MaskedCode) ? "已更换激活码" : "已更换 · " + dlg.MaskedCode;
        SetTransientStatus("激活码已更换 · 已恢复可用");
    }

    public void SetTransientStatus(string? text)    {
        if (_stateLine is null || _stateVer is null) return;
        if (text is null) { RefreshStatus(Shell.ReadLast(_root)); return; }
        _stateLine.Text = text;
        _stateVer.Text = "";
        _stateLine.Invalidate();
    }

    /// <summary>读 data/progress.json，显示实时下载进度；15 秒没更新就当没在跑。</summary>
    private void RefreshProgress()
    {
        if (_progressBar is null || _progressText is null) return;
        try
        {
            var file = Path.Combine(_root, "data", "progress.json");
            if (!File.Exists(file))
            {
                EndProgress();
                return;
            }
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            var at = root.GetProperty("at").GetInt64();
            var age = DateTimeOffset.Now.ToUnixTimeMilliseconds() - at;
            if (age > 15000)
            {
                // 过期就直接删掉，避免下次刷新又看到上一次的旧进度
                try { File.Delete(file); } catch { }
                EndProgress();
                return;
            }
            var pct = root.GetProperty("percent").GetInt32();
            var phase = root.TryGetProperty("phase", out var ph) ? ph.GetString() : "";
            var name = root.TryGetProperty("file", out var f) ? f.GetString() : "";
            var total = root.TryGetProperty("total", out var t) ? t.GetInt64() : 0;
            _progressBar.Visible = true;
            _progressText!.Visible = true;
            // 正在更新时，状态行不能还显示上一次的「排队中，N 秒后重试」
            _progressActive = true;
            // 状态机驱动：只有「空闲/排队/下载中」才允许被更新进度接管
            if (_statusKind is StatusKind.Idle or StatusKind.Queued or StatusKind.Downloading)
                SetStatus(StatusKind.Updating, "正在更新运行环境", null);
            _progressBar.Value = Math.Clamp(pct, 0, 100);
            var label = phase switch
            {
                "verify" => "校验中 ",
                "extract" => "解压中 ",
                "extract_verify" => "解压后校验中 ",
                _ => "下载中 ",
            };
            _progressText!.Text = label + pct + "%"
                                  + (string.IsNullOrEmpty(name) ? "" : " · " + Path.GetFileName(name))
                                  + (total > 0 && phase != "extract" && phase != "extract_verify"
                                      ? " · " + (total / 1048576.0).ToString("F1") + " MB"
                                      : "");
            _progressText.Width = _progressBar.Width;
        }
        catch (Exception ex) { try { Shell.Log(_root, "读取进度失败: " + ex.Message); } catch { } }
    }

    private void EndProgress()
    {
        // 结束时删掉进度文件：否则它还新鲜 15 秒，下一轮刷新会把状态行重新改回「正在更新」
        try { File.Delete(Path.Combine(_root, "data", "progress.json")); } catch { }
        if (_progressBar is not null) _progressBar.Visible = false;
        if (_progressText is not null) { _progressText.Visible = false; _progressText.Text = ""; }
        if (_progressActive)
        {
            _progressActive = false;
            // 延迟到消息循环之后刷新，避免在进度刷新栈内重入
            try { BeginInvoke(new Action(() => { try { RefreshStatus(Shell.ReadLast(_root)); } catch { } })); }
            catch { try { RefreshStatus(Shell.ReadLast(_root)); } catch { } }
        }
        if (_stateLine is not null) _stateLine.Invalidate();
    }

    /// <summary>读日志文件并交给自绘面板；用户翻到上面时不强行跳回底部。</summary>
    private void LoadLog()
    {
        try
        {
            var file = Path.Combine(_root, "logs", "app.log");
            if (!_log.IsHandleCreated || !_log.Visible) return;
            if (!File.Exists(file)) { _log.SetLines(new[] { "（暂无日志）" }); return; }
            var lines = File.ReadAllLines(file);
            var tail = lines.Length > 400 ? lines[^400..] : lines;
            var text = string.Join("\n", tail);
            if (text == _lastLogText) return;
            _lastLogText = text;
            _log.SetLines(tail);
        }
        catch (Exception ex) { _log.SetLines(new[] { ex.Message }); }
    }

    private void ScrollLog(int lines) => _log.ScrollLines(lines);

    /// <summary>游戏在跑时主按钮变成"停止游戏"。</summary>
    private void UpdateLaunchButton()
    {
        if (_btnLaunch is null) return;
        var running = GameLauncher.IsRunning();
        if (running == _showingStop) return;
        _showingStop = running;
        _btnLaunch.Text = running ? "■   停止游戏" : "▶   启动游戏";
        _btnLaunch.Danger = running;
        _btnLaunch.Invalidate();
    }

    private bool _showingStop;

    private string _lastLogText = "";

    private void PickGameDir()
    {
        using var dialog = new FolderBrowserDialog { Description = "选择游戏本体目录（含 game_scarlett_master.exe）" };
        if (dialog.ShowDialog() != DialogResult.OK) return;
        var cfg = AppConfig.Load(_root);
        cfg.GameDir = dialog.SelectedPath;
        cfg.Save(_root);
        RefreshStatus(Shell.ReadLast(_root));
    }

    private void OpenLogs()
    {
        var dir = Path.Combine(_root, "logs");
        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
    }

    private void RequestUninstall()
    {
        var first = MessageBox.Show(
            "要卸载 GTA6Box 吗？\n\n会移除：开机自启、桌面快捷方式、程序本身。",
            "卸载 GTA6Box", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (first != DialogResult.Yes) return;

        var second = MessageBox.Show(
            "确认卸载？卸载后要重新下载安装包才能恢复。",
            "再确认一次", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (second != DialogResult.Yes) return;

        _onUninstall();
    }

    private void OpenSettings()
    {
        var cfg = AppConfig.Load(_root);
        using var dialog = new SettingsDialog(cfg, Shell.IsAutostartInstalled());
        if (dialog.ShowDialog() != DialogResult.OK) return;
        if (dialog.UninstallRequested) { RequestUninstall(); return; }
        cfg.Server = dialog.ServerUrl;
        cfg.LaunchScript = dialog.LaunchScript;
        cfg.Save(_root);
        if (dialog.Autostart) Shell.InstallAutostart(_root); else Shell.UninstallAutostart();
        RefreshStatus(Shell.ReadLast(_root));
    }
}

public sealed class SettingsDialog : GlassForm
{
    private readonly TextBox _server = new();
    private readonly TextBox _script = new();
    private readonly GlassCheck _autostart = new();

    public string ServerUrl => _server.Text.Trim();
    public string LaunchScript => _script.Text.Trim();
    public bool Autostart => _autostart.Checked;
    public bool UninstallRequested { get; private set; }

    public SettingsDialog(AppConfig cfg, bool autostart)
    {
        SolidBackdrop = true;
        Text = "设置";
        ClientSize = new Size(468, 300);
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;

        var title = new Label
        {
            Text = "设置", Font = new Font(Theme.UiFont.FontFamily, 15f, FontStyle.Bold),
            ForeColor = Theme.Text, BackColor = Color.Transparent, AutoSize = true,
            Location = new Point(28, 22),
        };

        var serverField = Field("服务端地址", cfg.Server, _server, 28, 74, 412);
        var scriptField = Field("启动脚本（payload 内相对路径）", cfg.LaunchScript, _script, 28, 150, 412);

        _autostart.Text = "开机自动在后台运行";
        _autostart.Checked = autostart;
        _autostart.Size = new Size(180, 22);
        _autostart.Location = new Point(26, 222);

        // 卸载：放在这里，避免在托盘右键里误点
        var uninstall = new LinkLabel
        {
            Text = "卸载 GTA6Box", AutoSize = true, Location = new Point(30, 262),
            Font = Theme.LabelFont, LinkColor = Color.FromArgb(196, 92, 92),
            ActiveLinkColor = Color.FromArgb(230, 120, 120), VisitedLinkColor = Color.FromArgb(196, 92, 92),
            BackColor = Color.Transparent,
        };
        uninstall.Click += (_, _) => { UninstallRequested = true; DialogResult = DialogResult.OK; };

        var save = new GlassButton
        {
            Text = "保存", Primary = true, Big = true, Location = new Point(252, 258),
            Size = new Size(92, 34), Font = new Font(Theme.UiFont.FontFamily, 10f, FontStyle.Bold),
        };
        save.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };

        var cancel = new GlassButton
        {
            Text = "取消", Location = new Point(352, 258), Size = new Size(88, 34),
            Font = Theme.BodyFont,
        };
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        Controls.AddRange(new Control[] { title, serverField, scriptField, _autostart, uninstall, save, cancel });

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            else if (e.KeyCode == Keys.Enter) { DialogResult = DialogResult.OK; Close(); }
        };
    }

    /// <summary>带标签和发丝边框的输入块，文本框本身无边框。</summary>
    private static Panel Field(string label, string value, TextBox box, int x, int y, int width)
    {
        var wrap = new Panel { Location = new Point(x, y), Size = new Size(width, 64), BackColor = Color.Transparent };
        var cap = new Label
        {
            Text = label, AutoSize = true, Location = new Point(0, 0),
            Font = Theme.LabelFont, ForeColor = Theme.Muted, BackColor = Color.Transparent,
        };
        var frame = new FieldFrame
        {
            Location = new Point(0, 24), Size = new Size(width, 36),
            BackColor = Color.FromArgb(17, 21, 27),
        };
        box.Text = value;
        box.BorderStyle = BorderStyle.None;
        box.BackColor = Color.FromArgb(17, 21, 27);
        box.ForeColor = Theme.Text;
        box.Font = Theme.BodyFont;
        box.Dock = DockStyle.Fill;
        frame.Controls.Add(box);
        wrap.Controls.Add(cap);
        wrap.Controls.Add(frame);
        return wrap;
    }
}
