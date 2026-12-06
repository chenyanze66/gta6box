using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace GTA6Box.Client.App;

/// <summary>圆角 + 半透明 + 光晕的"液态玻璃"绘制工具。</summary>
public static class GlassArt
{
    public static Bitmap? Wallpaper(int w, int h) => Glass.Wallpaper(w, h);
}

public static class Glass
{
    /// <summary>左上 / 右下 45° 切角，更硬核。</summary>
    public static GraphicsPath Cut(Rectangle r, int cut)
    {
        var p = new GraphicsPath();
        p.AddLine(r.X + cut, r.Y, r.Right, r.Y);
        p.AddLine(r.Right, r.Y, r.Right, r.Bottom - cut);
        p.AddLine(r.Right, r.Bottom - cut, r.Right - cut, r.Bottom);
        p.AddLine(r.Right - cut, r.Bottom, r.X, r.Bottom);
        p.AddLine(r.X, r.Bottom, r.X, r.Y + cut);
        p.CloseFigure();
        return p;
    }

    public static GraphicsPath Round(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        if (radius <= 0) { p.AddRectangle(r); return p; }
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>一块玻璃面板：半透明白填充 + 1px 亮边 + 顶部高光。</summary>
    public static void DrawGlass(Graphics g, Rectangle r, int radius, int alpha = 26, bool highlight = true,
        bool dark = true, bool brackets = false, int cut = 0)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // 1) 外发光（让卡片"浮"在壁纸上）
        for (var i = 5; i >= 1; i--)
        {
            var outer = new Rectangle(r.X - i, r.Y - i + 1, r.Width + i * 2, r.Height + i * 2);
            using var glowPath = Round(outer, radius + i);
            using var glowPen = new Pen(Color.FromArgb(10 + i * 2, 0, 0, 0), 2f);
            g.DrawPath(glowPen, glowPath);
        }

        // 2) 卡面：接近实心的深蓝，只透一点点底图
        var body = dark ? 215 : 90;
        using (var path = cut > 0 ? Cut(r, cut) : Round(r, radius))
        using (var fill = new LinearGradientBrush(r,
                   Color.FromArgb(body, 19, 27, 44), Color.FromArgb(body, 12, 18, 31), 90f))
        {
            g.FillPath(fill, path);
        }

        // 3) 顶部内阴影，制造厚度
        using (var path = cut > 0 ? Cut(r, cut) : Round(r, radius))
        {
            g.SetClip(path);
            var band = new Rectangle(r.X, r.Y, r.Width, Math.Min(18, r.Height / 3));
            using var shade = new LinearGradientBrush(band, Color.FromArgb(60, 0, 0, 0),
                Color.FromArgb(0, 0, 0, 0), 90f);
            g.FillRectangle(shade, band);
            g.ResetClip();
        }

        // 4) 边框：四边等粗，避免上边看起来比下边厚
        using (var path = cut > 0 ? Cut(r, cut) : Round(r, radius))
        {
            using var pen = new Pen(Color.FromArgb(84, 255, 255, 255), 1f);
            g.DrawPath(pen, path);
        }

        // 5) 四角 HUD 括号
        if (brackets)
        {
            using var acc = new Pen(Color.FromArgb(120, 34, 211, 238), 1.6f);
            const int len = 14;
            const int inset = 6;
            // 左上
            g.DrawLine(acc, r.X + inset, r.Y + inset, r.X + inset + len, r.Y + inset);
            g.DrawLine(acc, r.X + inset, r.Y + inset, r.X + inset, r.Y + inset + len);
            // 右上
            g.DrawLine(acc, r.Right - inset, r.Y + inset, r.Right - inset - len, r.Y + inset);
            g.DrawLine(acc, r.Right - inset, r.Y + inset, r.Right - inset, r.Y + inset + len);
            // 左下
            g.DrawLine(acc, r.X + inset, r.Bottom - inset, r.X + inset + len, r.Bottom - inset);
            g.DrawLine(acc, r.X + inset, r.Bottom - inset, r.X + inset, r.Bottom - inset - len);
            // 右下
            g.DrawLine(acc, r.Right - inset, r.Bottom - inset, r.Right - inset - len, r.Bottom - inset);
            g.DrawLine(acc, r.Right - inset, r.Bottom - inset, r.Right - inset, r.Bottom - inset - len);
        }
    }

    /// <summary>取内嵌壁纸，按目标比例裁切铺满。</summary>
    public static Bitmap? Wallpaper(int w, int h)
    {
        var src = Wallpaper();
        if (src is null || w <= 0 || h <= 0) return null;
        var bmp = new Bitmap(w, h);
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var scale = Math.Max((double)w / src.Width, (double)h / src.Height);
        var sw = (int)(w / scale); var sh = (int)(h / scale);
        // 纵向取景：压到人脸所在的下半部分（0 = 顶，1 = 底）
        var sx = (src.Width - sw) / 2;
        var sy = (int)((src.Height - sh) * 0.58);
        g.DrawImage(src, new Rectangle(0, 0, w, h), new Rectangle(sx, sy, sw, sh), GraphicsUnit.Pixel);
        return bmp;
    }

    private static Bitmap? _wall;

    private static Bitmap? Wallpaper()
    {
        if (_wall is not null) return _wall;
        try
        {
            using var s = typeof(Glass).Assembly.GetManifestResourceStream("GTA6Box.Panel.bg.jpg");
            if (s is null) return null;
            _wall = new Bitmap(s);
        }
        catch { }
        return _wall;
    }

    /// <summary>背景：品牌画面 + 压暗渐变（图没加载到就退回纯色渐变）。</summary>
    public static void DrawBackdrop(Graphics g, Size size)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var wall = Wallpaper();
        if (wall is not null)
        {
            g.DrawImage(wall, new Rectangle(0, 0, size.Width, size.Height));
            // 上深下深的压暗，保证白色文字和卡片有对比
            using (var scrim = new LinearGradientBrush(new Rectangle(0, 0, size.Width, size.Height),
                       Color.FromArgb(96, 6, 10, 20), Color.FromArgb(150, 6, 10, 20), 90f))
            {
                g.FillRectangle(scrim, 0, 0, size.Width, size.Height);
            }
            using (var side = new LinearGradientBrush(new Rectangle(0, 0, size.Width, size.Height),
                       Color.FromArgb(70, 4, 8, 16), Color.FromArgb(0, 4, 8, 16), 0f))
            {
                g.FillRectangle(side, 0, 0, size.Width, size.Height);
            }

            // 科技感网格：48px 细线，极低透明度
            using (var grid = new Pen(Color.FromArgb(16, 120, 220, 255), 1f))
            {
                for (var x = 0; x < size.Width; x += 48) g.DrawLine(grid, x, 0, x, size.Height);
                for (var y = 0; y < size.Height; y += 48) g.DrawLine(grid, 0, y, size.Width, y);
            }
            // 扫描线：每 3px 一条 4% 黑线，制造 CRT 质感
            using (var scan = new Pen(Color.FromArgb(14, 0, 0, 0), 1f))
            {
                for (var y = 0; y < size.Height; y += 3) g.DrawLine(scan, 0, y, size.Width, y);
            }
            return;
        }
        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, size.Width, size.Height),
                   Color.FromArgb(18, 32, 58), Color.FromArgb(6, 10, 20), 60f))
        {
            g.FillRectangle(bg, 0, 0, size.Width, size.Height);
        }
        Glow(g, new Point((int)(size.Width * 0.18), (int)(size.Height * 0.12)), (int)(size.Width * 0.55),
            Color.FromArgb(70, 34, 211, 238));
        Glow(g, new Point((int)(size.Width * 0.92), (int)(size.Height * 0.85)), (int)(size.Width * 0.6),
            Color.FromArgb(60, 59, 130, 246));
    }

    private static void Glow(Graphics g, Point center, int radius, Color color)
    {
        var r = new Rectangle(center.X - radius, center.Y - radius, radius * 2, radius * 2);
        using var path = new GraphicsPath();
        path.AddEllipse(r);
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = color,
            SurroundColors = new[] { Color.FromArgb(0, color) },
        };
        g.FillEllipse(brush, r);
    }
}

/// <summary>无边框圆角窗体：自己画背景，右上角画最小化/关闭，可拖动。</summary>
public class GlassForm : Form
{
    private bool _dragging;
    private Point _dragStart;

    public GlassForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        StartPosition = FormStartPosition.CenterScreen;
        Font = Theme.UiFont;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        ApplyRound();
    }

    private void ApplyRound()
    {
        if (WindowState == FormWindowState.Minimized || Width <= 0 || Height <= 0) return;
        try
        {
            var h = CreateRoundRectRgn(0, 0, Width + 1, Height + 1, 18, 18);
            Region = System.Drawing.Region.FromHrgn(h);
            DeleteObject(h);
        }
        catch { }
    }

    /// <summary>true 时不用壁纸，只铺底色（对话框用）。</summary>
    public bool SolidBackdrop { get; set; }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (SolidBackdrop)
        {
            e.Graphics.Clear(Theme.BgSoft);
        }
        else
        {
            Glass.DrawBackdrop(e.Graphics, ClientSize);
            DrawCaptionButtons(e.Graphics);
        }
        base.OnPaint(e);
    }

    /// <summary>右上角的最小化 / 关闭：画在窗体上，任何覆盖顶部的控件也要调用它。</summary>
    public void DrawCaptionButtons(Graphics g)
    {
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        // 按钮底：一块半透明深色底，保证在任何画面上都看得见
        var chip = new Rectangle(Width - 78, 10, 64, 26);
        var cy = chip.Y + chip.Height / 2;

        using (var path = Glass.Round(chip, 6))
        using (var fill = new SolidBrush(Color.FromArgb(96, 6, 9, 13)))
        {
            g.FillPath(fill, path);
            using var border = new Pen(Color.FromArgb(40, 255, 255, 255), 1f);
            g.DrawPath(border, path);
        }

        // 最小化
        using (var pen = new Pen(Color.FromArgb(210, 226, 232, 242), 1.4f))
            g.DrawLine(pen, Width - 64, cy + 1, Width - 52, cy + 1);
        // 关闭
        var cx = Width - 27;
        using (var pen = new Pen(Color.FromArgb(230, 240, 244, 250), 1.5f))
        {
            g.DrawLine(pen, cx - 5, cy - 5, cx + 5, cy + 5);
            g.DrawLine(pen, cx + 5, cy - 5, cx - 5, cy + 5);
        }
    }

    /// <summary>开始拖动窗体（供覆盖顶部的控件转发）。</summary>
    public void DragWindow() => _dragging = true;

    /// <summary>命中测试：返回 true 表示已被标题栏按钮处理。</summary>
    public bool HitCaption(Point p)
    {
        if (p.Y > 40) return false;
        if (p.X > Width - 40) { Close(); return true; }
        if (p.X > Width - 74) { WindowState = FormWindowState.Minimized; return true; }
        return false;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (HitCaption(e.Location)) return;
        _dragging = true;
        _dragStart = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging) Location = new Point(Location.X + e.X - _dragStart.X, Location.Y + e.Y - _dragStart.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _dragging = false;
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
}

/// <summary>玻璃卡片：圆角半透明底板，可以往里放控件。</summary>
public sealed class GlassCard : Panel
{
    public int Radius { get; set; } = 14;
    public int Alpha { get; set; } = 70;
    public bool Brackets { get; set; }
    public int Cut { get; set; }
    public bool BorderOnly { get; set; }

    public GlassCard()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        DoubleBuffered = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (BorderOnly)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var fill = new SolidBrush(Color.FromArgb(12, 15, 19));
            using var path = Glass.Round(new Rectangle(0, 0, Width - 1, Height - 1), Radius);
            g.FillPath(fill, path);
            using var pen = new Pen(Theme.Line, 1f);
            g.DrawPath(pen, path);
            return;
        }
        Glass.DrawGlass(e.Graphics, new Rectangle(0, 0, Width - 1, Height - 1), Radius, Alpha, true, true, Brackets, Cut);
    }
}

/// <summary>自绘日志面板：没有原生滚动条的白色条，滚轮/拖动都自己处理。</summary>
public sealed class LogView : Control
{
    private string[] _lines = Array.Empty<string>();
    private int _offsetFromBottom;   // 0 = 停在最新一行

    public LogView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        DoubleBuffered = true;
        BackColor = Color.FromArgb(7, 12, 22);
        ForeColor = Color.FromArgb(136, 158, 184);
        Font = new Font("Consolas", 8f);
    }

    private int LineHeight => Math.Max(10, (int)Math.Ceiling(Font.GetHeight() + 1));
    private int VisibleLines => Math.Max(1, (Height - 4) / LineHeight);
    public bool AtBottom => _offsetFromBottom <= 0;

    public void SetLines(string[] lines, bool follow = true)
    {
        _lines = lines;
        if (follow && AtBottom) _offsetFromBottom = 0;
        var max = Math.Max(0, _lines.Length - VisibleLines);
        _offsetFromBottom = Math.Clamp(_offsetFromBottom, 0, max);
        Invalidate();
    }

    public void ScrollLines(int lines)
    {
        var max = Math.Max(0, _lines.Length - VisibleLines);
        _offsetFromBottom = Math.Clamp(_offsetFromBottom + lines, 0, max);
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        // 向上滚（delta>0）= 看更早的日志
        ScrollLines(e.Delta > 0 ? 3 : -3);
        base.OnMouseWheel(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var lh = LineHeight;
        var fit = VisibleLines;
        var count = _lines.Length;
        if (count == 0)
        {
            TextRenderer.DrawText(g, "（暂无日志）", Font, new Point(2, 2), ForeColor);
            return;
        }
        var end = Math.Max(0, count - _offsetFromBottom);
        var start = Math.Max(0, end - fit);
        var y = 2;
        for (var i = start; i < end; i++)
        {
            TextRenderer.DrawText(g, _lines[i], Font, new Rectangle(2, y, Width - 10, lh), ForeColor,
                TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            y += lh;
        }
        // 右侧细指示条（不粗不白）
        if (count > fit)
        {
            var h = Math.Max(18, (int)((double)fit / count * Height));
            var pos = (double)(count - fit - _offsetFromBottom) / Math.Max(1, count - fit);
            var top = (int)(pos * (Height - h));
            using var brush = new SolidBrush(Color.FromArgb(_offsetFromBottom == 0 ? 70 : 130, 34, 211, 238));
            using var path = Glass.Round(new Rectangle(Width - 5, top, 3, h), 2);
            g.FillPath(brush, path);
        }
    }
}

/// <summary>日志框：把滚轮事件交出来（原生 TextBox 在无滚动条时会吞掉）。</summary>
public sealed class LogBox : TextBox
{
    private const int WM_MOUSEWHEEL = 0x020A;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEWHEEL)
        {
            var delta = (short)(((long)m.WParam >> 16) & 0xFFFF);
            OnMouseWheel(new MouseEventArgs(MouseButtons.None, 0, 0, 0, delta));
            return;
        }
        base.WndProc(ref m);
    }
}

/// <summary>圆角复选框：16×16、圆角 4，选中时画勾（和主按钮同一套中性白）。</summary>
public sealed class GlassCheck : Control
{
    private bool _checked;

    public bool Checked
    {
        get => _checked;
        set { _checked = value; Invalidate(); }
    }

    public GlassCheck()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor
                 | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        ForeColor = Theme.Text;
        Font = Theme.BodyFont;
        Cursor = Cursors.Hand;
        Height = 22;
    }

    protected override void OnClick(EventArgs e)
    {
        Checked = !Checked;
        base.OnClick(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var box = new Rectangle(0, (Height - 16) / 2, 16, 16);
        using (var path = Glass.Round(box, 4))
        {
            if (Checked)
            {
                using var fill = new SolidBrush(Color.FromArgb(238, 240, 245));
                g.FillPath(fill, path);
            }
            using var pen = new Pen(Checked ? Color.FromArgb(238, 240, 245) : Color.FromArgb(90, 255, 255, 255), 1.2f);
            g.DrawPath(pen, path);
        }

        if (Checked)
        {
            using var pen = new Pen(Color.FromArgb(17, 20, 28), 1.8f)
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round,
            };
            g.DrawLines(pen, new[]
            {
                new Point(box.X + 4, box.Y + 8),
                new Point(box.X + 7, box.Y + 11),
                new Point(box.X + 12, box.Y + 5),
            });
        }

        TextRenderer.DrawText(g, Text, Font, new Point(24, (Height - Font.Height) / 2), ForeColor,
            TextFormatFlags.NoPrefix);
    }
}

/// <summary>圆角输入框外壳：深底 + 发丝边，内部放无边框 TextBox。</summary>
public sealed class FieldFrame : Panel
{
    public int Radius { get; set; } = 8;   // skill: row / input / button 8–10

    public FieldFrame()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        DoubleBuffered = true;
        BackColor = Color.FromArgb(17, 21, 27);
        Padding = new Padding(12, 9, 12, 7);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Glass.Round(new Rectangle(0, 0, Width - 1, Height - 1), Radius))
        {
            using var fill = new SolidBrush(BackColor);
            g.FillPath(fill, path);
            using var pen = new Pen(Theme.Line, 1f);
            g.DrawPath(pen, path);
        }
    }
}

/// <summary>胶囊按钮：primary 用青色渐变，其它是玻璃底。</summary>
public sealed class GlassButton : Control
{
    public bool Primary { get; set; }
    public bool Big { get; set; }
    public bool Danger { get; set; }
    private bool _hover, _down;

    public GlassButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor
                 | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        ForeColor = Theme.Text;
        Cursor = Cursors.Hand;
        Font = new Font(Theme.UiFont.FontFamily, 9.5f);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        var radius = Big ? 8 : 8;

        if (Primary)
        {
            // 深色界面上的主按钮：中性 off-white + 深字；危险态才用红
            var c1 = Danger
                ? (_down ? Color.FromArgb(185, 28, 28) : _hover ? Color.FromArgb(248, 113, 113) : Color.FromArgb(220, 38, 38))
                : (_down ? Color.FromArgb(205, 211, 219) : _hover ? Color.FromArgb(255, 255, 255) : Color.FromArgb(238, 240, 245));
            var c2 = c1;
            using var path = Glass.Round(r, radius);
            using var brush = new SolidBrush(!Enabled ? Color.FromArgb(42, 48, 56) : c1);
            g.FillPath(brush, path);
            // 顶部 1px 内高光，给一点厚度（skill: inset 0 1px 0 white 12%）
            if (Enabled && !Danger)
            {
                using var hi = new Pen(Color.FromArgb(120, 255, 255, 255), 1f);
                g.DrawLine(hi, r.X + radius, r.Y + 1, r.Right - radius, r.Y + 1);
            }
        }
        else
        {
            Glass.DrawGlass(g, r, radius, _hover ? 40 : 22);
        }

        var text = Text;
        var size = g.MeasureString(text, Font);
        var color = !Enabled
            ? Color.FromArgb(107, 116, 128)
            : Primary
                ? (Danger ? Color.White : Color.FromArgb(17, 20, 28))
                : Theme.Text;
        using var tb = new SolidBrush(color);
        g.DrawString(text, Font, tb, (Width - size.Width) / 2, (Height - size.Height) / 2);
    }
}
