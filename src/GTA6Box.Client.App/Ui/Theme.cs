using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace GTA6Box.Client.App.Ui;

/// <summary>
/// v3 定稿视觉基线（深紫底 · 粉青双色相 · 主操作渐变 · 三层径向流光）。
/// 依据：gta6box/output/d-v3-{启动台,资源,性能,诊断,更新}.html 与 shots/d-v3-*.png（老板已点头的定稿）。
/// 定稿图优先于坐标拆解文档；本文件是唯一的颜色/圆角/字体/渐变来源，页面不得自带色值。
/// </summary>
public static class Theme
{
    // ── 1. 颜色（d-v3 :root 逐条对齐）──────────────────────────
    public static readonly Color Bg = ColorTranslator.FromHtml("#190D2C");        // --bg
    public static readonly Color Rail = ColorTranslator.FromHtml("#221238");      // --rail
    public static readonly Color Panel = ColorTranslator.FromHtml("#2A1745");     // --panel
    /// <summary>--card: rgba(40,18,50,.60)（叠在 bg 上）</summary>
    public static readonly Color Card = Color.FromArgb(153, 40, 18, 50);
    /// <summary>--card2: rgba(56,24,62,.38)（卡片渐变的下止点）</summary>
    public static readonly Color Card2 = Color.FromArgb(97, 56, 24, 62);
    public static readonly Color BgFloat = Panel;                                  // 悬停/浮层底
    public static readonly Color CardHover = Color.FromArgb(190, 56, 24, 62);

    public static readonly Color Stroke = ColorTranslator.FromHtml("#4A2F6B");    // --line
    /// <summary>--line-soft: rgba(122,80,160,.28)（行分隔、卡内分隔）</summary>
    public static readonly Color SoftLine = Color.FromArgb(71, 122, 80, 160);
    public static readonly Color LineStrong = ColorTranslator.FromHtml("#5A3C8F");

    public static readonly Color TextMain = ColorTranslator.FromHtml("#FBF6FF");  // --ink
    public static readonly Color TextSub = ColorTranslator.FromHtml("#CFBFE8");   // --ink2
    public static readonly Color TextDim = ColorTranslator.FromHtml("#A794BE");   // --ink3
    public static readonly Color TextDisabled = ColorTranslator.FromHtml("#8E7BA6");

    public static readonly Color Accent = ColorTranslator.FromHtml("#FF2D95");    // --pink：主操作/选中
    public static readonly Color OnAccent = Color.FromArgb(255, 255, 255, 255);   // 粉底上白字
    public static readonly Color Pink = Accent;

    /// <summary>--data: 数据数值、状态点（青只给数据，不给主操作）</summary>
    public static readonly Color Cyan = ColorTranslator.FromHtml("#29E0FF");
    public static readonly Color Data = Cyan;

    public static readonly Color Warn = ColorTranslator.FromHtml("#FFD23F");      // --warn：建议/服务端
    public static readonly Color Block = ColorTranslator.FromHtml("#FF3860");     // --danger：阻断/失败
    public static readonly Color Brass = Warn;

    public static readonly Color Disabled = Color.FromArgb(120, 20, 12, 32);
    public static readonly Color DisabledBtnBg = Color.FromArgb(110, 52, 28, 72);
    public static readonly Color DisabledText = TextDisabled;
    public static readonly Color DisabledStroke = SoftLine;

    public static readonly Color RowAlt = Color.FromArgb(60, 56, 24, 62);

    // ── 2. 字体（px→pt 保持既有行高不跳）──────────────────────
    public static readonly Font FontTitle = new("Microsoft YaHei UI", 10.5f, FontStyle.Bold);   // 14px/700
    public static readonly Font FontSection = new("Microsoft YaHei UI", 8.25f, FontStyle.Regular); // 11px
    public static readonly Font FontBody = new("Microsoft YaHei UI", 9.75f, FontStyle.Regular);  // 13px
    public static readonly Font FontSmall = new("Microsoft YaHei UI", 8.25f, FontStyle.Regular); // 11px
    public static readonly Font FontBadge = new("Microsoft YaHei UI", 7.5f, FontStyle.Regular);  // 10px
    public static readonly Font FontMono = new("Consolas", 9f, FontStyle.Regular);               // 12px

    // ── 3. 圆角（定稿逐项取值；页面只能引用这些常量）────────────
    public const int RadiusWin = 10;        // .win
    public const int RadiusPanel = 8;       // --r-panel（卡片、结论条、草稿条）
    public const int RadiusCtrl = 6;        // 输入/次按钮（.adv .btn-ghost .btn-mini）
    public const int RadiusBadge = 5;       // 裁决：徽标统一 5（--r-badge 改值不改名）
    public const int RadiusBadgeTight = 5;  // .bdg（黄徽标）
    public const int RadiusDomainIcon = 7;  // .dom .ico
    public const int RadiusPill = 11;       // --r-ctrl（值胶囊）
    public const int RadiusBtnMain = 12;    // 裁决：主按钮五页统一 12
    public const int RadiusBtnWrite = 12;   // 裁决：主按钮五页统一 12
    public const int RadiusBtnApply = 12;   // 裁决：主按钮五页统一 12
    public const int RadiusCmdBar = 20;     // .cmdbar / .pill-v

    // ── 4. 度量 ───────────────────────────────────────────────
    public const int TopBarH = 42;
    public const int RailW = 57;
    public const int TabBarH = 34;
    public const int TrackH = 34;
    /// <summary>参数表行高：1280 档 64 / 1080 档 56（d-v3 --row-h + @media）。</summary>
    public const int RowH = 64;
    public const int RowHCompact = 56;
    public const int NavH = 34;

    // ── 5. 渐变 ───────────────────────────────────────────────
    /// <summary>--grad-main: linear-gradient(96deg,#7E2A7F,#D9459F 46%,#E85BA8 54%,#A8338C)</summary>
    public static LinearGradientBrush GradMain(Rectangle r)
    {
        // 裁决 4：五页统一 90deg 三段（坐标文档：左 #C2479E → 右 #8E2FA8，中点为插值）
        var b = new LinearGradientBrush(r, ColorTranslator.FromHtml("#C2479E"), ColorTranslator.FromHtml("#8E2FA8"), 0f);
        b.InterpolationColors = new ColorBlend
        {
            Colors = new[]
            {
                ColorTranslator.FromHtml("#C2479E"),
                ColorTranslator.FromHtml("#A93AA5"),
                ColorTranslator.FromHtml("#8E2FA8"),
            },
            Positions = new[] { 0f, 0.55f, 1f },
        };
        return b;
    }

    /// <summary>--grad-logo: linear-gradient(135deg,#FF2D95,#8E2FA8)（顶栏品牌块）</summary>
    public static LinearGradientBrush GradLogo(Rectangle r)
        => new(r, ColorTranslator.FromHtml("#FF2D95"), ColorTranslator.FromHtml("#8E2FA8"), 45f);

    /// <summary>域图标选中态：linear-gradient(135deg,#FF2D95,#8E2FA8)</summary>
    public static LinearGradientBrush GradDomain(Rectangle r) => GradLogo(r);

    /// <summary>结论条底：linear-gradient(90deg, 粉 .16 → 粉 .03 60% → 卡底 .4)</summary>
    public static LinearGradientBrush GradHeadline(Rectangle r)
    {
        var b = new LinearGradientBrush(r, Color.FromArgb(41, 255, 45, 149), Color.FromArgb(102, 52, 22, 58), 0f);
        b.InterpolationColors = new ColorBlend
        {
            Colors = new[]
            {
                Color.FromArgb(41, 255, 45, 149),
                Color.FromArgb(8, 255, 45, 149),
                Color.FromArgb(102, 52, 22, 58),
            },
            Positions = new[] { 0f, 0.60f, 1f },
        };
        return b;
    }

    /// <summary>草稿条底：linear-gradient(90deg, 粉 .16 → 卡底 .35)</summary>
    public static LinearGradientBrush GradDraft(Rectangle r)
    {
        var b = new LinearGradientBrush(r, Color.FromArgb(41, 255, 45, 149), Color.FromArgb(89, 52, 22, 58), 0f);
        b.InterpolationColors = new ColorBlend
        {
            Colors = new[] { Color.FromArgb(41, 255, 45, 149), Color.FromArgb(89, 52, 22, 58) },
            Positions = new[] { 0f, 1f },
        };
        return b;
    }

    /// <summary>--grad-bar: linear-gradient(90deg,#C13C93,#FF2D95 60%,#FF6FB4)（进度条）</summary>
    public static LinearGradientBrush GradBar(Rectangle r)
    {
        var b = new LinearGradientBrush(r, ColorTranslator.FromHtml("#C13C93"), ColorTranslator.FromHtml("#FF6FB4"), 0f);
        b.InterpolationColors = new ColorBlend
        {
            Colors = new[]
            {
                ColorTranslator.FromHtml("#C13C93"),
                ColorTranslator.FromHtml("#FF2D95"),
                ColorTranslator.FromHtml("#FF6FB4"),
            },
            Positions = new[] { 0f, 0.60f, 1f },
        };
        return b;
    }

    /// <summary>轨道栏：linear-gradient(180deg,#24102F,#180A22)</summary>
    public static LinearGradientBrush GradRail(Rectangle r)
        => new(r, ColorTranslator.FromHtml("#24102F"), ColorTranslator.FromHtml("#180A22"), 90f);

    // ── 6. 形状工具 ───────────────────────────────────────────
    public static GraphicsPath Round(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>主操作刷子：粉紫四段渐变（v3 唯一允许大面积渐变的部位之一）。</summary>
    public static Brush PrimaryBrush(Rectangle r) => GradMain(r);

    public static void FillRound(Graphics g, Rectangle r, int radius, Color fill, Color? stroke = null)
    {
        using var path = Round(r, radius);
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, path);
        if (stroke is { } s)
        {
            using var pen = new Pen(s, 1f);
            g.DrawPath(pen, path);
        }
    }

    /// <summary>卡片：card→card2 竖向渐变 + 1px --line + 柔和外阴影（无玻璃高光、无内描边）。</summary>
    public static void DrawGlassCard(Graphics g, Rectangle r, int radius)
    {
        // 外阴影：0 10px 30px rgba(10,3,18,.35)，用 3 层递减近似
        for (int i = 3; i >= 1; i--)
        {
            var sh = new Rectangle(r.X - i, r.Y + i * 2, r.Width + i * 2, r.Height + i * 2);
            using var sp = Round(sh, radius + i);
            using var sb = new SolidBrush(Color.FromArgb(24, 10, 3, 18));
            g.FillPath(sb, sp);
        }
        using var path = Round(r, radius);
        using (var fill = new LinearGradientBrush(r, Card, Card2, 90f)) g.FillPath(fill, path);
        using (var pen = new Pen(Stroke, 1f)) g.DrawPath(pen, path);
    }

    /// <summary>
    /// 背景：--bg + 三层径向流光（粉/洋红/紫，边缘透明无硬边）+ 42s 缓动漂移（缩放 1→1.05）。
    /// <paramref name="phase"/> 0..1 为动画相位；系统「减少动态效果」时传 0（静态定格）。
    /// </summary>
    public static void DrawAmbient(Graphics g, Rectangle area) => DrawAmbient(g, area, 0f);

    public static void DrawAmbient(Graphics g, Rectangle area, float phase)
    {
        using (var b = new SolidBrush(Bg)) g.FillRectangle(b, area);

        double wave = Math.Sin(Math.PI * Math.Clamp(phase, 0f, 1f));   // 0→1→0
        float scale = 1f + 0.05f * (float)wave;
        float dx = -0.018f * area.Width * (float)wave;
        float dy = 0.014f * area.Height * (float)wave;

        // 三层径向：18%/6% 粉、86%/94% 洋红、58%/46% 紫
        Glow(g, area, 0.18f, 0.06f, 760, 540, Color.FromArgb(87, 255, 45, 149), scale, dx, dy);
        Glow(g, area, 0.86f, 0.94f, 700, 500, Color.FromArgb(82, 186, 58, 152), scale, dx, dy);
        Glow(g, area, 0.58f, 0.46f, 920, 620, Color.FromArgb(56, 134, 44, 178), scale, dx, dy);
    }

    private static void Glow(Graphics g, Rectangle area, float cx, float cy, int rw, int rh, Color color,
        float scale, float dx, float dy)
    {
        int w = (int)(rw * scale), h = (int)(rh * scale);
        int x = (int)(area.X + area.Width * cx - w / 2f + dx);
        int y = (int)(area.Y + area.Height * cy - h / 2f + dy);
        var r = new Rectangle(x, y, w, h);
        using var path = new GraphicsPath();
        path.AddEllipse(r);
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = color,
            SurroundColors = new[] { Color.FromArgb(0, color) },
            FocusScales = new PointF(0.05f, 0.05f),
        };
        g.FillPath(brush, path);
    }

    /// <summary>
    /// 波形：粉色渐隐填充（.34 → 0）+ 2px 粉线（轻微发光，不超出定稿）。
    /// <paramref name="points"/> 为按 x 递增的上沿点；填充自动落到 <paramref name="r"/>.Bottom。
    /// </summary>
    public static void DrawWave(Graphics g, Rectangle r, IReadOnlyList<Point> points,
        Color line, float lineWidth = 2f, bool fill = true)
    {
        if (points.Count < 2) return;

        if (fill)
        {
            using var area = new GraphicsPath();
            area.AddLines(points.ToArray());
            area.AddLine(points[^1].X, points[^1].Y, r.Right, r.Bottom);
            area.AddLine(r.Right, r.Bottom, r.Left, r.Bottom);
            area.CloseFigure();
            using var fb = new LinearGradientBrush(
                new Rectangle(r.X, r.Y, r.Width, Math.Max(1, r.Height)),
                Color.FromArgb(87, line), Color.FromArgb(0, line), 90f);
            g.FillPath(fb, area);
        }

        using var glow = new Pen(Color.FromArgb(56, line), lineWidth + 3f);
        using (var gp = new GraphicsPath())
        {
            gp.AddLines(points.ToArray());
            g.DrawPath(glow, gp);
        }
        using var pen = new Pen(line, lineWidth) { LineJoin = LineJoin.Round };
        using var lp = new GraphicsPath();
        lp.AddLines(points.ToArray());
        g.DrawPath(pen, lp);
    }

    public static void DrawText(Graphics g, string text, Font font, Color color, Rectangle r,
        StringAlignment align = StringAlignment.Near, StringAlignment line = StringAlignment.Center)
    {
        using var brush = new SolidBrush(color);
        using var fmt = new StringFormat
        {
            Alignment = align,
            LineAlignment = line,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        g.DrawString(text, font, brush, r, fmt);
    }

    /// <summary>8% 同色底：徽标底、内联提示条底（v3 沿用）。</summary>
    public static Color Tint(Color c) => Color.FromArgb(20, c);

    /// <summary>同色 1px 描边：徽标、提示条边框（v3 沿用）。</summary>
    public static Color TintLine(Color c) => Color.FromArgb(140, c);

    // ── 7. 系统「减少动态效果」────────────────────────────────
    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out bool pvParam, uint fWinIni);

    /// <summary>系统是否允许动效（关掉「动画效果/减少动态效果」时为 false → 流光定格）。</summary>
    public static bool AnimationsEnabled()
    {
        try
        {
            if (SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out bool on, 0)) return on;
        }
        catch { }
        return true;
    }
}
