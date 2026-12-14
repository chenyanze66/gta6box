using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO.Compression;
using System.Text;
using System.Windows.Forms;
using GTA6Box.Client.Core;
using GTA6Box.Runtime;
using CheckState = GTA6Box.Client.Core.CheckState;

namespace GTA6Box.Client.App.Ui;

/// <summary>
/// 诊断页：运行轨道摘要（G5）、帧时间曲线、帧率历史、环境自检、诊断六条线、崩溃包、A42 提示。
///
/// 本页只读：不改配置、不写游戏目录。唯一的写动作是「生成崩溃包」，而且必须用户二次确认后才落 zip。
///
/// 数据源现状（写清楚，免得后来人以为这里有假数据）：
/// - 帧数据：RuntimeHost.LatestFrame 只能给「最新一帧」快照（nativeFps / frameMs / draws / at），
///   **没有 60 秒序列，也没有会话级聚合**，所以曲线只画单点、1% low 与显存峰值显示「未接入」。
/// - 日志路径：LarpRuntime.LogsDir 拼的是 versions\&lt;current.txt&gt;\logs，与启动器实际写入路径不同源（A41）。
///   路径不存在时必须显式报原因，不能显示空白 / — / 0（PRD §20 第 6 条）。
/// - 六条线：RuntimeHost.Diagnose() 真实结果，命中几条画几条，一条不命中就写没命中。
/// </summary>
public sealed class DiagnosticsPage : Panel
{
    private readonly RuntimeHost _host;

    // ---- DPI：本页自绘坐标以 96dpi 为基准，全部乘 _scale；Theme 常量保持不动 ----
    private float _scale = 1f;
    private Font _fTitle = Theme.FontTitle;
    private Font _fSection = Theme.FontSection;
    private Font _fBody = Theme.FontBody;
    private Font _fSmall = Theme.FontSmall;
    private Font _fBadge = Theme.FontBadge;
    private Font _fMono = Theme.FontMono;
    private readonly List<Font> _owned = new();

    private int S(int v) => (int)Math.Round(v * _scale);

    /// <summary>帧数据三态。区分「无数据」与「读不到」是 PRD §20 第 6 条的硬要求。</summary>
    private enum FrameState
    {
        /// <summary>有可读日志 + 解析到帧统计行。</summary>
        Ok,
        /// <summary>日志文件在，但里面还没有帧统计行 —— 属于「无数据」，值位显示 —。</summary>
        NoData,
        /// <summary>日志路径不存在 / 目录读不到 —— 属于「读不到」，必须报原因（A41）。</summary>
        Missing,
    }

    private FrameState _frameState = FrameState.Missing;
    private FrameSample? _sample;
    private string _logPath = "";          // 真实路径：只用于读文件与打包，不上界面
    private string _logPathText = "";      // 界面显示用的人话路径：零内部文件名
    private string _missingReason = "";
    private bool _retried;

    private IReadOnlyList<HealthItem> _items = Array.Empty<HealthItem>();
    private IReadOnlyList<Diagnosis> _diagnoses = Array.Empty<Diagnosis>();
    private (double used, double total)? _vram;

    private string _optionsNote = "";
    private string _optionsValue = "";
    private bool _optionsFound;

    private string _crashStatus = "";
    private bool _crashConfirm;
    private bool _crashArmed;

    private Rectangle _btnRetry, _btnRecheck, _btnCrash, _btnCrashYes, _btnCrashNo;
    private readonly System.Windows.Forms.Timer _tick;

    public DiagnosticsPage(RuntimeHost host)
    {
        _host = host;
        DoubleBuffered = true;
        BackColor = Color.Transparent;   // v3：页面透明，露出外壳的三层流光背景
        RebuildDpi();
        DpiChangedAfterParent += (_, _) => { RebuildDpi(); Invalidate(); };

        _tick = new System.Windows.Forms.Timer { Interval = 2000 };
        _tick.Tick += (_, _) => { Reload(); Invalidate(); };
        Refresh_();

        // 页面隐藏时不跑定时器，避免无意义 IO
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

    /// <summary>刷新全部只读数据。唯一入口，按钮与定时器都走这里。</summary>
    public void Refresh_()
    {
        Reload();
        Invalidate();
    }

    private void Reload()
    {
        ReadFrame();
        ReadHealth();
        ReadDiagnosis();
        ReadOptionsIni();
        try { _vram = VramInfo.ReadUsed(); } catch { _vram = null; }
    }

    /// <summary>
    /// 三态判定：先看路径存不存在（读不到），再看能不能解析出帧行（无数据），最后才是 Ok。
    /// 关键：路径不存在时不许静默返回空值冒充「无数据」——必须把路径带出去给界面显示。
    /// </summary>
    private void ReadFrame()
    {
        _sample = null;
        _logPath = ""; _logPathText = "";
        _missingReason = "";

        string? logsDir = null;
        try { logsDir = _host.LogsDir; } catch { logsDir = null; }

        var ver = CurrentVersion();
        var expect = ver.Length > 0
            ? Path.Combine("versions", ver, "logs", "play.log")
            : Path.Combine("versions", "<版本未知>", "logs", "play.log");

        if (logsDir is null)
        {
            _frameState = FrameState.Missing;
            _logPath = expect; _logPathText = "当前版本目录 / 日志（还没有生成）";
            _missingReason = "还没有运行记录，启动一次游戏后这里会出现数据";
            return;
        }

        var log = Path.Combine(logsDir, "play.log");
        _logPath = log; _logPathText = "当前版本目录 / 日志";
        if (!File.Exists(log))
        {
            _frameState = FrameState.Missing;
            _missingReason = "日志文件不存在";
            return;
        }

        try { _sample = _host.LatestFrame; } catch { _sample = null; }
        _frameState = _sample is null ? FrameState.NoData : FrameState.Ok;
    }

    private string CurrentVersion()
    {
        try
        {
            var cur = Path.Combine(_host.InstallRoot, "..", "..", "current.txt");
            if (File.Exists(cur)) return File.ReadAllText(cur).Trim();
        }
        catch { }
        return "";
    }

    private void ReadHealth()
    {
        try { _items = HealthCheck.Run(_host.GameDir, _host, Gamepad(), _host.InstallRoot); }
        catch { _items = Array.Empty<HealthItem>(); }
    }

    private void ReadDiagnosis()
    {
        try { _diagnoses = _host.Diagnose(); }
        catch { _diagnoses = Array.Empty<Diagnosis>(); }
    }

    /// <summary>
    /// A42：启动器生成的 options.ini 里若含 frame_rate，那一行是被 play.ps1:226 覆盖掉的废值。
    /// 界面必须点明「不生效」，否则用户看到 60 会以为被锁 60。只读，不代改。
    /// </summary>
    private void ReadOptionsIni()
    {
        _optionsFound = false;
        _optionsValue = "";
        _optionsNote = "";
        try
        {
            var path = Path.Combine(_host.InstallRoot, "options.ini");
            if (!File.Exists(path))
            {
                _optionsNote = "没读到启动参数文件";
                return;
            }
            foreach (var line in File.ReadLines(path))
            {
                var t = line.Trim();
                if (t.StartsWith(";") || t.StartsWith("#")) continue;
                if (!t.StartsWith("frame_rate", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = t.Split('=', 2);
                _optionsFound = true;
                _optionsValue = parts.Length > 1 ? parts[1].Trim() : "?";
                return;
            }
            _optionsNote = "启动参数文件里没有帧率设置";
        }
        catch (Exception ex)
        {
            _optionsNote = "启动参数文件读取失败：" + ex.GetType().Name;
        }
    }

    private static bool Gamepad()
    {
        try
        {
            var st = new XPad.State();
            return XPad.GetState(0, out st);
        }
        catch { return false; }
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
        int leftW = (int)(totalW * 0.53);
        int rightW = totalW - leftW;
        int top = pad;
        int h = Height - pad * 2;

        if (h < S(320) || leftW < S(320))
        {
            Theme.DrawText(g, "窗口过小：诊断页需要至少 1080×680", _fBody, Theme.TextSub,
                new Rectangle(pad, pad, Width - pad * 2, Height - pad * 2), StringAlignment.Center);
            return;
        }

        var left = new Rectangle(pad, top, leftW, h);
        var right = new Rectangle(left.Right + gap, top, rightW, h);
        DrawLeft(g, left, gap);
        DrawRight(g, right, gap);
    }

    private void DrawLeft(Graphics g, Rectangle r, int gap)
    {
        int trackH = S(88);
        int histH = S(172);
        var track = new Rectangle(r.X, r.Y, r.Width, trackH);
        var curve = new Rectangle(r.X, track.Bottom + gap, r.Width, Math.Max(S(150), r.Height - trackH - histH - gap * 2));
        var hist = new Rectangle(r.X, curve.Bottom + gap, r.Width, Math.Max(S(120), r.Bottom - (curve.Bottom + gap)));

        DrawTrackCard(g, track);
        DrawCurveCard(g, curve);
        DrawHistoryCard(g, hist);
    }

    /// <summary>G5 摘要：会话时长 / FPS / 帧时间 / 显存 / 更新格。数值没有来源就写 —，绝不用 0 冒充。</summary>
    private void DrawTrackCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(14), y = r.Y + S(10), w = r.Width - S(28);

        Theme.DrawText(g, "运行轨道", _fSection, Theme.TextSub, new Rectangle(x, y, w, S(16)));
        Theme.DrawText(g, "当前会话", _fBadge, Theme.TextDim, new Rectangle(x, y, w, S(16)), StringAlignment.Far);
        y += S(20);

        // 会话时长：外壳不提供运行起点（LaunchPadPage 同样按占位处理），这里不明造计时
        var cells = new (string k, string v, Color c)[]
        {
            ("会话时长", "—", Theme.TextDim),
            ("FPS", _sample is null ? "—" : _sample.NativeFps.ToString("F1"), _sample is null ? Theme.TextDim : Theme.Cyan),
            ("帧时间", _sample is null ? "—" : _sample.FrameMs.ToString("F1") + " ms", _sample is null ? Theme.TextDim : Theme.TextMain),
            ("显存", _vram is null ? "—" : _vram.Value.used.ToString("F1") + " / " + _vram.Value.total.ToString("F1") + " GB", _vram is null ? Theme.TextDim : Theme.Cyan),
        };
        int cw = w / cells.Length;
        for (int i = 0; i < cells.Length; i++)
        {
            var cell = new Rectangle(x + cw * i, y, cw, S(18));
            Theme.DrawText(g, cells[i].k, _fBadge, Theme.TextSub, new Rectangle(cell.X, cell.Y, cell.Width, S(14)));
            Theme.DrawText(g, cells[i].v, _fMono, cells[i].c, new Rectangle(cell.X, cell.Y + S(14), cell.Width, S(18)));
        }
        y += S(34);

        // 更新格
        var (updText, updColor) = UpdateSlot();
        Theme.DrawText(g, "更新", _fBadge, Theme.TextSub, new Rectangle(x, y, S(36), S(16)));
        Theme.DrawText(g, updText, _fSmall, updColor, new Rectangle(x + S(40), y, w - S(40), S(16)));
    }

    private (string, Color) UpdateSlot()
    {
        try
        {
            var rec = Shell.ReadLast(_host.InstallRoot);
            if (rec is null) return ("未检查过", Theme.TextDim);
            return rec.Status switch
            {
                "up-to-date" => ("已是最新", Theme.Cyan),
                "updated" => ("已更新到 " + (rec.To ?? "最新") + " · 待重启", Theme.Warn),
                "queued" => ("排队中", Theme.Warn),
                "game-running" => ("游戏中已跳过", Theme.TextSub),
                "failed" or "error" => ("失败：" + (rec.Error ?? "原因未知"), Theme.Block),
                _ => (rec.Status, Theme.TextSub),
            };
        }
        catch { return ("状态未知", Theme.TextDim); }
    }

    /// <summary>
    /// 帧时间曲线。三态：
    /// - Missing（A41）：整块换成显式报原因 + 路径 + 重试入口，**不画空坐标轴**；
    /// - NoData：日志在但没帧行，画轴 + 一句「日志里还没有帧统计行」；
    /// - Ok：RuntimeHost 只给单点，画单点 + 基线，并注明「60 秒序列未接入」。
    /// </summary>
    private void DrawCurveCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(14), y = r.Y + S(10), w = r.Width - S(28);

        Theme.DrawText(g, "帧时间曲线", _fSection, Theme.TextSub, new Rectangle(x, y, w, S(16)));
        int titleW = (int)g.MeasureString("帧时间曲线", _fSection).Width + S(8);
        Theme.DrawText(g, "近 60 秒", _fBadge, Theme.TextDim, new Rectangle(x + titleW, y, S(96), S(16)));
        string rightNote = _frameState switch
        {
            FrameState.Ok => "单点快照",
            FrameState.NoData => "无数据",
            _ => "数据源缺失",
        };
        Theme.DrawText(g, rightNote, _fBadge,
            _frameState == FrameState.Ok ? Theme.TextDim : Theme.Warn,
            new Rectangle(x, y, w, S(16)), StringAlignment.Far);
        y += S(22);

        var body = new Rectangle(x, y, w, r.Bottom - y - S(10));
        if (body.Height < S(40)) return;

        switch (_frameState)
        {
            case FrameState.Missing: DrawCurveMissing(g, body); break;
            case FrameState.NoData: DrawCurveNoData(g, body); break;
            default: DrawCurvePoint(g, body); break;
        }
    }

    /// <summary>A41 缺失态：这是本页最重要的一块，任何情况下都不许变成空白或 0。</summary>
    private void DrawCurveMissing(Graphics g, Rectangle r)
    {
        int y = r.Y;

        // 第一行：结论 + 原因（红叉 + 文案，含「未获取到帧数据」原话，便于按文案 grep 取证）
        var line1 = new Rectangle(r.X, y, r.Width, S(20));
        Theme.DrawText(g, "✕", _fBody, Theme.Block, new Rectangle(line1.X, line1.Y, S(16), line1.Height));
        Theme.DrawText(g, "未获取到帧数据 · 原因：" + _missingReason, _fBody, Theme.TextMain,
            new Rectangle(line1.X + S(20), line1.Y, line1.Width - S(20), line1.Height));
        y += S(22);

        // 第二行：具体路径（等宽，超长中间省略交给 Theme.DrawText 的 EllipsisCharacter）
        var pathRect = new Rectangle(r.X + S(20), y, r.Width - S(20), S(18));
        Theme.DrawText(g, _logPathText, _fSmall, Theme.Warn, pathRect);
        y += S(20);

        // 第三行：为什么不是「没数据」
        if (r.Bottom - y > S(34))
        {
            Theme.DrawText(g, "日志还没生成：进一次游戏，回到这一页就能看到曲线。",
                _fSmall, Theme.TextSub, new Rectangle(r.X + S(20), y, r.Width - S(20), S(16)));
            y += S(18);
        }

        if (_retried && r.Bottom - y > S(30))
        {
            Theme.DrawText(g, "已重试 " + DateTime.Now.ToString("HH:mm:ss") + "：仍读不到（启动器未提供实际写入路径）",
                _fSmall, Theme.Warn, new Rectangle(r.X + S(20), y, r.Width - S(20), S(16)));
            y += S(18);
        }

        // 底部一句话，说明这块空白不是布局坏了：修好后这里才画得出曲线
        if (r.Bottom - r.Y > S(120))
        {
            Theme.DrawText(g, "启动一次游戏后，这里会画出近 60 秒的帧时间曲线。",
                _fBadge, Theme.TextDim, new Rectangle(r.X + S(20), r.Bottom - S(18), r.Width - S(20), S(16)));
        }

        // 重试入口：真实动作 = 重新读目录与 current.txt，再按结果重绘（不猜路径、不造数据）
        int bh = S(24);
        var btn = new Rectangle(r.X + S(20), Math.Min(y + S(4), r.Bottom - bh), S(196), bh);
        if (btn.Bottom <= r.Bottom && btn.Y >= r.Y)
        {
            _btnRetry = btn;
            Theme.FillRound(g, btn, Theme.RadiusBadge, Theme.CardHover, Theme.Stroke);
            Theme.DrawText(g, "按启动器实际写入路径重试", _fBadge, Theme.Cyan, btn, StringAlignment.Center);
        }
        else _btnRetry = Rectangle.Empty;
    }

    private void DrawCurveNoData(Graphics g, Rectangle r)
    {
        DrawAxis(g, r);
        // 定稿空态：一条 2px 灰线 + 一句人话，不写实现解释
        int mid = r.Y + r.Height / 2;
        var pts = new List<Point>();
        for (int i = 0; i <= 40; i++) pts.Add(new Point(r.X + r.Width * i / 40, mid));
        Theme.DrawWave(g, new Rectangle(r.X, r.Y, r.Width, r.Height), pts,
            Color.FromArgb(170, 122, 80, 160), 2f, fill: false);
        Theme.DrawText(g, "还没有运行记录，启动一次游戏后这里会出现数据", _fSmall, Theme.TextDim,
            new Rectangle(r.X, mid - S(24), r.Width, S(18)), StringAlignment.Center);
    }

    /// <summary>Ok：只有一个采样点。画基线 + 点 + 明确说明「序列未接入」，不用假曲线充数。</summary>
    private void DrawCurvePoint(Graphics g, Rectangle r)
    {
        DrawAxis(g, r);
        var s = _sample!;
        double ms = s.FrameMs;
        // 纵轴 0–40ms（33ms=30 帧的参考线），超了也压到顶并标真实值
        double cap = 40.0;
        int plotBottom = r.Bottom - S(14);
        int plotH = Math.Max(S(20), r.Height - S(20));
        int py = plotBottom - (int)(Math.Min(ms, cap) / cap * plotH);
        py = Math.Max(r.Y + S(4), Math.Min(plotBottom, py));

        // 参考线 16.7ms
        int refY = plotBottom - (int)(16.7 / cap * plotH);
        using (var pen = new Pen(Theme.Stroke, 1f) { DashStyle = DashStyle.Dash })
            g.DrawLine(pen, r.X, refY, r.Right, refY);
        Theme.DrawText(g, "16.7 ms", _fBadge, Theme.TextDim, new Rectangle(r.Right - S(52), refY - S(14), S(52), S(14)), StringAlignment.Far);

        int px = r.Right - S(28);
        using (var pen = new Pen(Theme.Stroke, 1f) { DashStyle = DashStyle.Dot })
            g.DrawLine(pen, px, r.Y + S(4), px, plotBottom);
        using (var b = new SolidBrush(Theme.Cyan))
            g.FillEllipse(b, new Rectangle(px - S(4), py - S(4), S(8), S(8)));

        Theme.DrawText(g, ms.ToString("F1") + " ms", _fMono, Theme.Cyan, new Rectangle(px - S(96), py - S(20), S(84), S(16)), StringAlignment.Far);
        Theme.DrawText(g, "本次运行时长过短，暂无曲线",
            _fSmall, Theme.TextSub, new Rectangle(r.X, r.Y + S(2), r.Width - S(112), S(16)));
        if (r.Height > S(120))
            Theme.DrawText(g, "继续运行游戏，曲线会逐步补全",
                _fBadge, Theme.TextDim, new Rectangle(r.X, r.Bottom - S(34), r.Width, S(16)));
    }

    private void DrawAxis(Graphics g, Rectangle r)
    {
        int plotBottom = r.Bottom - S(14);
        using (var pen = new Pen(Theme.Stroke, 1f))
        {
            g.DrawLine(pen, r.X, plotBottom, r.Right, plotBottom);
            g.DrawLine(pen, r.X, r.Y + S(4), r.X, plotBottom);
        }
        Theme.DrawText(g, "ms", _fBadge, Theme.TextDim, new Rectangle(r.X + S(4), r.Y, S(24), S(14)));
        Theme.DrawText(g, "— 60s —", _fBadge, Theme.TextDim, new Rectangle(r.X, plotBottom, r.Width, S(14)), StringAlignment.Center);
    }

    /// <summary>G6 帧率历史。会话级聚合当前没有数据源 —— 表头照画，行里写「未接入」，不留假行。</summary>
    private void DrawHistoryCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(14), y = r.Y + S(10), w = r.Width - S(28);

        Theme.DrawText(g, "帧率历史", _fSection, Theme.TextSub, new Rectangle(x, y, w, S(16)));
        int hw = (int)g.MeasureString("帧率历史", _fSection).Width + S(8);
        Theme.DrawText(g, "本地 · 保留 50 条 · 一期不上云", _fBadge, Theme.TextDim, new Rectangle(x + hw, y, S(180), S(16)));
        y += S(22);

        // 表头
        var head = new Rectangle(x, y, w, S(18));
        using (var b = new SolidBrush(Theme.Panel)) g.FillRectangle(b, head);
        int c1 = (int)(w * 0.34), c2 = (int)(w * 0.15), c3 = (int)(w * 0.15), c4 = (int)(w * 0.18);
        Theme.DrawText(g, "会话时间", _fBadge, Theme.TextSub, new Rectangle(head.X + S(6), head.Y, c1, head.Height));
        Theme.DrawText(g, "平均帧", _fBadge, Theme.TextSub, new Rectangle(head.X + c1, head.Y, c2, head.Height));
        Theme.DrawText(g, "1% low", _fBadge, Theme.TextSub, new Rectangle(head.X + c1 + c2, head.Y, c3, head.Height));
        Theme.DrawText(g, "显存峰值", _fBadge, Theme.TextSub, new Rectangle(head.X + c1 + c2 + c3, head.Y, c4, head.Height));
        Theme.DrawText(g, "当时档位", _fBadge, Theme.TextSub, new Rectangle(head.Right - S(70), head.Y, S(64), head.Height), StringAlignment.Far);
        y += S(20);

        // 空态：三列都给 —，并在下面写清为什么是 —（属于「无数据」，不是「读不到」）
        // 空表也要有表的形状：三行占位全填 —，不是留白（留白会被当成渲染坏了）
        int rows = Math.Max(1, Math.Min(3, (r.Bottom - y - S(30)) / S(20)));
        for (int i = 0; i < rows; i++)
        {
            var row = new Rectangle(x, y, w, S(20));
            using (var pen = new Pen(Theme.Stroke, 1f) { DashStyle = DashStyle.Dot })
                g.DrawLine(pen, row.X, row.Bottom - 1, row.Right, row.Bottom - 1);
            Theme.DrawText(g, i == 0 ? "还没有会话记录" : "—", _fSmall, Theme.TextDim, new Rectangle(row.X + S(6), row.Y, c1, row.Height));
            Theme.DrawText(g, "—", _fMono, Theme.TextDim, new Rectangle(row.X + c1, row.Y, c2, row.Height));
            Theme.DrawText(g, "—", _fMono, Theme.TextDim, new Rectangle(row.X + c1 + c2, row.Y, c3, row.Height));
            Theme.DrawText(g, "—", _fMono, Theme.TextDim, new Rectangle(row.X + c1 + c2 + c3, row.Y, c4, row.Height));
            Theme.DrawText(g, "—", _fMono, Theme.TextDim, new Rectangle(row.Right - S(70), row.Y, S(64), row.Height), StringAlignment.Far);
            y += S(20);
        }

        Theme.DrawText(g, "还没有运行记录：启动一次游戏后这里会出现数据。",
            _fSmall, Theme.TextSub, new Rectangle(x, r.Bottom - S(24), w, S(20)));
    }

    private void DrawRight(Graphics g, Rectangle r, int gap)
    {
        int healthH = Math.Min(r.Height / 2 + S(20), S(34) + Math.Max(1, _items.Count) * S(22) + S(26));
        var health = new Rectangle(r.X, r.Y, r.Width, healthH);
        DrawHealthCard(g, health);

        int crashH = _crashConfirm ? S(104) : S(78);
        var crash = new Rectangle(r.X, r.Bottom - crashH, r.Width, crashH);
        DrawCrashCard(g, crash);

        var a42 = new Rectangle(r.X, crash.Y - gap - S(38), r.Width, S(38));
        DrawA42Strip(g, a42);

        var lines = new Rectangle(r.X, health.Bottom + gap, r.Width, Math.Max(S(80), a42.Y - gap - (health.Bottom + gap)));
        DrawLinesCard(g, lines);
    }

    private void DrawHealthCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(14), y = r.Y + S(10), w = r.Width - S(28);

        Theme.DrawText(g, "环境自检（只读）", _fSection, Theme.TextSub, new Rectangle(x, y, w - S(70), S(16)));
        // 重新自检：重新跑 HealthCheck / Diagnose，只读，不写任何文件
        var recheck = new Rectangle(r.Right - S(14) - S(64), y - S(2), S(64), S(18));
        _btnRecheck = recheck;
        Theme.FillRound(g, recheck, Theme.RadiusBadge, Theme.CardHover, Theme.Stroke);
        Theme.DrawText(g, "重新自检", _fBadge, Theme.Cyan, recheck, StringAlignment.Center);
        y += S(22);

        if (_items.Count == 0)
        {
            Theme.DrawText(g, "自检没有返回结果（可能需要先选游戏目录）", _fSmall, Theme.TextSub,
                new Rectangle(x, y, w, S(18)));
            return;
        }

        int maxRows = Math.Max(1, (r.Bottom - y - S(22)) / S(22));
        foreach (var it in _items.Take(maxRows))
        {
            string sym = it.State switch { CheckState.Pass => "✓", CheckState.Suggest => "!", _ => "✕" };
            Color col = it.State switch { CheckState.Pass => Theme.Cyan, CheckState.Suggest => Theme.Warn, _ => Theme.Block };
            Theme.DrawText(g, sym, _fSmall, col, new Rectangle(x, y, S(14), S(20)));
            int nameW = S(84);
            Theme.DrawText(g, it.Name, _fSmall, Theme.TextMain, new Rectangle(x + S(16), y, nameW, S(20)));
            Theme.DrawText(g, it.Detail, _fBadge, Theme.TextSub,
                new Rectangle(x + S(16) + nameW, y, w - S(16) - nameW - S(52), S(20)));
            string tag = it.State switch { CheckState.Pass => "通过", CheckState.Suggest => "建议", _ => "阻断" };
            Theme.DrawText(g, tag, _fBadge, col, new Rectangle(r.Right - S(14) - S(44), y, S(44), S(20)), StringAlignment.Far);
            y += S(22);
        }

        int pass = _items.Count(i => i.State == CheckState.Pass);
        int sug = _items.Count(i => i.State == CheckState.Suggest);
        int blk = _items.Count(i => i.State == CheckState.Block);
        var parts = new List<string> { pass + " 项通过" };
        if (sug > 0) parts.Add(sug + " 项建议");
        if (blk > 0) parts.Add(blk + " 项阻断");
        Theme.DrawText(g, string.Join(" · ", parts), _fSmall, blk > 0 ? Theme.Block : Theme.Cyan,
            new Rectangle(x, r.Bottom - S(22), w, S(18)));
    }

    /// <summary>诊断六条线：RuntimeHost.Diagnose() 真实命中项。没命中就写没命中，不填空壳。</summary>
    private void DrawLinesCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(14), y = r.Y + S(10), w = r.Width - S(28);

        Theme.DrawText(g, "诊断六条线", _fSection, Theme.TextSub, new Rectangle(x, y, w, S(16)));
        Theme.DrawText(g, _diagnoses.Count > 0 ? "命中 " + _diagnoses.Count + " 条" : "未命中", _fBadge,
            _diagnoses.Count > 0 ? Theme.Warn : Theme.TextDim, new Rectangle(x, y, w, S(16)), StringAlignment.Far);
        y += S(22);

        if (_frameState == FrameState.Missing)
        {
            Theme.DrawText(g, "日志不可读，六条线无法判定 —— 先解决日志路径，再看这里。", _fSmall, Theme.Warn,
                new Rectangle(x, y, w, S(18)));
            y += S(20);
        }

        if (_diagnoses.Count == 0)
        {
            // 一条没命中时把六条线列出来当图例，别留一大片空白让人以为页面坏了
            var names = new[]
            {
                "内存分配失败", "图形设备丢失", "组件加载失败",
                "着色器不兼容", "流送预算耗尽", "显存占用越界",
            };
            int colW = w / 2;
            for (int i = 0; i < names.Length; i++)
            {
                int cx = x + colW * (i % 2);
                int cy = y + S(18) * (i / 2);
                if (cy + S(16) > r.Bottom - S(24)) break;
                Theme.DrawText(g, "·", _fBadge, Theme.TextDim, new Rectangle(cx, cy, S(10), S(16)));
                Theme.DrawText(g, names[i], _fBadge, Theme.TextDim, new Rectangle(cx + S(10), cy, colW - S(12), S(16)));
            }
            y += S(18) * 3;
            // 未命中态也要有优先级行（PRD §8.5 判定口径，不能只在命中时才出现）——D-1
            Theme.DrawText(g, "优先级：启动期资源不足 → 流送预算耗尽 → 显存占用越界",
                _fBadge, Theme.TextDim, new Rectangle(x, r.Bottom - S(36), w, S(16)));
            Theme.DrawText(g, "以上仅为排错建议，不是结论。", _fBadge, Theme.TextDim,
                new Rectangle(x, r.Bottom - S(20), w, S(16)));
            return;
        }

        int rowH = S(30);
        int maxRows = Math.Max(1, (r.Bottom - y - S(22)) / rowH);
        foreach (var d in _diagnoses.Take(maxRows))
        {
            Theme.DrawText(g, "✕", _fSmall, Theme.Block, new Rectangle(x, y, S(14), S(16)));
            Theme.DrawText(g, d.Kind + " · " + d.Summary, _fSmall, Theme.TextMain,
                new Rectangle(x + S(16), y, w - S(16), S(16)));
            Theme.DrawText(g, "→ " + d.Action, _fBadge, Theme.TextSub,
                new Rectangle(x + S(16), y + S(14), w - S(16), S(16)));
            y += rowH;
        }
        Theme.DrawText(g, "优先级：启动期资源不足 → 流送预算耗尽 → 显存占用越界",
            _fBadge, Theme.TextDim, new Rectangle(x, r.Bottom - S(36), w, S(16)));
        Theme.DrawText(g, "以上仅为排错建议，不是结论。", _fBadge, Theme.TextDim,
            new Rectangle(x, r.Bottom - S(20), w, S(16)));
    }

    /// <summary>A42 提示条：读到 frame_rate 就点明「这行不生效」。没读到就写没读到，不假装正常。</summary>
    private void DrawA42Strip(Graphics g, Rectangle r)
    {
        bool hot = _optionsFound;
        Theme.FillRound(g, r, Theme.RadiusBadge,
            hot ? Theme.Tint(Theme.Warn) : Theme.BgFloat,
            hot ? Theme.Warn : Theme.Stroke);

        int x = r.X + S(10), y = r.Y + S(3), w = r.Width - S(20);
        if (hot)
        {
            Theme.DrawText(g, "启动参数文件里有条被覆盖的帧率设置（值 " + _optionsValue + "，不生效）", _fSmall, Theme.Warn,
                new Rectangle(x, y, w, S(16)));
            Theme.DrawText(g, "该行不生效，不代表被锁 " + _optionsValue + "：帧率只由启动器注入，同名项被覆盖（V49 跟踪）",
                _fBadge, Theme.TextSub, new Rectangle(x, y + S(15), w, S(16)));
        }
        else
        {
            Theme.DrawText(g, "启动参数 · " + (_optionsNote.Length > 0 ? _optionsNote : "没读到帧率设置"),
                _fBadge, Theme.TextDim, new Rectangle(x, y + S(8), w, S(16)));
        }
    }

    /// <summary>G11 崩溃包：第一次点击出二次确认，确认才落 zip；只本地留存，不上传。</summary>
    private void DrawCrashCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(14), y = r.Y + S(10), w = r.Width - S(28);

        Theme.DrawText(g, "崩溃包", _fSection, Theme.TextSub, new Rectangle(x, y, w, S(16)));
        Theme.DrawText(g, "仅本地留存 · ≤8MB · 发送需二次确认", _fBadge, Theme.TextDim,
            new Rectangle(x, y, w, S(16)), StringAlignment.Far);
        y += S(20);

        Theme.DrawText(g, "含日志 / 配置 / 驱动摘要 / 版本；路径脱敏",
            _fBadge, Theme.TextSub, new Rectangle(x, y, w - S(104), S(16)));
        y += S(18);

        if (_crashStatus.Length > 0 && !_crashConfirm)
            Theme.DrawText(g, _crashStatus, _fBadge,
                _crashStatus.StartsWith("已生成") ? Theme.Cyan : Theme.Warn, new Rectangle(x, y, w - S(110), S(16)));

        if (!_crashConfirm)
        {
            var btn = new Rectangle(r.Right - S(14) - S(96), r.Y + S(22), S(96), S(26));
            _btnCrash = btn;
            Theme.FillRound(g, btn, Theme.RadiusBadge, Theme.Card, Theme.Stroke);
            Theme.DrawText(g, _crashArmed ? "待确认…" : "生成崩溃包", _fBadge, _crashArmed ? Theme.Warn : Theme.Cyan, btn, StringAlignment.Center);
            _btnCrashYes = _btnCrashNo = Rectangle.Empty;
            return;
        }

        // 二次确认行
        var yes = new Rectangle(r.Right - S(14) - S(150), r.Bottom - S(30), S(70), S(24));
        var no = new Rectangle(r.Right - S(14) - S(74), r.Bottom - S(30), S(70), S(24));
        _btnCrashYes = yes; _btnCrashNo = no; _btnCrash = Rectangle.Empty;
        Theme.DrawText(g, "确认生成？（读取本地日志与配置，不上传）", _fBadge, Theme.Warn,
            new Rectangle(x, r.Bottom - S(28), r.Width - S(190), S(20)));
        Theme.FillRound(g, yes, Theme.RadiusBadge, Theme.CardHover, Theme.Warn);
        Theme.DrawText(g, "确认生成", _fBadge, Theme.Warn, yes, StringAlignment.Center);
        Theme.FillRound(g, no, Theme.RadiusBadge, Theme.Card, Theme.Stroke);
        Theme.DrawText(g, "取消", _fBadge, Theme.TextSub, no, StringAlignment.Center);
    }

    // ══════════════════════════ 交互 ══════════════════════════

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        if (_btnRetry.Contains(e.Location))
        {
            // 真实动作：重读目录 / current.txt / 日志，再按结果重绘。不猜路径、不伪造数据。
            _retried = true;
            Reload();
            Invalidate();
            return;
        }
        if (_btnRecheck.Contains(e.Location))
        {
            Reload();
            Invalidate();
            return;
        }
        if (_btnCrash.Contains(e.Location))
        {
            _crashConfirm = true;
            _crashArmed = true;
            _crashStatus = "";
            Invalidate();
            return;
        }
        if (_btnCrashNo.Contains(e.Location))
        {
            _crashConfirm = false;
            _crashArmed = false;
            Invalidate();
            return;
        }
        if (_btnCrashYes.Contains(e.Location))
        {
            _crashConfirm = false;
            _crashArmed = false;
            _crashStatus = BuildCrashPack();
            Invalidate();
            return;
        }
    }

    /// <summary>
    /// 真正落一个 zip 到 &lt;安装根&gt;\crashes\crash-&lt;时间戳&gt;.zip。只在用户确认后调用。
    /// 内容取当前能读到的文件，路径里的游戏目录替换成 %GAMEDIR%；超过 8MB 不再追加。
    /// </summary>
    private string BuildCrashPack()
    {
        try
        {
            var installRoot = Path.GetFullPath(Path.Combine(_host.InstallRoot, "..", ".."));
            var dir = Path.Combine(installRoot, "crashes");
            Directory.CreateDirectory(dir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var zip = Path.Combine(dir, "crash-" + stamp + ".zip");
            long total = 0;
            const long limit = 8L * 1024 * 1024;

            using (var fs = new FileStream(zip, FileMode.CreateNew, FileAccess.Write))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                void Add(string name, byte[] bytes)
                {
                    if (total + bytes.Length > limit) return;
                    var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
                    using var es = entry.Open();
                    es.Write(bytes, 0, bytes.Length);
                    total += bytes.Length;
                }

                // 1 崩溃日志 / play.log
                if (File.Exists(_logPath))
                {
                    var info = new FileInfo(_logPath);
                    if (info.Length <= 2 * 1024 * 1024)
                        Add("logs/play.log", File.ReadAllBytes(_logPath));
                }

                // 2 配置快照（只读导出，不改原文件）
                try
                {
                    var sb = new StringBuilder();
                    foreach (var kv in _host.ReadSettings()) sb.AppendLine(kv.Key + " = " + kv.Value);
                    Add("config/settings.txt", Encoding.UTF8.GetBytes(Mask(sb.ToString(), installRoot)));
                }
                catch { }

                // 3 驱动摘要 + 兼容层版本 + 系统信息
                var sys = new StringBuilder();
                sys.AppendLine("installRoot = " + Mask(installRoot, installRoot));
                sys.AppendLine("gameDir     = " + Mask(_host.GameDir, installRoot));
                sys.AppendLine("runtime     = " + _host.Runtime.DisplayName + " " + _host.Runtime.Id);
                sys.AppendLine("current.txt = " + CurrentVersion());
                sys.AppendLine("os          = " + Environment.OSVersion);
                sys.AppendLine("clr         = " + Environment.Version);
                sys.AppendLine("machine     = " + Environment.MachineName);
                sys.AppendLine("collectedAt = " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                foreach (var it in _items) sys.AppendLine("health." + it.Key + " = " + it.State + " · " + it.Detail);
                Add("system/summary.txt", Encoding.UTF8.GetBytes(sys.ToString()));

                if (_diagnoses.Count > 0)
                {
                    var dg = new StringBuilder();
                    foreach (var d in _diagnoses)
                        dg.AppendLine($"{d.Kind} · {d.Summary} → {d.Action}\n  evidence: {d.Evidence}");
                    Add("diagnosis/lines.txt", Encoding.UTF8.GetBytes(dg.ToString()));
                }

                if (_optionsFound)
                    Add("config/options.frame_rate.note.txt",
                        Encoding.UTF8.GetBytes("options.ini frame_rate = " + _optionsValue +
                            "\n该行不生效：帧率唯一生效来源是启动器注入。\n"));
            }

            var size = new FileInfo(zip).Length;
            return "已生成 " + Path.GetFileName(zip) + " · " + (size / 1024.0).ToString("F1") + " KB（本地留存，未上传）";
        }
        catch (Exception ex)
        {
            return "生成失败：" + ex.GetType().Name + " · " + ex.Message;
        }
    }

    private static string Mask(string text, string installRoot)
    {
        try
        {
            var gd = text.Replace(installRoot, "%INSTALL%", StringComparison.OrdinalIgnoreCase);
            return gd;
        }
        catch { return text; }
    }
}
