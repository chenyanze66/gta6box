using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using GTA6Box.Client.Core;
using GTA6Box.Runtime;

namespace GTA6Box.Client.App.Ui;

public enum Domain { Launch, Resource, Performance, Input, Diagnose, Mine }

/// <summary>v3 不再限制"同屏唯一实色填充"，枚举保留以兼容页面调用（值无副作用）。</summary>
public enum AccentFill { None, TabUnderline, DraftBar, MainButton }

/// <summary>五能力域 + 我的。图标栏只放这六个。</summary>
public sealed class DomainInfo
{
    public Domain Id { get; init; }
    public string Name { get; init; } = "";
    public string Abbr { get; init; } = "";
    public string[] Tabs { get; init; } = Array.Empty<string>();
}

/// <summary>
/// v3 外壳：左图标栏通高 + 顶栏 + 页签条 + 内容区 + 运行轨道。
/// 依据 d-v3-*.html：rail 57 宽全高（padding-top 18）、图标 38 圆角 7、行距 68；
/// 顶栏 42 从 x=57 起、页签 34、轨道 34；顶栏品牌块 22×22 圆角 7 粉紫渐变。
/// 只通过 RuntimeHost 取数据，不直接碰任何启动器细节。
/// </summary>
public sealed class ShellForm : Form
{
    private readonly RuntimeHost _host;
    private Domain _domain = Domain.Launch;
    private int _tab;
    private readonly Panel _content;
    private LaunchPadPage? _pad;
    private PerformancePage? _perf;
    private DiagnosticsPage? _diag;
    private ResourcesPage? _resc;
    private UpdatePage? _upd;

    private const int RailTop = 18;      // .rail padding-top
    private const int RailIconH = 38;    // .dom .ico
    private const int RailLabelH = 14;   // .dom .lbl line-height
    private const int RailGapIn = 6;     // .dom gap
    private const int RailGapOut = 10;   // .dom + .dom margin-top
    private const int RailPitch = RailIconH + RailGapIn + RailLabelH + RailGapOut;  // 68

    private static readonly Font FontTab = new("Microsoft YaHei UI", 9f, FontStyle.Regular);      // 12px
    private static readonly Font FontTabOn = new("Microsoft YaHei UI", 9f, FontStyle.Bold);

    private DateTime? _sessionStart;
    private readonly System.Windows.Forms.Timer _uiTick = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _flowTick = new() { Interval = 33 };
    private readonly bool _animate = Theme.AnimationsEnabled();
    private float _phase;
    private readonly float[] _wave = new float[60];

    public ShellForm(RuntimeHost host)
    {
        _host = host;
        Text = "GTA6Box 中文配置台";
        Icon = LoadBrandIcon();
        FormBorderStyle = FormBorderStyle.None;
        BackColor = Theme.Bg;
        ForeColor = Theme.TextMain;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1280, 760);
        MinimumSize = new Size(1080, 680);
        DoubleBuffered = true;
        Font = Theme.FontBody;

        _content = new Panel
        {
            BackColor = Color.Transparent,
            Padding = new Padding(17, 14, 16, 10),   // .content padding
        };
        Controls.Add(_content);

        _pad = new LaunchPadPage(host) { Dock = DockStyle.Fill };
        _pad.JumpToDomain += SwitchTo;
        _pad.Refresh_();
        _perf = new PerformancePage(host) { Dock = DockStyle.Fill, Visible = false };
        _diag = new DiagnosticsPage(host) { Dock = DockStyle.Fill, Visible = false };
        _resc = new ResourcesPage(host) { Dock = DockStyle.Fill, Visible = false };
        _upd = new UpdatePage(host) { Dock = DockStyle.Fill, Visible = false };
        _content.Controls.Add(_pad);
        _content.Controls.Add(_perf);
        _content.Controls.Add(_diag);
        _content.Controls.Add(_resc);
        _content.Controls.Add(_upd);
        ApplyLayout();

        _uiTick.Tick += (_, _) => { if (_sessionStart is not null) Invalidate(); };
        _uiTick.Start();
        if (_animate)
        {
            // 42s 一轮；33ms 帧推相位
            _flowTick.Tick += (_, _) =>
            {
                _phase += 0.033f / 42f;
                if (_phase > 1f) _phase -= 1f;
                Invalidate();
            };
            _flowTick.Start();
        }
    }

    public static readonly DomainInfo[] Domains =
    {
        new() { Id = Domain.Launch, Name = "启动", Abbr = "BOOT", Tabs = new[] { "启动台", "存档", "跑分记录", "玩家互助" } },
        new() { Id = Domain.Resource, Name = "资源", Abbr = "RESC", Tabs = new[] { "目录校验", "组件与运行库", "下载渠道" } },
        new() { Id = Domain.Performance, Name = "性能", Abbr = "PERF", Tabs = new[] { "参数", "着色器", "帧率历史", "预设方案" } },
        new() { Id = Domain.Input, Name = "输入", Abbr = "INPT", Tabs = new[] { "键鼠", "手柄", "映射方案" } },
        new() { Id = Domain.Diagnose, Name = "诊断", Abbr = "DIAG", Tabs = new[] { "环境自检", "闪退记录", "日志分析" } },
        new() { Id = Domain.Mine, Name = "我的", Abbr = "MINE", Tabs = new[] { "关于", "更新", "合规声明", "远程协助" } },
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiTick.Stop(); _uiTick.Dispose();
            _flowTick.Stop(); _flowTick.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>兼容旧调用：v3 不限实色填充处数，此方法不再改变任何绘制。</summary>
    public static void NoteAccentFill(AccentFill owner) { }

    private Rectangle MineBox => new((Theme.RailW - RailIconH) / 2, ClientSize.Height - RailTop - RailIconH - RailLabelH, RailIconH, RailIconH + RailLabelH);

    private void SwitchTo(Domain d)
    {
        _domain = d;
        _tab = d == Domain.Mine ? 1 : 0;   // 我的：默认落在「更新」
        SyncPages();
        Invalidate();
    }

    // ── 绘制 ────────────────────────────────────────────────
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        int w = ClientSize.Width, h = ClientSize.Height;

        // 背景 + 三层流光（.win::before）
        Theme.DrawAmbient(g, new Rectangle(0, 0, w, h), _animate ? _phase : 0f);

        DrawRail(g, h);
        DrawTopBar(g, w);
        DrawTabs(g, w);
        DrawTrack(g, w, h);

        // 外框 1px rgba(122,80,160,.28)
        using var pen = new Pen(Color.FromArgb(71, 122, 80, 160), 1f);
        using var frame = Theme.Round(new Rectangle(0, 0, w - 1, h - 1), Theme.RadiusWin);
        g.DrawPath(pen, frame);
    }

    private void DrawRail(Graphics g, int h)
    {
        var rail = new Rectangle(0, 0, Theme.RailW, h);
        using (var b = Theme.GradRail(rail)) g.FillRectangle(b, rail);
        using (var p = new Pen(Color.FromArgb(115, 0, 0, 0), 1f)) g.DrawLine(p, Theme.RailW - 1, 0, Theme.RailW - 1, h);

        int y = RailTop;
        for (int i = 0; i < 5; i++)
        {
            DrawDomainCell(g, Domains[i], new Rectangle((Theme.RailW - RailIconH) / 2, y, RailIconH, RailIconH));
            y += RailPitch;
        }
        DrawDomainCell(g, Domains[5], new Rectangle(MineBox.X, MineBox.Y, RailIconH, RailIconH));
    }

    private void DrawDomainCell(Graphics g, DomainInfo d, Rectangle box)
    {
        bool on = d.Id == _domain;
        if (on)
        {
            using (var gp = Theme.Round(box, Theme.RadiusDomainIcon))
            using (var b = Theme.GradDomain(box)) g.FillPath(b, gp);
            using (var path = Theme.Round(box, Theme.RadiusDomainIcon))
            using (var pen = new Pen(Color.FromArgb(61, 255, 255, 255), 1f)) g.DrawPath(pen, path);
            // 选中发光：0 0 10px rgba(255,45,149,.38) 的近似（外扩 2px 双层）
            for (int i = 2; i >= 1; i--)
            {
                var glow = new Rectangle(box.X - i, box.Y - i, box.Width + i * 2, box.Height + i * 2);
                using var gp2 = Theme.Round(glow, Theme.RadiusDomainIcon + i);
                using var pb = new Pen(Color.FromArgb(40 / i, Theme.Pink), 2f);
                g.DrawPath(pb, gp2);
            }
        }
        else
        {
            Theme.FillRound(g, box, Theme.RadiusDomainIcon, Color.FromArgb(13, 255, 255, 255), Color.FromArgb(26, 255, 255, 255));
        }
        DrawDomainIcon(g, d.Id, new Rectangle(box.X + 11, box.Y + 11, 16, 16), Color.White);
        Theme.DrawText(g, d.Name, Theme.FontBadge, on ? Theme.Pink : Theme.TextDim,
            new Rectangle(box.X - 8, box.Bottom + RailGapIn, box.Width + 16, RailLabelH), StringAlignment.Center);
    }

    private void DrawTopBar(Graphics g, int w)
    {
        var bar = new Rectangle(Theme.RailW, 0, w - Theme.RailW, Theme.TopBarH);
        using (var b = new SolidBrush(Color.FromArgb(140, 27, 20, 60))) g.FillRectangle(b, bar);
        using (var p = new Pen(Theme.SoftLine, 1f)) g.DrawLine(p, Theme.RailW, Theme.TopBarH - 1, w, Theme.TopBarH - 1);

        int x = Theme.RailW + 16;
        // 品牌块 22×22 圆角 7 粉紫渐变（.logo）
        var logo = new Rectangle(x, (Theme.TopBarH - 22) / 2, 22, 22);
        using (var gp = Theme.Round(logo, Theme.RadiusDomainIcon))
        using (var b = Theme.GradLogo(logo)) g.FillPath(b, gp);
        x = logo.Right + 10;

        Theme.DrawText(g, "GTA6Box", Theme.FontTitle, Theme.TextMain, new Rectangle(x, 0, 200, Theme.TopBarH));
        x += (int)g.MeasureString("GTA6Box", Theme.FontTitle).Width + 10;

        // 版本胶囊（.pill-v 圆角 20）
        string ver = "v0.5.0";   // 定稿写法：顶栏只写 v0.5.0，真实构建号不上界面
        int vw = TextRenderer.MeasureText(ver, Theme.FontBadge).Width + 20;
        var pill = new Rectangle(x, (Theme.TopBarH - 18) / 2, vw, 18);
        Theme.FillRound(g, pill, Theme.RadiusCmdBar, Color.FromArgb(128, 52, 28, 72), Theme.Stroke);
        Theme.DrawText(g, ver, Theme.FontBadge, Theme.TextSub, pill, StringAlignment.Center);
        x = pill.Right + 8;

        // 非官方徽标（.badge 圆角 5，10% 填充 + 60% 描边）
        const string badgeText = "非官方个人版";
        int bw = TextRenderer.MeasureText(badgeText, Theme.FontBadge).Width + 14;
        var badge = new Rectangle(x, (Theme.TopBarH - 18) / 2, bw, 18);
        Theme.FillRound(g, badge, Theme.RadiusBadgeTight, Color.FromArgb(26, Theme.Warn), Color.FromArgb(153, Theme.Warn));
        Theme.DrawText(g, badgeText, Theme.FontBadge, Theme.Warn, badge, StringAlignment.Center);

        // 命令栏（.cmdbar 262×26 圆角 20）
        var cmd = new Rectangle(w - 96 - 262, (Theme.TopBarH - 26) / 2, 262, 26);
        Theme.FillRound(g, cmd, Theme.RadiusCmdBar, Color.FromArgb(178, 30, 18, 50), Theme.Stroke);
        Theme.DrawText(g, "搜索页面或直接执行命令", Theme.FontBadge, Theme.TextDim,
            new Rectangle(cmd.X + 12, cmd.Y, cmd.Width - 62, cmd.Height));
        var kbd = new Rectangle(cmd.Right - 46, cmd.Y + 4, 38, 18);
        Theme.FillRound(g, kbd, Theme.RadiusBadge, Color.FromArgb(204, 42, 23, 69), Theme.Stroke);
        Theme.DrawText(g, "Ctrl K", Theme.FontBadge, Theme.TextDim, kbd, StringAlignment.Center);

        // 窗口按钮
        Theme.DrawText(g, "—", Theme.FontBody, Theme.TextSub, BtnMin, StringAlignment.Center);
        Theme.DrawText(g, "✕", Theme.FontBody, Theme.TextSub, BtnClose, StringAlignment.Center);
    }

    private void DrawTabs(Graphics g, int w)
    {
        int y = Theme.TopBarH;
        using (var p = new Pen(Theme.SoftLine, 1f)) g.DrawLine(p, Theme.RailW, y + Theme.TabBarH - 1, w, y + Theme.TabBarH - 1);

        var info = Domains.First(d => d.Id == _domain);
        int x = Theme.RailW + 16;
        for (int i = 0; i < info.Tabs.Length; i++)
        {
            bool sel = i == _tab;
            var f = sel ? FontTabOn : FontTab;
            int tw = TextRenderer.MeasureText(info.Tabs[i], f).Width;
            var rect = new Rectangle(x, y, tw, Theme.TabBarH);
            Theme.DrawText(g, info.Tabs[i], f, sel ? Theme.Pink : Theme.TextDim, rect);
            if (sel)
            {
                using var pen = new Pen(Theme.Pink, 2f);
                g.DrawLine(pen, rect.X, y + Theme.TabBarH - 1, rect.Right, y + Theme.TabBarH - 1);
            }
            x = rect.Right + 26;   // .tabs gap:26
        }

        // 右侧：状态点 + 兼容层版本（不写竞品品牌名）
        var probe = _host.Probe();
        string cver = string.IsNullOrWhiteSpace(probe.Version) ? "版本未知" : "Darner v" + probe.Version;
        string label = "兼容层 " + cver;
        int lw2 = TextRenderer.MeasureText(label, Theme.FontMono).Width;
        int rx = w - 16 - lw2;
        Theme.DrawText(g, label, Theme.FontMono, Theme.TextSub, new Rectangle(rx, y, lw2, Theme.TabBarH));
        using (var b = new SolidBrush(probe.Version is null ? Theme.TextDim : Theme.Data))
            g.FillEllipse(b, new Rectangle(rx - 12, y + Theme.TabBarH / 2 - 2, 5, 5));
    }

    private void DrawTrack(Graphics g, int w, int h)
    {
        var track = new Rectangle(Theme.RailW, h - Theme.TrackH, w - Theme.RailW, Theme.TrackH);
        using (var b = new SolidBrush(Color.FromArgb(153, 30, 10, 40))) g.FillRectangle(b, track);
        using (var p = new Pen(Theme.SoftLine, 1f)) g.DrawLine(p, track.X, track.Y, track.Right, track.Y);

        var sample = _host.LatestFrame;
        if (sample is not null) _sessionStart ??= DateTime.Now; else _sessionStart = null;
        string session = _sessionStart is { } sst ? (DateTime.Now - sst).ToString(@"hh\:mm\:ss") : "—";
        string fps = sample is null ? "—" : sample.NativeFps.ToString("F0");
        string ms = sample is null ? "—" : sample.FrameMs.ToString("F1") + " ms";
        var vram = GTA6Box.Client.Core.VramInfo.ReadUsed();
        string vramText = vram is null ? "—" : vram.Value.used.ToString("F1") + " / " + vram.Value.total.ToString("F1") + " GB";

        int x = track.X;
        x = TrackCell(g, x, track, "会话", session, Theme.TextSub);
        x = TrackCell(g, x, track, "FPS", fps, sample is null ? Theme.TextDim : Theme.Data);
        x = TrackCell(g, x, track, "帧时间", ms, Theme.TextSub);
        x = TrackCell(g, x, track, "显存", vramText, vram is null ? Theme.TextDim : Theme.Data);

        // 右侧：迷你波形 220×20（.track .wave-min）在最右，更新状态在它左边，避免与圆角裁切互压
        int right = track.Right - 24;
        if (sample is not null)
        {
            var waveBox = new Rectangle(right - 220, track.Y + 7, 220, 20);
            PushWave((float)sample.NativeFps);
            var pts = new List<Point>(_wave.Length);
            float max = _wave.Max(v => v);
            if (max <= 0) max = 60;
            for (int i = 0; i < _wave.Length; i++)
            {
                int px = waveBox.X + (int)(waveBox.Width * i / (float)(_wave.Length - 1));
                int py = waveBox.Bottom - (int)((waveBox.Height - 2) * Math.Clamp(_wave[i] / Math.Max(max, 1f), 0f, 1f));
                pts.Add(new Point(px, py));
            }
            Theme.DrawWave(g, waveBox, pts, Theme.Pink, 1.2f);
            right -= 220 + 14;
        }

        string updText = "近 60 秒";
        int uw = TextRenderer.MeasureText(updText, Theme.FontBadge).Width + 10;
        using (var pen = new Pen(Theme.SoftLine, 1f))
            g.DrawLine(pen, right - uw - 10, track.Y + 8, right - uw - 10, track.Bottom - 8);
        Theme.DrawText(g, updText, Theme.FontBadge, Theme.TextDim,
            new Rectangle(right - uw, track.Y, uw, Theme.TrackH), StringAlignment.Far);
    }

    private void PushWave(float fps)
    {
        Array.Copy(_wave, 1, _wave, 0, _wave.Length - 1);
        _wave[^1] = fps;
    }

    /// <summary>轨道一格：小标签 + 等宽值；格间 1px 竖线。</summary>
    private static int TrackCell(Graphics g, int x, Rectangle track, string k, string v, Color vColor)
    {
        if (x > track.X)
        {
            using var pen = new Pen(Theme.SoftLine, 1f);
            g.DrawLine(pen, x, track.Y + 8, x, track.Bottom - 8);
        }
        x += 14;
        int kw = TextRenderer.MeasureText(k, Theme.FontBadge).Width;
        Theme.DrawText(g, k, Theme.FontBadge, Theme.TextDim, new Rectangle(x, track.Y, kw, Theme.TrackH));
        x += kw + 7;
        int vw = Math.Max(56, TextRenderer.MeasureText(v, Theme.FontMono).Width + 4);
        Theme.DrawText(g, v, Theme.FontMono, vColor, new Rectangle(x, track.Y, vw, Theme.TrackH));
        return x + vw + 14;
    }

    private string UpdateCellText()
    {
        try
        {
            var rec = Shell.ReadLast(_host.InstallRoot);
            if (rec is null) return "—";
            return rec.Status switch
            {
                "up-to-date" => "已是最新",
                "updated" => "已更新",
                "queued" => "排队中",
                "game-running" => "游戏中跳过",
                "failed" or "error" => "失败",
                _ => rec.Status,
            };
        }
        catch { return "—"; }
    }

    /// <summary>启动器自身版本（csproj BuildStamp）。</summary>
    private static string ShellVersion()
    {
        try
        {
            var attr = typeof(ShellForm).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute;
            var v = attr?.InformationalVersion;
            return string.IsNullOrWhiteSpace(v) ? "v—" : "v" + v;
        }
        catch { return "v—"; }
    }

    /// <summary>六个域用不同的 16px 线性图标（stroke 1.6 圆头，白色）。</summary>
    private static void DrawDomainIcon(Graphics g, Domain id, Rectangle r, Color c)
    {
        using var pen = new Pen(c, 1.6f)
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        int x = r.X, y = r.Y, w = r.Width, h = r.Height;
        switch (id)
        {
            case Domain.Launch:
                g.DrawPolygon(pen, new[]
                {
                    new Point(x + 4, y + 2), new Point(x + 13, y + h / 2), new Point(x + 4, y + h - 2),
                });
                break;
            case Domain.Resource:
                g.DrawLines(pen, new[]
                {
                    new Point(x + 1, y + 5), new Point(x + 6, y + 5), new Point(x + 7, y + 3),
                    new Point(x + 15, y + 3), new Point(x + 15, y + 13), new Point(x + 1, y + 13),
                    new Point(x + 1, y + 5),
                });
                break;
            case Domain.Performance:
                g.DrawArc(pen, x + 1, y + 3, w - 2, h - 4, 180, 180);
                g.DrawLine(pen, x + w / 2, y + h - 4, x + w / 2 + 4, y + 6);
                break;
            case Domain.Input:
                g.DrawRectangle(pen, x + 1, y + 5, w - 2, h - 7);
                g.DrawLine(pen, x + 4, y + 8, x + 4, y + 11);
                g.DrawLine(pen, x + 2, y + 9, x + 6, y + 9);
                g.DrawEllipse(pen, x + 10, y + 8, 3, 3);
                break;
            case Domain.Diagnose:
                g.DrawLines(pen, new[]
                {
                    new Point(x + 1, y + 12), new Point(x + 5, y + 7), new Point(x + 8, y + 10),
                    new Point(x + 12, y + 4), new Point(x + 15, y + 8),
                });
                break;
            case Domain.Mine:
                g.DrawEllipse(pen, x + 5, y + 2, 6, 6);
                g.DrawArc(pen, x + 2, y + 9, 12, 12, 180, 180);
                break;
        }
    }

    private static Icon? LoadBrandIcon()
    {
        try
        {
            using var stream = typeof(ShellForm).Assembly.GetManifestResourceStream("GTA6Box.Brand.ico");
            return stream is null ? null : new Icon(stream);
        }
        catch { return null; }
    }

    // ── 交互 ────────────────────────────────────────────────
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        if (BtnClose.Contains(e.Location)) { Close(); return; }
        if (BtnMin.Contains(e.Location)) { WindowState = FormWindowState.Minimized; return; }

        if (e.X < Theme.RailW)
        {
            var mine = MineBox;
            if (new Rectangle(mine.X, mine.Y, RailIconH, RailIconH).Contains(e.Location)) { SwitchTo(Domain.Mine); return; }
            int rel = e.Y - RailTop;
            if (rel >= 0)
            {
                int idx = rel / RailPitch;
                if (idx >= 0 && idx < 5 && rel % RailPitch < RailIconH) { SwitchTo(Domains[idx].Id); return; }
            }
            return;
        }

        if (e.Y >= Theme.TopBarH && e.Y < Theme.TopBarH + Theme.TabBarH)
        {
            var info = Domains.First(d => d.Id == _domain);
            int x = Theme.RailW + 16;
            for (int i = 0; i < info.Tabs.Length; i++)
            {
                var f = i == _tab ? FontTabOn : FontTab;
                int tw = TextRenderer.MeasureText(info.Tabs[i], f).Width;
                if (e.X >= x && e.X < x + tw)
                {
                    _tab = i;
                    SyncPages();
                    Invalidate();
                    return;
                }
                x += tw + 26;
            }
        }
    }

    private void SyncPages()
    {
        if (_pad is not null) _pad.Visible = _domain == Domain.Launch;
        if (_perf is not null)
        {
            _perf.Visible = _domain == Domain.Performance;
            if (_perf.Visible) _perf.Reload();
        }
        if (_diag is not null)
        {
            _diag.Visible = _domain == Domain.Diagnose;
            if (_diag.Visible) _diag.Refresh_();
        }
        if (_resc is not null)
        {
            _resc.Visible = _domain == Domain.Resource;
            if (_resc.Visible) _resc.Refresh_();
        }
        if (_upd is not null)
        {
            _upd.Visible = _domain == Domain.Mine && _tab == 1;
            if (_upd.Visible) _upd.Refresh_();
        }
    }

    // ── 无边框窗口：拖动 + 八向缩放 + 圆角 ───────────────────
    private const int WM_NCHITTEST = 0x0084;
    private const int HTCLIENT = 1, HTCAPTION = 2, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12,
        HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    private const int ResizeBorder = 6;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCHITTEST)
        {
            base.WndProc(ref m);
            var p = PointToClient(new Point((short)(m.LParam.ToInt64() & 0xFFFF), (short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
            int w = ClientSize.Width, h = ClientSize.Height;
            bool left = p.X <= ResizeBorder, right = p.X >= w - ResizeBorder;
            bool top = p.Y <= ResizeBorder, bottom = p.Y >= h - ResizeBorder;
            if (top && left) { m.Result = HTTOPLEFT; return; }
            if (top && right) { m.Result = HTTOPRIGHT; return; }
            if (bottom && left) { m.Result = HTBOTTOMLEFT; return; }
            if (bottom && right) { m.Result = HTBOTTOMRIGHT; return; }
            if (left) { m.Result = HTLEFT; return; }
            if (right) { m.Result = HTRIGHT; return; }
            if (top) { m.Result = HTTOP; return; }
            if (bottom) { m.Result = HTBOTTOM; return; }
            if (p.Y < Theme.TopBarH && p.X > Theme.RailW + 120 && p.X < ClientSize.Width - 96)
            {
                m.Result = HTCAPTION;
                return;
            }
        }
        base.WndProc(ref m);
    }

    private Rectangle BtnMin => new(ClientSize.Width - 84, 0, 42, Theme.TopBarH);
    private Rectangle BtnClose => new(ClientSize.Width - 42, 0, 42, Theme.TopBarH);

    private void ApplyLayout()
    {
        if (_content is null) return;
        _content.Location = new Point(Theme.RailW, Theme.TopBarH + Theme.TabBarH);
        _content.Size = new Size(
            ClientSize.Width - Theme.RailW,
            ClientSize.Height - Theme.TopBarH - Theme.TabBarH - Theme.TrackH);
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        try
        {
            using var path = Theme.Round(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), Theme.RadiusWin);
            Region = new Region(path);
        }
        catch { }
        ApplyLayout();
    }
}
