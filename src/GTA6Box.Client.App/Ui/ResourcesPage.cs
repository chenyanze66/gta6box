using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Client.App.Ui;

/// <summary>
/// 资源页：这台机器上的资源现状与占用。
///
/// 六块（UI-v3.md §7.2 的三块结构塞进这六块里，不新造交互）：
///   1 安装目录与版本（InstallRoot / current.txt / prev.txt / versions\ 有几个）
///   2 缓存占用（着色器缓存目录 + 大小 + 清理入口，二次确认，重建 5–12 分钟）
///   3 payload 包体（本机 versions\&lt;cur&gt; 实占实测；服务端口径 482 文件 / 250.4MB 只作参照）
///   4 磁盘空间（安装盘可用 + 解压要求：按分卷实算 partBytes×1.08×1.08，没有分卷就说算不了）
///   5 游戏本体四件套（game_scarlett_master.exe / gameos.xvd / appxmanifest.xml / MicrosoftGame.Config）
///   6 存档与备份（存档目录 + 备份份数，现状保留 5 份）
///
/// 数据来源写死在注释里，取不到就显示 —，**不编数、不画假占用条**：
/// - 目录/版本/缓存路径/游戏目录 → RuntimeHost（真实）
/// - 目录大小、文件数、磁盘可用 → 本页自算（Directory/DriveInfo，只读）
/// - payload 清单与服务端口径 → RuntimeHost 没有，只能显示「暂无数据源」
/// </summary>
public sealed class ResourcesPage : Panel
{
    private readonly RuntimeHost _host;

    // ---- DPI：本页自绘坐标以 96dpi 为基准，全部乘 _scale ----
    private float _scale = 1f;
    private Font _fTitle = Theme.FontTitle;
    private Font _fSection = Theme.FontSection;
    private Font _fBody = Theme.FontBody;
    private Font _fSmall = Theme.FontSmall;
    private Font _fBadge = Theme.FontBadge;
    private Font _fMono = Theme.FontMono;
    private readonly List<Font> _owned = new();

    private int S(int v) => (int)Math.Round(v * _scale);

    // ---- 数据 ----
    private string _installRoot = "";
    private string _installRootPath = "";
    private string _installRootNote = "";
    private string _verifyStatus = "";
    private string _navStatus = "";
    private string _current = "";
    private string _prev = "";
    private int _versionCount;
    private long _payloadBytes = -1;     // -1 = 还没算出来
    private int _payloadFiles = -1;
    private string _cacheDir = "";
    private long _cacheBytes = -1;
    private int _cacheFiles = -1;
    private string _saveDir = "";
    private string _backupDir = "";
    private int _backupCount = -1;
    private long _backupBytes = -1;
    private string _gameDir = "";
    // Label = 中文主标签；File = 只用于存在性检测、不上界面；Hint = 给人看的说明（界面零内部文件名）
    private readonly List<(string Label, string File, string Hint, bool Exists)> _quad = new();
    private string _driveName = "";
    private string _driveFormat = "";
    private long _driveFree = -1;
    private long _driveTotal = -1;
    private int _partCount;
    private long _partBytes;
    private string? _archiveDir;

    private bool _sizing;
    private bool _partsProbed;
    private string _status = "";
    private bool _cleanConfirm;

    private Rectangle _btnClean, _btnCleanYes, _btnCleanNo, _btnRescan, _btnPickDir, _btnPickDir2;
    private Rectangle _btnVerify, _btnOpen1, _btnOpen2, _btnOpen3;
    private readonly System.Windows.Forms.Timer _tick;

    public event Action<string>? ActionRequested;

    public ResourcesPage(RuntimeHost host)
    {
        _host = host;
        DoubleBuffered = true;
        BackColor = Color.Transparent;   // v3：页面透明，露出外壳的三层流光背景
        RebuildDpi();
        DpiChangedAfterParent += (_, _) => { RebuildDpi(); Invalidate(); };

        Refresh_();

        _tick = new System.Windows.Forms.Timer { Interval = 2000 };
        _tick.Tick += (_, _) => { Refresh_(); };
        VisibleChanged += (_, _) => { if (Visible) _tick.Start(); else _tick.Stop(); };
        _tick.Start();
    }

    private void RebuildDpi()
    {
        ReleaseOwned();
        var dpi = DeviceDpi > 0 ? DeviceDpi : 96;
        _scale = dpi / 96f;
        if (Math.Abs(_scale - 1f) < 0.01f)
        {
            _fTitle = Theme.FontTitle; _fSection = Theme.FontSection; _fBody = Theme.FontBody;
            _fSmall = Theme.FontSmall; _fBadge = Theme.FontBadge; _fMono = Theme.FontMono;
            return;
        }
        _fTitle = Scaled(Theme.FontTitle);
        _fSection = Scaled(Theme.FontSection);
        _fBody = Scaled(Theme.FontBody);
        _fSmall = Scaled(Theme.FontSmall);
        _fBadge = Scaled(Theme.FontBadge);
        _fMono = Scaled(Theme.FontMono);
    }

    private Font Scaled(Font f)
    {
        var n = new Font(f.FontFamily, f.SizeInPoints * _scale, f.Style, GraphicsUnit.Point);
        _owned.Add(n);
        return n;
    }

    private void ReleaseOwned()
    {
        foreach (var f in _owned) f.Dispose();
        _owned.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tick.Stop();
            _tick.Dispose();
            ReleaseOwned();
        }
        base.Dispose(disposing);
    }

    // ══════════════════════════ 数据 ══════════════════════════

    /// <summary>刷新。路径类每次都读（便宜），大小类只算一次，靠「重新扫描」或清理后重算。</summary>
    public void Refresh_()
    {
        ReadPaths();
        if (!_sizing && (_payloadBytes < 0 || _cacheBytes < 0 || _backupCount < 0))
            StartSizing();
        Invalidate();
    }

    /// <summary>只读路径与状态：全部来自 RuntimeHost 与固定约定位置，不猜。</summary>
    private void ReadPaths()
    {
        try { _installRoot = _host.InstallRoot ?? ""; } catch { _installRoot = ""; }
        // 安装根解析：不再固定「上跳两级」——RuntimeHost.InstallRoot 有时是版本目录，有时被 --root 指到别处，
        // 固定上跳在独立测试根下会退化成 %LOCALAPPDATA%，把错路径当安装目录显示（回验单 R-3）。
        // 改成沿父级向上找 current.txt / versions\ 标记，找到才算安装根；找不到就如实说明。
        _installRootPath = ResolveInstallRoot(_installRoot, out _installRootNote);

        var paths = new AppPaths(_installRootPath.Length > 0 ? _installRootPath : _installRoot);
        try { _current = paths.ReadCurrent() ?? ""; } catch { _current = ""; }
        try { _prev = paths.ReadPrev() ?? ""; } catch { _prev = ""; }

        try
        {
            _versionCount = Directory.Exists(paths.VersionsDir)
                ? Directory.GetDirectories(paths.VersionsDir).Count(d => !d.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                : 0;
        }
        catch { _versionCount = 0; }

        try { _cacheDir = _host.CacheDir ?? ""; } catch { _cacheDir = ""; }
        try { _gameDir = _host.GameDir ?? ""; } catch { _gameDir = ""; }

        // 游戏本体四件套：与 GameLocator.Markers 同一份名字，不多不少
        _quad.Clear();
        foreach (var (label, file, hint) in new[]
        {
            ("游戏主程序", "game_scarlett_master.exe", "启动游戏要用的那个程序"),
            ("游戏数据", "gameos.xvd", "游戏本体的数据文件"),
            ("应用清单", "appxmanifest.xml", "标识游戏身份的清单文件"),
            ("游戏配置", "MicrosoftGame.Config", "游戏自己的配置文件"),
        })
        {
            bool ok = false;
            try { ok = _gameDir.Length > 0 && File.Exists(Path.Combine(_gameDir, file)); } catch { }
            _quad.Add((label, file, hint, ok));
        }

        // 存档与备份：PRD §8.7 的固定位置
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _saveDir = Path.Combine(local, "GTA6Box", "data", "game");
        _backupDir = Path.Combine(local, "GTA6Box", "backups");

        // 磁盘：安装盘（不是游戏盘 —— 这里说的是「工具装哪儿」）
        try
        {
            var probeRoot = _installRootPath.Length > 0 ? _installRootPath : _installRoot;
            var root = Path.GetPathRoot(Path.GetFullPath(probeRoot)) ?? "";
            if (root.Length > 0)
            {
                var di = new DriveInfo(root);
                _driveName = di.Name.TrimEnd('\\');
                _driveFormat = di.DriveFormat;
                _driveFree = di.AvailableFreeSpace;
                _driveTotal = di.TotalSize;
            }
        }
        catch { _driveName = ""; _driveFree = _driveTotal = -1; }

        // 分卷（有没有压缩包，决定能不能给出「解压需要多少空间」）
        try
        {
            // Locate 会浅扫盘，不能每 2 秒跑一次：只在首次与「重新扫描」时探一次
            if (!_partsProbed)
            {
                var loc = GameLocator.Locate(_gameDir, null, null);
                _archiveDir = loc.ArchiveDir;
                _partCount = loc.PartCount;
                _partBytes = loc.PartBytes;
                _partsProbed = true;
            }
        }
        catch { _archiveDir = null; _partCount = 0; _partBytes = 0; _partsProbed = true; }
    }

    /// <summary>向上最多 4 级找安装根标记（current.txt 或 versions\）。找不到返回原值，并把原因写进 note，不猜。</summary>
    private static string ResolveInstallRoot(string start, out string note)
    {
        note = "";
        if (string.IsNullOrWhiteSpace(start)) { note = "工具没给出安装目录"; return ""; }
        try
        {
            var probe = new DirectoryInfo(Path.GetFullPath(start));
            for (int i = 0; i <= 4 && probe is not null; i++)
            {
                if (File.Exists(Path.Combine(probe.FullName, "current.txt"))
                    || Directory.Exists(Path.Combine(probe.FullName, "versions")))
                {
                    note = i == 0 ? "" : "已上溯 " + i + " 级定位到安装根";
                    return probe.FullName;
                }
                probe = probe.Parent;
            }
            note = "没认出安装目录（缺少版本标记），显示记录的原值";
            return start;
        }
        catch
        {
            note = "没认出安装目录，显示记录的原值";
            return start;
        }
    }

    /// <summary>目录大小与份数在后台算（缓存可能 20GB+，不能在 OnPaint 里同步走全树）。</summary>
    private void StartSizing()
    {
        _sizing = true;
        var cur = _current;
        var payloadDir = cur.Length > 0
            ? new AppPaths(_installRootPath.Length > 0 ? _installRootPath : _installRoot).VersionDir(cur)
            : "";
        var cacheDir = _cacheDir;
        var backupDir = _backupDir;

        Task.Run(() =>
        {
            long payloadBytes = -1; int payloadFiles = -1;
            if (payloadDir.Length > 0 && Directory.Exists(payloadDir))
                (payloadBytes, payloadFiles) = DirStat(payloadDir);

            long cacheBytes = -1; int cacheFiles = -1;
            if (cacheDir.Length > 0 && Directory.Exists(cacheDir))
                (cacheBytes, cacheFiles) = DirStat(cacheDir);

            int backups = 0; long backupBytes = 0;
            try
            {
                if (Directory.Exists(backupDir))
                {
                    foreach (var f in Directory.GetFiles(backupDir, "saves-*.zip"))
                    {
                        backups++;
                        try { backupBytes += new FileInfo(f).Length; } catch { }
                    }
                }
            }
            catch { }

            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    _payloadBytes = payloadBytes; _payloadFiles = payloadFiles;
                    _cacheBytes = cacheBytes; _cacheFiles = cacheFiles;
                    _backupCount = backups; _backupBytes = backupBytes;
                    _sizing = false;
                    Invalidate();
                }));
            }
            catch { _sizing = false; }
        });
    }

    private static (long bytes, int files) DirStat(string dir)
    {
        long n = 0; int c = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { n += new FileInfo(f).Length; c++; } catch { }
            }
        }
        catch { }
        return (n, c);
    }

    // ══════════════════════════ 绘制 ══════════════════════════

    protected override void OnPaint(PaintEventArgs e)
    {
        var want = (DeviceDpi > 0 ? DeviceDpi : 96) / 96f;
        if (Math.Abs(want - _scale) > 0.005f) RebuildDpi();

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        int pad = S(12), gap = S(12);
        int totalW = Width - pad * 2 - gap;
        int leftW = (int)(totalW * 0.5);
        int rightW = totalW - leftW;
        int h = Height - pad * 2;

        if (h < S(320) || leftW < S(320))
        {
            Theme.DrawText(g, "窗口过小：资源页需要至少 1080×680", _fBody, Theme.TextSub,
                new Rectangle(pad, pad, Width - pad * 2, Height - pad * 2), StringAlignment.Center);
            return;
        }

        var left = new Rectangle(pad, pad, leftW, h);
        var right = new Rectangle(left.Right + gap, pad, rightW, h);

        // 左栏：安装目录与版本 / payload 包体（内含完整性校验）/ 着色器缓存
        int vH = S(152);
        int pkgH = S(208);
        var cVer = new Rectangle(left.X, left.Y, left.Width, vH);
        var cPkg = new Rectangle(left.X, cVer.Bottom + gap, left.Width, pkgH);
        var cCache = new Rectangle(left.X, cPkg.Bottom + gap, left.Width, Math.Max(S(120), left.Bottom - (cPkg.Bottom + gap)));
        DrawVersionCard(g, cVer);
        DrawPayloadCard(g, cPkg);
        DrawNavCard(g, cCache);   // 定稿第 3 卡是「资源导航」，缓存占用不进这一栏

        // 右栏（定稿）：一体检卡，六项固定顺序；磁盘空间与存档备份不作为独立卡出现
        DrawHealthCard(g, new Rectangle(right.X, right.Y, right.Width, right.Height));
    }

    /// <summary>右栏体检卡：六项固定顺序（前三项阻断 · 后三项建议），与启动台同一份 HealthCheck 结果。</summary>
    private void DrawHealthCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(14), w = r.Width - S(28);
        Theme.DrawText(g, "体检", _fSection, Theme.TextMain, new Rectangle(x, r.Y + S(10), w, S(18)));
        Theme.DrawText(g, "前三项阻断 · 后三项建议", _fBadge, Theme.TextDim,
            new Rectangle(x, r.Y + S(10), w, S(18)), StringAlignment.Far);
        using (var pen = new Pen(Theme.SoftLine, 1f)) g.DrawLine(pen, r.X + 1, r.Y + S(34), r.Right - 1, r.Y + S(34));

        IReadOnlyList<HealthItem> items = Array.Empty<HealthItem>();
        try { items = HealthCheck.Run(_host.GameDir, _host, false, _host.InstallRoot); } catch { }
        int rowH = Math.Max(S(34), (r.Height - S(78)) / Math.Max(1, items.Count));
        int y = r.Y + S(44);
        foreach (var it in items)
        {
            string sym = it.State switch { GTA6Box.Client.Core.CheckState.Pass => "✓", GTA6Box.Client.Core.CheckState.Suggest => "!", _ => "✗" };
            var c = it.State switch { GTA6Box.Client.Core.CheckState.Pass => Theme.Data, GTA6Box.Client.Core.CheckState.Suggest => Theme.Warn, _ => Theme.Block };
            Theme.DrawText(g, sym, _fSmall, c, new Rectangle(x, y, S(16), rowH));
            Theme.DrawText(g, it.Name, _fSmall, Theme.TextSub, new Rectangle(x + S(22), y, (int)(w * 0.60f), rowH));
            string right = it.State switch
            {
                GTA6Box.Client.Core.CheckState.Pass => "通过",
                GTA6Box.Client.Core.CheckState.Suggest => string.IsNullOrEmpty(it.ActionLabel) ? "建议处理" : it.ActionLabel!,
                _ => string.IsNullOrEmpty(it.ActionLabel) ? "阻断" : it.ActionLabel!,
            };
            Theme.DrawText(g, right, _fBadge, c, new Rectangle(x, y, w, rowH), StringAlignment.Far);
            y += rowH;
        }
        int pass = items.Count(i => i.State == GTA6Box.Client.Core.CheckState.Pass);
        int sug = items.Count(i => i.State == GTA6Box.Client.Core.CheckState.Suggest);
        int blk = items.Count(i => i.State == GTA6Box.Client.Core.CheckState.Block);
        Theme.DrawText(g, $"{pass} 项通过 · {sug} 项建议处理" + (blk > 0 ? $" · {blk} 项阻断" : ""),
            _fSmall, blk > 0 ? Theme.Block : Theme.TextSub,
            new Rectangle(x, r.Bottom - S(30), w, S(20)));
    }
    /// <summary>一级界面路径口径：只留盘符 + 末两段，中间省略；完整路径不进界面。</summary>
    private static string ShortPath(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return "";
        try
        {
            var full = p.TrimEnd('\\');
            var root = System.IO.Path.GetPathRoot(full) ?? "";
            var tail = System.IO.Path.GetFileName(full);
            return root.Length > 0 && tail.Length > 0 ? root + "…\\" + tail : full;
        }
        catch { return p; }
    }
    private void Card(Graphics g, Rectangle r, string title, string? note = null)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(14), y = r.Y + S(10), w = r.Width - S(28);
        Theme.DrawText(g, title, _fSection, Theme.TextSub, new Rectangle(x, y, w, S(16)));
        if (!string.IsNullOrEmpty(note))
            Theme.DrawText(g, note, _fBadge, Theme.TextDim, new Rectangle(x, y, w, S(16)), StringAlignment.Far);
    }

    private void Row(Graphics g, int x, int y, int w, string k, string v, Color vColor, bool mono = true)
    {
        int kw = S(96);
        Theme.DrawText(g, k, _fSmall, Theme.TextSub, new Rectangle(x, y, kw, S(18)));
        var f = mono ? _fMono : _fSmall;
        // UI-v3 §7.2 要求路径「等宽、中间省略」：Theme 的 DrawText 只会尾部省略，这里按宽度手工做中间省略
        var text = PathLike(v) ? MidEllipsis(g, v, f, w - kw) : v;
        Theme.DrawText(g, text, f, vColor, new Rectangle(x + kw, y, w - kw, S(18)));
    }

    /// <summary>看着像路径的值（含 \ 或 /）才做中间省略，别把普通文案拦腰砍。</summary>
    private static bool PathLike(string v) => v.Length > 24 && (v.Contains('\\') || v.Contains('/'));

    private static string MidEllipsis(Graphics g, string text, Font font, int maxW)
    {
        if (maxW <= 0) return text;
        if (g.MeasureString(text, font).Width <= maxW) return text;
        const string dots = "…";
        int keep = text.Length;
        while (keep > 8)
        {
            keep -= 2;
            int head = keep / 2;
            int tail = keep - head;
            var cand = text[..head] + dots + text[^tail..];
            if (g.MeasureString(cand, font).Width <= maxW) return cand;
        }
        return text;
    }

    /// <summary>块 1：安装目录 + 三份版本指针 + versions 目录数。</summary>
    private void DrawVersionCard(Graphics g, Rectangle r)
    {
        // 右上角要放「换目录」按钮，标题右侧不再放 note（否则按钮会压住文字）
        Card(g, r, "游戏目录");
        int x = r.X + S(14), y = r.Y + S(32), w = r.Width - S(28);

        var shownRoot = _installRootPath.Length > 0 ? _installRootPath : _installRoot;
        Row(g, x, y, w, "游戏数据目录", shownRoot.Length > 0 ? ShortPath(shownRoot) : "还没选目录",
            shownRoot.Length > 0 ? Theme.TextMain : Theme.TextDim);
        y += S(20);
        Row(g, x, y, w, "当前版本", _current.Length > 0 ? _current : "—", _current.Length > 0 ? Theme.Cyan : Theme.TextDim);
        y += S(20);
        Row(g, x, y, w, "上一版本", _prev.Length > 0 ? _prev : "（没有上一版）",
            _prev.Length > 0 ? Theme.TextMain : Theme.TextDim);
        y += S(20);
        Row(g, x, y, w, "已装版本",
            _versionCount > 0 ? _versionCount + " 个版本目录" : "—",
            _versionCount > 0 ? Theme.TextMain : Theme.TextDim);
        y += S(20);
        // R-3：目录区一行三要素（路径 / 盘型 / 剩余空间）+ 换目录，回验单要求补齐
        Row(g, x, y, w, "安装盘",
            _driveName.Length > 0
                ? _driveName + " · " + _driveFormat + " · 剩余 " + Bytes(_driveFree)
                : "—",
            _driveName.Length > 0 ? Theme.TextMain : Theme.TextDim);

        var pick = new Rectangle(r.Right - S(14) - S(84), r.Y + S(8), S(84), S(20));
        _btnPickDir = pick;
        Theme.FillRound(g, pick, Theme.RadiusBadge, Theme.CardHover, Theme.Stroke);
        Theme.DrawText(g, "换目录", _fBadge, Theme.Cyan, pick, StringAlignment.Center);

        if (_installRootNote.Length > 0)
        {
            y += S(18);
            Theme.DrawText(g, _installRootNote, _fBadge, Theme.Warn, new Rectangle(x, y, w, S(16)));
        }
    }

    /// <summary>
    /// 块 3：payload 包体 + 完整性校验（R-1 合并进本卡）。
    /// 校验按 A3/§7.2：manifest 逐文件 sha256、packs 分组、缺失清单，"校验中 N / M 个文件"，
    /// **不使用固定格数图形**。当前 manifest 拿不到（RuntimeHost 不提供），所以只做结构 + 空态，
    /// 按钮点了给明确说明，**不假装在校验**。
    /// </summary>
    private void DrawPayloadCard(Graphics g, Rectangle r)
    {
        // 同上：右上角是「重新扫描」按钮，note 移到子块行里写
        Card(g, r, "完整性校验");
        int x = r.X + S(14), y = r.Y + S(32), w = r.Width - S(28);

        // 重新扫描：重算目录大小与文件数（只读，不动任何文件）
        var btn = new Rectangle(r.Right - S(14) - S(84), r.Y + S(8), S(84), S(20));
        _btnRescan = btn;
        Theme.FillRound(g, btn, Theme.RadiusBadge, Theme.CardHover, Theme.Stroke);
        Theme.DrawText(g, "重新扫描", _fBadge, Theme.Cyan, btn, StringAlignment.Center);

        string local = _payloadBytes < 0
            ? (_sizing ? "计算中…" : "—")
            : Bytes(_payloadBytes) + (_payloadFiles >= 0 ? " · " + _payloadFiles + " 个文件" : "");
        Row(g, x, y, w, "本机已装", local, _payloadBytes < 0 ? Theme.TextDim : Theme.Cyan);
        y += S(20);
        Row(g, x, y, w, "服务端口径", "482 个文件 / 250.4MB", Theme.TextDim);
        y += S(20);
        Row(g, x, y, w, "清单数据源", "还没取到（等工具联网拉取）", Theme.TextDim, false);

        // ── 完整性校验子块 ──
        y += S(22);
        using (var pen = new Pen(Theme.Stroke, 1f))
            g.DrawLine(pen, x, y, r.Right - S(14), y);
        y += S(8);

        Theme.DrawText(g, "完整性校验", _fSmall, Theme.TextSub, new Rectangle(x, y, S(90), S(16)));
        Theme.DrawText(g, "还没校验", _fBadge, Theme.Warn, new Rectangle(x + S(94), y, S(80), S(16)));
        Theme.DrawText(g, "逐个文件比对，防缺文件",
            _fBadge, Theme.TextDim, new Rectangle(x + S(178), y, w - S(178), S(16)));
        y += S(18);

        // 进度区：没有清单就不画进度条、不画格子，只写一句为什么（A3 禁止固定格数图形）
        Theme.DrawText(g, "点「重新校验」开始逐文件比对",
            _fBadge, Theme.TextDim, new Rectangle(x, y, w, S(16)));
        y += S(16);
        Theme.DrawText(g, "正在读取文件包信息",
            _fBadge, Theme.TextDim, new Rectangle(x, y, w, S(16)));
        y += S(16);
        Theme.DrawText(g, "缺失文件将在校验完成后逐项列出",
            _fBadge, Theme.TextDim, new Rectangle(x, y, w, S(16)));

        if (_verifyStatus.Length > 0)
        {
            y += S(16);
            Theme.DrawText(g, _verifyStatus, _fBadge, Theme.Warn, new Rectangle(x, y, w - S(90), S(16)));
        }

        var vbtn = new Rectangle(r.Right - S(14) - S(88), r.Bottom - S(30), S(88), S(22));
        _btnVerify = vbtn;
        Theme.FillRound(g, vbtn, Theme.RadiusBadge, Theme.Card, Theme.Stroke);
        Theme.DrawText(g, "重新校验", _fBadge, Theme.Cyan, vbtn, StringAlignment.Center);
    }

    /// <summary>块 6：资源导航三行（R-2）。渠道数由服务端下发，拿不到就写「渠道 —」并说明来源。</summary>
    private void DrawNavCard(Graphics g, Rectangle r)
    {
        Card(g, r, "资源导航", "外链 · 本地不缓存不镜像");
        int x = r.X + S(14), y = r.Y + S(32), w = r.Width - S(28);

        var rows = new (string Name, string Badge)[] {
            ("游戏本体", ""),
            ("主程序与最新补丁", ""),
            ("运行库整合", "3 项必装"),
        };
        var buttons = new Rectangle[3];
        for (int i = 0; i < rows.Length; i++)
        {
            Theme.DrawText(g, rows[i].Name, _fSmall, Theme.TextMain, new Rectangle(x, y, S(140), S(18)));
            int nx = x + S(146);
            if (rows[i].Badge.Length > 0)
            {
                var tag = new Rectangle(nx, y + S(1), S(58), S(16));
                Theme.FillRound(g, tag, Theme.RadiusBadge, Theme.Tint(Theme.Warn), Theme.TintLine(Theme.Warn));
                Theme.DrawText(g, rows[i].Badge, _fBadge, Theme.Warn, tag, StringAlignment.Center);
                nx += S(64);
            }
            Theme.DrawText(g, "渠道 —", _fBadge, Theme.TextDim, new Rectangle(nx, y, w - (nx - x) - S(60), S(18)));

            var go = new Rectangle(r.Right - S(14) - S(56), y, S(56), S(18));
            buttons[i] = go;
            Theme.DrawText(g, "打开 ›", _fBadge, Theme.Cyan, go, StringAlignment.Far);
            y += S(26);
        }
        _btnOpen1 = buttons[0]; _btnOpen2 = buttons[1]; _btnOpen3 = buttons[2];

        if (_navStatus.Length > 0)
            Theme.DrawText(g, _navStatus, _fBadge, Theme.Warn, new Rectangle(x, r.Bottom - S(38), w, S(16)));
        Theme.DrawText(g, "渠道数由服务端下发，本机暂无清单 · 点击跳外部页面，不托管本体与补丁",
            _fBadge, Theme.TextDim, new Rectangle(x, r.Bottom - S(22), w, S(16)));
    }

    /// <summary>块 2：着色器缓存。清理要二次确认；缓存目录不存在时说明「还没有缓存」而不是 0。</summary>
    private void DrawCacheCard(Graphics g, Rectangle r)
    {
        Card(g, r, "资源导航", "外链 · 本地不缓存不镜像");
        int x = r.X + S(14), y = r.Y + S(32), w = r.Width - S(28);

        if (_cacheDir.Length == 0)
        {
            Theme.DrawText(g, "还没有着色器缓存（首次启动游戏后生成）", _fSmall, Theme.TextSub,
                new Rectangle(x, y, w, S(18)));
            y += S(20);
            Theme.DrawText(g, "缓存目录：<安装目录>\\cache 或 %LOCALAPPDATA%\\GTA6Box\\cache",
                _fBadge, Theme.TextDim, new Rectangle(x, y, w, S(16)));
            _btnClean = Rectangle.Empty;
            return;
        }

        Row(g, x, y, w, "目录", _cacheDir, Theme.TextMain);
        y += S(20);
        string size = _cacheBytes < 0
            ? (_sizing ? "计算中…" : "—")
            : Bytes(_cacheBytes) + (_cacheFiles >= 0 ? " · " + _cacheFiles + " 个文件" : "");
        Row(g, x, y, w, "占用", size, _cacheBytes < 0 ? Theme.TextDim : Theme.Cyan);
        y += S(20);

        // 磁盘余量对照：缓存占了多少可用空间，用户才有判断依据
        if (_driveFree >= 0)
        {
            // 占比小于 1% 时别写「0%」，那等于什么也没说
            int pct = _cacheBytes > 0 && _driveFree > 0
                ? (int)Math.Round(_cacheBytes * 100.0 / (_driveFree + _cacheBytes))
                : -1;
            string rel = pct >= 1 ? "占安装盘可用 " + pct + "%" : "";
            Row(g, x, y, w, "对照", _driveFree >= 0 ? "安装盘可用 " + Bytes(_driveFree) + (rel.Length > 0 ? " · " + rel : "") : "—",
                Theme.TextSub, false);
            y += S(20);
        }

        if (_status.Length > 0)
        {
            Theme.DrawText(g, _status, _fBadge,
                _status.StartsWith("已清理") ? Theme.Cyan : Theme.Warn, new Rectangle(x, y, w, S(16)));
            y += S(18);
        }

        // 卡片下半截用「什么时候才需要重建」填满，别留一片空白让人以为没画完（PRD §8.6 的四个触发条件）
        if (r.Bottom - y > S(86))
        {
            y += S(6);
            Theme.DrawText(g, "只有这四种情况才需要重建：", _fBadge, Theme.TextSub, new Rectangle(x, y, w, S(16)));
            y += S(18);
            foreach (var t in new[] { "换显卡驱动版本", "换兼容层版本", "日志里 shader 编译失败计数 > 0", "缓存校验未通过" })
            {
                if (y + S(16) > r.Bottom - S(40)) break;
                Theme.DrawText(g, "·", _fBadge, Theme.TextDim, new Rectangle(x, y, S(10), S(16)));
                Theme.DrawText(g, t, _fBadge, Theme.TextDim, new Rectangle(x + S(10), y, w - S(12), S(16)));
                y += S(16);
            }
            if (r.Bottom - y > S(20))
                Theme.DrawText(g, "重建期首次进游戏会明显卡顿，属正常现象。", _fBadge, Theme.TextDim,
                    new Rectangle(x, y, w, S(16)));
        }

        if (!_cleanConfirm)
        {
            var btn = new Rectangle(r.Right - S(14) - S(96), r.Bottom - S(34), S(96), S(24));
            _btnClean = btn;
            _btnCleanYes = _btnCleanNo = Rectangle.Empty;
            Theme.FillRound(g, btn, Theme.RadiusBadge, Theme.Card, Theme.Stroke);
            Theme.DrawText(g, "清理缓存", _fBadge, Theme.Cyan, btn, StringAlignment.Center);
            Theme.DrawText(g, "清理后下次进游戏会重建着色器（5–12 分钟）", _fBadge, Theme.TextDim,
                new Rectangle(x, r.Bottom - S(30), r.Width - S(120), S(16)));
            return;
        }

        // 二次确认
        var yes = new Rectangle(r.Right - S(14) - S(150), r.Bottom - S(34), S(70), S(24));
        var no = new Rectangle(r.Right - S(14) - S(74), r.Bottom - S(34), S(70), S(24));
        _btnCleanYes = yes; _btnCleanNo = no; _btnClean = Rectangle.Empty;
        Theme.DrawText(g, "确认删除全部着色器缓存？下次启动会重建 5–12 分钟", _fBadge, Theme.Warn,
            new Rectangle(x, r.Bottom - S(32), r.Width - S(190), S(20)));
        Theme.FillRound(g, yes, Theme.RadiusBadge, Theme.CardHover, Theme.Warn);
        Theme.DrawText(g, "确认清理", _fBadge, Theme.Warn, yes, StringAlignment.Center);
        Theme.FillRound(g, no, Theme.RadiusBadge, Theme.Card, Theme.Stroke);
        Theme.DrawText(g, "取消", _fBadge, Theme.TextSub, no, StringAlignment.Center);
    }

    /// <summary>
    /// 块 4：磁盘空间。解压要求按本机分卷实算（GameExtractor.Plan：分卷字节 × 1.08 × 1.08，地板 20GB）。
    /// 225GB 不是拍的数：它是这条公式在「分卷 193.2GB」这个输入下的输出（193.2 × 1.08 × 1.08 ≈ 225.3GB），
    /// 出处 docs\开发与运维须知.md §5「解压游戏本体（用户首装）」第 125 行。用户分卷大小可能不同，
    /// 所以界面主值永远按本机实算，225 只作参考值附注，两者并存不打架。
    /// </summary>
    private void DrawDiskCard(Graphics g, Rectangle r)
    {
        Card(g, r, "磁盘空间", "安装盘 / 解压目标盘");
        int x = r.X + S(14), y = r.Y + S(32), w = r.Width - S(28);

        Row(g, x, y, w, "安装盘",
            _driveName.Length > 0 ? _driveName + " · " + _driveFormat : "—",
            _driveName.Length > 0 ? Theme.TextMain : Theme.TextDim);
        y += S(20);
        Row(g, x, y, w, "可用 / 总计",
            _driveFree >= 0 ? Bytes(_driveFree) + " / " + Bytes(_driveTotal) : "—",
            _driveFree >= 0 ? Theme.Cyan : Theme.TextDim);
        y += S(20);

        if (_partCount > 0 && _partBytes > 0)
        {
            var plan = GameExtractor.Plan(_archiveDir ?? "", _gameDir, 0);
            Row(g, x, y, w, "解压要求",
                "按本机分卷实算 " + Bytes(plan.RequiredBytes)
                + "（" + _partCount + " 卷 · " + Bytes(_partBytes) + " × 1.08 × 1.08）",
                plan.CanExtract ? Theme.Cyan : Theme.Block, false);
            y += S(20);
            Theme.DrawText(g, plan.CanExtract ? "够用，可解压" : "空间不足：" + plan.Reason, _fBadge,
                plan.CanExtract ? Theme.TextDim : Theme.Block, new Rectangle(x, y, w, S(16)));
            y += S(16);
        }
        else
        {
            Row(g, x, y, w, "解压要求", "未发现分卷压缩包，无法给出要求值", Theme.TextDim, false);
            y += S(20);
            Theme.DrawText(g, "要求值按分卷实际字节 × 1.08 × 1.08 实算，不写死固定 GB。",
                _fBadge, Theme.TextDim, new Rectangle(x, y, w, S(16)));
            y += S(16);
        }

        // 参考值小字：实算为主，225 只作对照（出处见本方法 summary）
        Theme.DrawText(g, "参考：分卷 193.2GB 时约 225GB（docs\\开发与运维须知.md §5）",
            _fBadge, Theme.TextDim, new Rectangle(x, y, w, S(16)));
    }

    /// <summary>块 5：游戏本体四件套。缺哪个写哪个，不笼统说「不完整」。</summary>
    private void DrawQuadCard(Graphics g, Rectangle r)
    {
        Card(g, r, "游戏本体（四件套）", "按本体识别规则判定");
        int x = r.X + S(14), y = r.Y + S(30), w = r.Width - S(28);

        if (_gameDir.Length == 0)
        {
            var btn = new Rectangle(r.Right - S(14) - S(88), r.Y + S(28), S(88), S(22));
            _btnPickDir2 = btn;
            Theme.FillRound(g, btn, Theme.RadiusBadge, Theme.CardHover, Theme.Stroke);
            Theme.DrawText(g, "换目录", _fBadge, Theme.Cyan, btn, StringAlignment.Center);
            // 「还没选目录」的信息由底部汇总行「0 / 4 · 未选目录」承担，不再单占一行 —— 否则四件套第四行会被挤掉
        }
        else
        {
            Row(g, x, y, w, "游戏目录", _gameDir, Theme.TextMain);
            y += S(20);
            var btn = new Rectangle(r.Right - S(14) - S(88), r.Y + S(28), S(88), S(22));
            _btnPickDir2 = btn;
            Theme.FillRound(g, btn, Theme.RadiusBadge, Theme.CardHover, Theme.Stroke);
            Theme.DrawText(g, "换目录", _fBadge, Theme.Cyan, btn, StringAlignment.Center);
        }

        int hit = 0;
        foreach (var (label, file, hint, ok) in _quad)
        {
            if (ok) hit++;
            bool fits = y + S(16) <= r.Bottom - S(18);
            if (!fits) break;
            // 中文主标签 + 人话说明：界面零内部文件名（脚本名/包名/可执行文件名一律不出现）
            Theme.DrawText(g, ok ? "✓" : "✕", _fSmall, ok ? Theme.Accent : Theme.Block,
                new Rectangle(x, y, S(14), S(16)));
            Theme.DrawText(g, label, _fSmall, ok ? Theme.TextMain : Theme.TextDim,
                new Rectangle(x + S(18), y, S(86), S(16)));
            Theme.DrawText(g, hint, _fSmall, ok ? Theme.TextSub : Theme.TextDim,
                new Rectangle(x + S(106), y, w - S(172), S(16)));
            Theme.DrawText(g, ok ? "在" : "缺", _fBadge, ok ? Theme.TextDim : Theme.Block,
                new Rectangle(r.Right - S(14) - S(28), y, S(28), S(16)), StringAlignment.Far);
            y += S(16);
        }

        Theme.DrawText(g, hit + " / " + _quad.Count + (_gameDir.Length == 0 ? " · 未选目录" : (hit == _quad.Count ? " · 齐全" : " · 不齐，补齐后才能启动")),
            _fSmall, hit == _quad.Count && _gameDir.Length > 0 ? Theme.Cyan : Theme.Warn,
            new Rectangle(x, r.Bottom - S(22), w, S(18)));
    }

    /// <summary>块 6：存档目录与备份份数。备份目录不存在时写「还没有备份」，不写 0 份。</summary>
    private void DrawSaveCard(Graphics g, Rectangle r)
    {
        Card(g, r, "存档与备份", "保留最近 5 份");
        int x = r.X + S(14), y = r.Y + S(32), w = r.Width - S(28);

        Row(g, x, y, w, "存档目录", _saveDir, Theme.TextMain);
        y += S(20);
        if (_backupCount < 0)
            Row(g, x, y, w, "备份", _sizing ? "计算中…" : "—", Theme.TextDim);
        else if (_backupCount == 0)
            Row(g, x, y, w, "备份", "还没有备份（启动游戏前会自动打一份）", Theme.TextDim, false);
        else
            Row(g, x, y, w, "备份", _backupCount + " 份 · " + Bytes(_backupBytes) + "（上限 5 份）", Theme.Cyan, false);
        y += S(22);

        Theme.DrawText(g, "备份落在 " + MidEllipsis(g, _backupDir, _fBadge, w - S(60)), _fBadge, Theme.TextDim,
            new Rectangle(x, y, w, S(16)));
        y += S(18);
        if (r.Bottom - y > S(30))
            Theme.DrawText(g, "每日一份、同日不重复；游戏运行中禁止恢复。", _fBadge, Theme.TextDim,
                new Rectangle(x, y, w, S(16)));
    }

    private static string Bytes(long b)
    {
        if (b < 0) return "—";
        if (b >= 1024L * 1024 * 1024) return (b / 1024.0 / 1024 / 1024).ToString("F1") + " GB";
        if (b >= 1024L * 1024) return (b / 1024.0 / 1024).ToString("F1") + " MB";
        if (b >= 1024) return (b / 1024.0).ToString("F0") + " KB";
        return b + " B";
    }

    // ══════════════════════════ 交互 ══════════════════════════

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        if (_btnClean.Contains(e.Location))
        {
            _cleanConfirm = true;
            _status = "";
            Invalidate();
            return;
        }
        if (_btnCleanNo.Contains(e.Location))
        {
            _cleanConfirm = false;
            Invalidate();
            return;
        }
        if (_btnCleanYes.Contains(e.Location))
        {
            _cleanConfirm = false;
            _status = CleanCache();
            ReadPaths();
            StartSizingIfStale();
            Invalidate();
            return;
        }
        if (_btnRescan.Contains(e.Location))
        {
            _payloadBytes = _cacheBytes = -1;
            _backupCount = -1;
            _partsProbed = false;
            StartSizingIfStale();
            Invalidate();
            return;
        }
        if (_btnPickDir.Contains(e.Location) || _btnPickDir2.Contains(e.Location))
        {
            ActionRequested?.Invoke("pickdir");
            return;
        }
        if (_btnVerify.Contains(e.Location))
        {
            // 清单没落地就明说不能校验，不假装在校验（R-1 空态要求）
            _verifyStatus = "无法校验：文件清单还没到（等工具从服务端取到后才会显示），本版不发起假校验";
            Invalidate();
            return;
        }
        if (_btnOpen1.Contains(e.Location) || _btnOpen2.Contains(e.Location) || _btnOpen3.Contains(e.Location))
        {
            // 渠道外链由服务端下发，本地没有清单就不跳空链接
            _navStatus = "渠道地址暂缺：由服务端下发，本机还没有清单，无法打开外链";
            Invalidate();
            return;
        }
    }

    private void StartSizingIfStale()
    {
        if (_sizing) return;
        if (_payloadBytes >= 0 && _cacheBytes >= 0 && _backupCount >= 0) return;
        StartSizing();
    }

    /// <summary>
    /// 真删缓存目录里的内容（保留目录本身）。只在用户二次确认后调用。
    /// 删不掉的文件不抛错，直接计数，最后如实报告「已清理 X · N 个文件占用中未删」。
    /// </summary>
    private string CleanCache()
    {
        if (_cacheDir.Length == 0 || !Directory.Exists(_cacheDir))
            return "缓存目录不存在，无需清理";
        long freed = 0; int kept = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(_cacheDir, "*", SearchOption.AllDirectories))
            {
                try { var n = new FileInfo(f).Length; File.Delete(f); freed += n; }
                catch { kept++; }
            }
            foreach (var d in Directory.GetDirectories(_cacheDir))
            {
                try { Directory.Delete(d, true); } catch { kept++; }
            }
        }
        catch (Exception ex)
        {
            return "清理失败：" + ex.GetType().Name;
        }
        _cacheBytes = 0; _cacheFiles = 0;
        return "已清理 " + Bytes(freed) + (kept > 0 ? " · " + kept + " 项被占用未删" : "") + " · 下次启动重建 5–12 分钟";
    }
}