using System.Drawing.Drawing2D;

namespace GTA6Box.Client.App;

/// <summary>统一配色与控件样式（深色 + 青色高亮的科技感）。</summary>
public static class Theme
{
    public static readonly Color Bg = Color.FromArgb(14, 17, 22);           // 近黑，不再泛蓝
    public static readonly Color BgSoft = Color.FromArgb(20, 25, 32);
    public static readonly Color Card = Color.FromArgb(21, 26, 33);          // 平面卡片
    public static readonly Color Line = Color.FromArgb(35, 42, 51);          // 发丝线
    public static readonly Color Text = Color.FromArgb(232, 236, 242);
    public static readonly Color Muted = Color.FromArgb(138, 147, 160);
    public static readonly Color Accent = Color.FromArgb(255, 92, 57);       // 暖橙（呼应壁纸）
    public static readonly Color Accent2 = Color.FromArgb(226, 74, 44);
    public static readonly Color Warn = Color.FromArgb(251, 146, 60);
    public static readonly Color Err = Color.FromArgb(248, 113, 113);
    public static readonly Color Ok = Color.FromArgb(52, 211, 153);
    public static readonly Color LogBg = Color.FromArgb(8, 14, 26);
    public static readonly Color LogText = Color.FromArgb(148, 172, 199);

    /// <summary>优先用为中文绘制的家族；没装则退回系统雅黑（仍是中文字体，不是拉丁字体兜底）。</summary>
    private static readonly string UiFamily = PickFamily("Noto Sans SC", "MiSans", "Source Han Sans SC",
        "Microsoft YaHei UI");

    private static string PickFamily(params string[] candidates)
    {
        try
        {
            using var col = new System.Drawing.Text.InstalledFontCollection();
            var names = col.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates) if (names.Contains(c)) return c;
        }
        catch { }
        return "Microsoft YaHei UI";
    }

    public static readonly Font UiFont = new(UiFamily, 9.5f);
    public static readonly Font TitleFont = new(UiFamily, 20f, FontStyle.Bold);
    public static readonly Font MonoFont = new("Consolas", 9f);
    public static readonly Font LabelFont = new(UiFamily, 9f);
    public static readonly Font ValueFont = new(UiFamily, 9.5f);
    /// <summary>等宽家族：Cascadia Mono 笔画比 Consolas 柔，没有就退回 Consolas。</summary>
    private static readonly string MonoFamily = PickFamily("Cascadia Mono", "JetBrains Mono", "Consolas");

    /// <summary>版本号、设备 ID、时间——用等宽，数字对齐。</summary>
    public static readonly Font MetaFont = new(MonoFamily, 9f);
    public static readonly Font BodyFont = new(UiFamily, 10f);
    public static readonly Font ButtonFont = new(UiFamily, 11.5f, FontStyle.Bold);

    public static Button Button(string text, bool primary = false)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = false,
            Size = new Size(96, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Card,
            ForeColor = primary ? Color.FromArgb(5, 20, 30) : Text,
            Font = new Font(UiFont.FontFamily, 9.5f, primary ? FontStyle.Bold : FontStyle.Regular),
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 8, 0),
        };
        b.FlatAppearance.BorderSize = primary ? 0 : 1;
        b.FlatAppearance.BorderColor = Line;
        b.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(103, 232, 249) : Color.FromArgb(28, 45, 72);
        b.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(8, 145, 178) : Color.FromArgb(22, 36, 58);
        return b;
    }

    /// <summary>给窗体画一条顶部渐变高亮 + 底部细线，做出“面板”的感觉。</summary>
    public static void PaintFrame(object? sender, PaintEventArgs e)
    {
        if (sender is not Form f) return;
        using var brush = new LinearGradientBrush(new Rectangle(0, 0, f.ClientSize.Width, 3), Accent2, Accent,
            LinearGradientMode.Horizontal);
        e.Graphics.FillRectangle(brush, 0, 0, f.ClientSize.Width, 3);
        using var pen = new Pen(Line);
        e.Graphics.DrawRectangle(pen, 0, 0, f.ClientSize.Width - 1, f.ClientSize.Height - 1);
    }
}

/// <summary>自绘进度条：细、圆角、青色渐变，带发光边缘。</summary>
public sealed class NeonBar : Control
{
    private int _value;

    public NeonBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        Height = 10;
        BackColor = Color.Transparent;
    }

    public int Value
    {
        get => _value;
        set { _value = Math.Clamp(value, 0, 100); Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 2, Width - 1, Height - 5);
        using (var track = new SolidBrush(Theme.Card))
        using (var path = Round(r, 4))
            g.FillPath(track, path);

        var w = (int)(r.Width * (_value / 100.0));
        if (w > 2)
        {
            var fill = new Rectangle(r.X, r.Y, w, r.Height);
            using var brush = new LinearGradientBrush(fill, Theme.Accent2, Theme.Accent, LinearGradientMode.Horizontal);
            using var path = Round(fill, 4);
            g.FillPath(brush, path);
        }
    }

    private static GraphicsPath Round(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        var d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
