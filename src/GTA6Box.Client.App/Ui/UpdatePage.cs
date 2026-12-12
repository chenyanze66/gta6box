using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using GTA6Box.Client.Core;
using GTA6Box.Core;
using GTA6Box.Runtime;

namespace GTA6Box.Client.App.Ui;

/// <summary>
/// 更新页（「我的 › 更新」）：结论条 + 八态状态机 + 三份独立版本 + 口径 + 当前状态 + 四条异常分支。
/// 依据 d-v3-更新.html：单槽队列是常态，排队与下载中都允许关闭工具、下次续传。
/// 界面零内部实现名：只说「启动器 / 运行环境包 / 兼容层」，不出现脚本名与包名。
/// </summary>
public sealed class UpdatePage : Panel
{
    private readonly RuntimeHost _host;

    /// <summary>八态（编号与界面圆角标签一一对应；只做展示，不改真实状态）。</summary>
    private static readonly (string Name, string Desc)[] States =
    {
        ("未开始", "待更新"),
        ("排队中", "前面还有 N 台"),
        ("下载中", "可续传"),
        ("校验中", "逐文件比对"),
        ("切换中", "写当前版本"),
        ("待生效", "重启后生效"),
        ("失败", "原因可查"),
        ("已完成", "已应用"),
    };

    private static readonly (string K, string B)[] Branches =
    {
        ("断网 / 中断", "自动续传，回退到最近一次完整进度；连试 3 次后停下，给「重新下载」"),
        ("服务端 5xx", "已下载的部分保留，提示稍后重试，进度不清零"),
        ("哈希不匹配", "只重下坏掉的那几个文件，不整包重来"),
        ("名额被占", "回到排队原来的位置，不重新排队，已下载的字节保留"),
    };

    private RunRecord? _last;
    private string _currentVer = "—";
    private string _latestVer = "—";

    public UpdatePage(RuntimeHost host)
    {
        _host = host;
        DoubleBuffered = true;
        BackColor = Color.Transparent;
        ForeColor = Theme.TextMain;
    }

    public void Refresh_()
    {
        try
        {
            _last = Shell.ReadLast(_host.InstallRoot);
            var cur = new AppPaths(_host.InstallRoot).ReadCurrent();
            _currentVer = string.IsNullOrWhiteSpace(cur) ? "—" : cur!;
            _latestVer = string.IsNullOrWhiteSpace(_last?.To) ? "—" : _last!.To!;
        }
        catch { _last = null; }
        Invalidate();
    }

    private bool Wide => Width >= 1200;
    private int Gap => Wide ? 12 : 9;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        base.OnPaint(e);

        int pad = 0;
        int fullW = Width - pad * 2;
        var head = new Rectangle(pad, pad, fullW, Wide ? 44 : 40);
        DrawHeadline(g, head);

        int colsTop = head.Bottom + Gap;
        int colsH = Height - colsTop - pad;
        if (colsH < 200) return;

        int leftW = (int)((fullW - Gap) / 2.06f);
        var leftCol = new Rectangle(pad, colsTop, leftW, colsH);
        var rightCol = new Rectangle(leftCol.Right + Gap, colsTop, fullW - leftW - Gap, colsH);

        DrawLeft(g, leftCol);
        DrawRight(g, rightCol);
    }

    // ── 结论条 ───────────────────────────────────────────────
    private void DrawHeadline(Graphics g, Rectangle r)
    {
        using (var path = Theme.Round(r, Theme.RadiusPanel))
        using (var b = Theme.GradHeadline(r)) g.FillPath(b, path);
        using (var pen = new Pen(Theme.Stroke, 1f))
        using (var path2 = Theme.Round(r, Theme.RadiusPanel)) g.DrawPath(pen, path2);

        int x = r.X + 16;
        Theme.DrawText(g, "更新", Theme.FontTitle, Theme.TextMain, new Rectangle(x, r.Y, 60, r.Height));
        x += 46;
        Theme.DrawText(g, StatusText(), Theme.FontSmall, Theme.Data, new Rectangle(x, r.Y, 90, r.Height));
        x += 92;

        x = Seg(g, x, r, $"当前 {_currentVer}");
        x = Seg(g, x, r, $"最新 {_latestVer}");
        Theme.DrawText(g, "单槽队列 · 同一时刻只放一台", Theme.FontSmall, Theme.TextDim, new Rectangle(x, r.Y, 240, r.Height));

        // 「检查更新」按钮（.btn-s 圆角 20）
        const string btn = "检查更新";
        int bw = TextRenderer.MeasureText(btn, Theme.FontSmall).Width + 28;
        var box = new Rectangle(r.Right - 16 - bw, r.Y + (r.Height - 28) / 2, bw, 28);
        Theme.FillRound(g, box, Theme.RadiusCmdBar, Color.FromArgb(178, 52, 28, 72), Theme.Stroke);
        Theme.DrawText(g, btn, Theme.FontSmall, Theme.TextSub, box, StringAlignment.Center);
    }

    private int Seg(Graphics g, int x, Rectangle bar, string text)
    {
        var f = Theme.FontMono;
        int w = TextRenderer.MeasureText(text, f).Width;
        Theme.DrawText(g, text, f, Theme.TextMain, new Rectangle(x, bar.Y, w, bar.Height));
        x += w + 12;
        using (var pen = new Pen(Theme.Stroke, 1f)) g.DrawLine(pen, x, bar.Y + bar.Height / 2 - 8, x, bar.Y + bar.Height / 2 + 8);
        return x + 12;
    }

    private string StatusText() => MapStatus(_last?.Status) ?? "未开始";

    private static string? MapStatus(string? s) => s switch
    {
        null or "" => null,
        "up-to-date" => "已是最新",
        "updated" => "已完成",
        "queued" => "排队中",
        "game-running" => "游戏中跳过",
        "failed" or "error" => "失败",
        _ => s,
    };

    // ── 左列 ─────────────────────────────────────────────────
    private void DrawLeft(Graphics g, Rectangle col)
    {
        int h1 = (int)(col.Height * 0.50f);
        int h2 = (int)(col.Height * 0.26f);
        int h3 = col.Height - h1 - h2 - Gap * 2;
        var p1 = new Rectangle(col.X, col.Y, col.Width, h1);
        var p2 = new Rectangle(col.X, p1.Bottom + Gap, col.Width, h2);
        var p3 = new Rectangle(col.X, p2.Bottom + Gap, col.Width, Math.Max(80, h3));

        DrawStates(g, p1);
        DrawVersions(g, p2);
        DrawRules(g, p3);
    }

    private Rectangle PanelFrame(Graphics g, Rectangle r, string title, string note)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int headH = Wide ? 30 : 36;
        Theme.DrawText(g, title, Theme.FontBody, Theme.TextMain, new Rectangle(r.X + 16, r.Y, r.Width - 32, headH));
        if (note.Length > 0)
            Theme.DrawText(g, note, Theme.FontBadge, Theme.TextDim, new Rectangle(r.X + 16, r.Y, r.Width - 32, headH), StringAlignment.Far);
        using (var pen = new Pen(Theme.SoftLine, 1f))
            g.DrawLine(pen, r.X, r.Y + headH, r.Right, r.Y + headH);
        return new Rectangle(r.X, r.Y + headH, r.Width, r.Height - headH);
    }

    private void DrawStates(Graphics g, Rectangle r)
    {
        var body = PanelFrame(g, r, "状态机（八态）", "单槽队列 · 排队是常态");
        int rowH = Math.Max(26, body.Height / States.Length);
        int cur = CurrentStateIndex();
        for (int i = 0; i < States.Length; i++)
        {
            var row = new Rectangle(body.X, body.Y + i * rowH, body.Width, rowH);
            if (i == cur)
            {
                Theme.FillRound(g, new Rectangle(row.X + 8, row.Y + 2, row.Width - 16, rowH - 4), Theme.RadiusCtrl,
                    Color.FromArgb(36, Theme.Pink), Color.FromArgb(120, Theme.Pink));
            }
            int x = row.X + 18;
            Theme.DrawText(g, (i + 1).ToString(), Theme.FontBadge, Theme.TextDim, new Rectangle(x, row.Y, 16, rowH));
            x += 20;
            Theme.DrawText(g, States[i].Name, Theme.FontSmall, i == cur ? Theme.Pink : Theme.TextMain,
                new Rectangle(x, row.Y, 110, rowH));
            Theme.DrawText(g, States[i].Desc, Theme.FontBadge, Theme.TextDim,
                new Rectangle(row.X, row.Y, row.Width - 18, rowH), StringAlignment.Far);
            if (i < States.Length - 1)
                using (var pen = new Pen(Theme.SoftLine, 1f))
                    g.DrawLine(pen, row.X + 16, row.Bottom, row.Right - 16, row.Bottom);
        }
    }

    private int CurrentStateIndex() => _last?.Status switch
    {
        "queued" => 1,
        "updated" => 7,
        "up-to-date" => 7,
        "failed" or "error" => 6,
        "game-running" => 5,
        _ => 0,
    };

    private void DrawVersions(Graphics g, Rectangle r)
    {
        var body = PanelFrame(g, r, "三份独立版本", "禁止合并成一个号");
        var rows = new[]
        {
            ("启动器", ShellVer(), "当前运行", "最新", false),
            ("运行环境包", _currentVer, $"待更新到 {_latestVer}", "待更新", true),
            ("兼容层", CompatVer(), "可回退 2 个版本", "可用", false),
        };
        int rowH = Math.Max(28, body.Height / rows.Length);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = new Rectangle(body.X, body.Y + i * rowH, body.Width, rowH);
            int x = row.X + 16;
            Theme.DrawText(g, rows[i].Item1, Theme.FontBadge, Theme.TextDim, new Rectangle(x, row.Y, 80, rowH));
            x += 84;
            int vw = TextRenderer.MeasureText(rows[i].Item2, Theme.FontMono).Width;
            Theme.DrawText(g, rows[i].Item2, Theme.FontMono, Theme.TextMain, new Rectangle(x, row.Y, vw, rowH));
            x += vw + 8;
            Theme.DrawText(g, rows[i].Item3, Theme.FontBadge, Theme.TextDim,
                new Rectangle(x, row.Y, Math.Max(10, row.Right - 90 - x), rowH));

            var tag = rows[i].Item4;
            int tw = TextRenderer.MeasureText(tag, Theme.FontBadge).Width + 12;
            var tagBox = new Rectangle(row.Right - 16 - tw, row.Y + (rowH - 16) / 2, tw, 16);
            var c = rows[i].Item5 ? Theme.Warn : Theme.Data;
            Theme.FillRound(g, tagBox, Theme.RadiusBadgeTight, Color.FromArgb(26, c), Color.FromArgb(140, c));
            Theme.DrawText(g, tag, Theme.FontBadge, c, tagBox, StringAlignment.Center);
        }
    }

    private void DrawRules(Graphics g, Rectangle r)
    {
        var body = PanelFrame(g, r, "口径", "排队是常态");
        var rows = new[]
        {
            ("单台", "250.4 MB · 604 秒"),
            ("串行总耗时", "8 台 81 分 · 11 台 111 分"),
            ("占用时长上限", "1200 秒（大于单台 604 秒，否则每台必被抢占）"),
        };
        int rowH = Math.Max(26, body.Height / rows.Length);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = new Rectangle(body.X, body.Y + i * rowH, body.Width, rowH);
            Theme.DrawText(g, rows[i].Item1, Theme.FontBadge, Theme.TextDim, new Rectangle(row.X + 16, row.Y, 84, rowH));
            Theme.DrawText(g, rows[i].Item2, Theme.FontSmall, Theme.TextMain, new Rectangle(row.X + 100, row.Y, row.Width - 116, rowH));
            if (i < rows.Length - 1)
                using (var pen = new Pen(Theme.SoftLine, 1f))
                    g.DrawLine(pen, row.X + 16, row.Bottom, row.Right - 16, row.Bottom);
        }
    }

    // ── 右列 ─────────────────────────────────────────────────
    private void DrawRight(Graphics g, Rectangle col)
    {
        int h1 = (int)(col.Height * 0.44f);
        int h2 = (int)(col.Height * 0.34f);
        int h3 = col.Height - h1 - h2 - Gap * 2;
        var p1 = new Rectangle(col.X, col.Y, col.Width, h1);
        var p2 = new Rectangle(col.X, p1.Bottom + Gap, col.Width, h2);
        var p3 = new Rectangle(col.X, p2.Bottom + Gap, col.Width, Math.Max(72, h3));

        DrawCurrent(g, p1);
        DrawBranches(g, p2);
        DrawTip(g, p3);
    }

    private void DrawCurrent(Graphics g, Rectangle r)
    {
        var body = PanelFrame(g, r, "当前状态", "更新等级由服务端标记");
        int x = body.X + 16;
        int y = body.Y + 12;

        Theme.DrawText(g, StatusText(), Theme.FontTitle, Theme.TextMain, new Rectangle(x, y, 160, 24));
        var lvBox = new Rectangle(x + 120, y + 3, 96, 18);
        Theme.FillRound(g, lvBox, Theme.RadiusBadgeTight, Color.FromArgb(26, Theme.Warn), Color.FromArgb(140, Theme.Warn));
        Theme.DrawText(g, "recommended", Theme.FontBadge, Theme.Warn, lvBox, StringAlignment.Center);
        Theme.DrawText(g, $"{_latestVer} · 250.4MB", Theme.FontMono, Theme.TextSub,
            new Rectangle(x, y, body.Width - 32, 24), StringAlignment.Far);
        y += 28;

        string desc = _latestVer == "—"
            ? "还没有检查过更新。点「检查更新」获取最新版本，更新包约 250MB。"
            : $"有新版本 {_latestVer}，约 250.4MB，建议更新，可稍后。";
        Theme.DrawText(g, desc, Theme.FontSmall, Theme.TextDim, new Rectangle(x, y, body.Width - 32, 20));
        y += 26;

        // 进度条（.bar：粉紫渐变 + 轨道）
        long bytes = _last?.Bytes ?? 0;
        double pct = bytes <= 0 ? 0 : Math.Clamp(bytes / (250.4 * 1024 * 1024), 0, 1);
        var barBg = new Rectangle(x, y, body.Width - 32, 6);
        Theme.FillRound(g, barBg, 3, Color.FromArgb(90, 30, 16, 44));
        int fw = (int)(barBg.Width * pct);
        if (fw > 2)
        {
            var fill = new Rectangle(barBg.X, barBg.Y, fw, barBg.Height);
            using var path = Theme.Round(fill, 3);
            using var b = Theme.GradBar(fill);
            g.FillPath(b, path);
        }
        y += 14;

        Theme.DrawText(g, StatusText(), Theme.FontBadge, Theme.TextSub, new Rectangle(x, y, 120, 18));
        Theme.DrawText(g, $"{bytes / 1048576.0:F1} / 250.4 MB", Theme.FontMono, Theme.TextSub,
            new Rectangle(x, y, body.Width - 32, 18), StringAlignment.Far);
        y += 22;

        // 两个按钮：稍后（次）/ 立即更新（主，粉紫渐变）
        int bh = 34;
        const string main = "立即更新";
        const string ghost = "稍后";
        int mw = TextRenderer.MeasureText(main, Theme.FontSmall).Width + 40;
        int gw = TextRenderer.MeasureText(ghost, Theme.FontSmall).Width + 32;
        int by = Math.Min(y + 4, body.Bottom - bh - 12);
        var mainBox = new Rectangle(body.Right - 16 - mw, by, mw, bh);
        var ghostBox = new Rectangle(mainBox.X - 10 - gw, by, gw, bh);
        Theme.FillRound(g, ghostBox, Theme.RadiusBtnMain, Color.FromArgb(128, 52, 28, 72), Theme.Stroke);
        Theme.DrawText(g, ghost, Theme.FontSmall, Theme.TextSub, ghostBox, StringAlignment.Center);
        using (var path = Theme.Round(mainBox, Theme.RadiusBtnMain))
        using (var b = Theme.GradMain(mainBox)) g.FillPath(b, path);
        Theme.DrawText(g, main, Theme.FontSmall, Theme.OnAccent, mainBox, StringAlignment.Center);
    }

    private void DrawBranches(Graphics g, Rectangle r)
    {
        var body = PanelFrame(g, r, "四条异常分支", "每条都有重试与原因");
        int rowH = Math.Max(24, body.Height / Branches.Length);
        for (int i = 0; i < Branches.Length; i++)
        {
            var row = new Rectangle(body.X, body.Y + i * rowH, body.Width, rowH);
            Theme.DrawText(g, Branches[i].K, Theme.FontBadge, Theme.Warn, new Rectangle(row.X + 16, row.Y, 76, rowH));
            Theme.DrawText(g, Branches[i].B, Theme.FontBadge, Theme.TextDim,
                new Rectangle(row.X + 96, row.Y, row.Width - 112, rowH), StringAlignment.Near, StringAlignment.Center);
            if (i < Branches.Length - 1)
                using (var pen = new Pen(Theme.SoftLine, 1f))
                    g.DrawLine(pen, row.X + 16, row.Bottom, row.Right - 16, row.Bottom);
        }
    }

    private void DrawTip(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        var tip = new Rectangle(r.X + 16, r.Y + 12, r.Width - 32, r.Height - 24);
        using (var path = Theme.Round(tip, Theme.RadiusBadge))
        {
            using (var b = new SolidBrush(Color.FromArgb(18, Theme.Warn))) g.FillPath(b, path);
            using (var pen = new Pen(Color.FromArgb(56, Theme.Warn), 1f)) g.DrawPath(pen, path);
        }
        using (var pen = new Pen(Theme.Warn, 2f)) g.DrawLine(pen, tip.X, tip.Y + 4, tip.X, tip.Bottom - 4);

        var inner = new Rectangle(tip.X + 12, tip.Y + 6, tip.Width - 24, tip.Height - 12);
        Theme.DrawText(g, "排队和下载都允许关闭工具，下次打开从上次进度接着下，不用从头再来。",
            Theme.FontBadge, Theme.TextSub, inner);
        Theme.DrawText(g, "「待生效」不会被「启动游戏」静默跳过，会先问一句要不要现在重启。",
            Theme.FontBadge, Theme.TextDim, new Rectangle(inner.X, inner.Y + 16, inner.Width, inner.Height - 16));
    }

    // ── 版本读取 ─────────────────────────────────────────────
    private static string ShellVer()
    {
        try
        {
            var attr = typeof(UpdatePage).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute;
            var v = attr?.InformationalVersion;
            return string.IsNullOrWhiteSpace(v) ? "—" : v!;
        }
        catch { return "—"; }
    }

    private string CompatVer()
    {
        try { return _host.Probe().Version ?? "—"; } catch { return "—"; }
    }
}
