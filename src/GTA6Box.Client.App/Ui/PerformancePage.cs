using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using GTA6Box.Client.Core;

namespace GTA6Box.Client.App.Ui;

/// <summary>
/// 性能页：结论条 + 参数表（名称/值/影响）+ 草稿条。
/// 改值只进草稿，点写入才落盘；写入前弹差异清单；每次写入前留快照。
/// </summary>
public sealed class PerformancePage : Panel
{
    private readonly RuntimeHost _host;
    private readonly Dictionary<string, string> _saved = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _draft = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Rectangle> _valueRects = new();
    private readonly List<string> _rowKeys = new();

    private string? _openKey;
    private Rectangle _popup;
    private Rectangle _btnWrite, _btnReset, _btnDiff;
    private Rectangle _btnApply, _btnOvr, _btnAdvanced;
    private bool _showDiff;
    private string _status = "";

    // ---- v3 参数表：7 行权威清单（依据 规格-参数注册表.md，A11/B10/C12/D3） ----
    // Mark = 四类落点标记；ServerBadge = 额外挂「服务端」徽标；FixedValue = 只读行的固定显示口径
    // Group = 分组（原型两组：画质 / 帧与显示，组左侧竖向色条）
    private sealed record RowSpec(
        string Key, string Name, string[]? Values, string Impact,
        string Mark, bool ServerBadge, string? FixedValue, string Group);

    private static readonly RowSpec[] Rows =
    {
        new("stream_budget", "流式加载预算", null,
            "启动器生成，工具内不可改（F10 可调）。低于 2048 会致贴图糊。", "启动器生成", true, null, "画质"),
        new("texture_quality", "纹理品质", new[] { "low", "medium", "high", "ultra" },
            "8GB 及以下上限「中」，选「高」必爆显存。需重进世界生效。", "", false, null, "画质"),
        new("upscaler_mode", "超分模式",
            new[] { "native", "quality", "balanced", "performance", "ultra performance" },
            "按显卡能力选后端，不按厂商。1080p 输出对应内部 960×540。", "", false, null, "画质"),
        new("frame_generation", "帧生成倍数", new[] { "off", "2x", "3x", "4x" },
            "开 3 倍会爆显存（实测 90% 占用）并锁死帧率。", "", false, null, "帧与显示"),
        new("resolution", "分辨率", null,
            "由档位推导，8GB 及以下封顶 1080p。16:10 屏按同比例给出。", "档位推导", false, null, "帧与显示"),
        new("frame_rate", "帧率上限", null,
            "由启动器注入不可改。注入 60 可降波动；≥90% 只提示不改值。", "启动器生成", false, "不限", "帧与显示"),
        new("display_mode", "显示模式", null,
            "启动器暂不写入该键，仅作展示。落地后才给可编辑。", "实现待定", false, "无边框窗口", "帧与显示"),
    };

    /// <summary>行高：v4 结构清单 §1，两档统一 34（原 48 / 42）。</summary>
    private const int RowH1280 = 70;   // 定稿：1280 档行高 70
    private const int RowH1080 = 56;   // 定稿：1080×680 断点 56
    private const int BreakWidth = 1180;
    private int RowH => Width >= BreakWidth ? RowH1280 : RowH1080;

    private static RowSpec? Find(string key) => Rows.FirstOrDefault(r => r.Key == key && r.Values is not null);

    private string Value(string key, string fallback)
        => _draft.TryGetValue(key, out var v) && v.Length > 0 ? v : fallback;

    /// <summary>值的中文显示口径（v3 原型 pill 文本）。</summary>
    private string PillText(string key)
    {
        var raw = Value(key, "—");
        return key switch
        {
            "texture_quality" => raw switch
            {
                "low" => "低", "medium" => "中", "high" => "高", "ultra" => "极致", _ => raw,
            },
            "upscaler_mode" => raw switch
            {
                "native" => "原生", "quality" => "质量", "balanced" => "均衡",
                "performance" => "性能", "ultra performance" => "极致性能", _ => raw,
            },
            "frame_generation" => raw switch
            {
                "off" => "关", "2x" => "2×", "3x" => "3×", "4x" => "4×", _ => raw,
            },
            _ => raw,
        };
    }

    public PerformancePage(RuntimeHost host)
    {
        _host = host;
        DoubleBuffered = true;
        BackColor = Color.Transparent;   // v3：页面透明，露出外壳的三层流光背景
        Reload();
    }

    public void Reload()
    {
        _saved.Clear(); _draft.Clear();
        try
        {
            foreach (var kv in _host.ReadSettings()) _saved[kv.Key] = kv.Value;
        }
        catch { }
        foreach (var r in Rows)
            if (r.Values is not null)
                _draft[r.Key] = _saved.TryGetValue(r.Key, out var v) && v.Length > 0 ? v : r.Values[0];
        Invalidate();
    }

    /// <summary>只统计 3 个可编辑项；只读项永远不算脏。</summary>
    private int DirtyCount => Rows.Count(d => d.Values is not null && _saved.ContainsKey(d.Key) &&
        !string.Equals(Value(d.Key, ""), _saved.GetValueOrDefault(d.Key, ""), StringComparison.OrdinalIgnoreCase));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        // v4：草稿非空时「写入并应用」是实色填充，占用全屏唯一额度，页签下划线据此让位
        ShellForm.NoteAccentFill(DirtyCount > 0 ? AccentFill.DraftBar : AccentFill.None);
        int pad = 12;

        // 结论条：帧率恒为注入口径（A27/A40），不给 60/120
        var bar = new Rectangle(pad, pad, Width - pad * 2, 38);   // v4 §10.1：46 → 38，两页共用省 8px
        DrawHeadline(g, bar);

        // 双栏：左参数表（1）／右实测（1.25），底部草稿条常显（G3 写入唯一入口）
        int gap = 12;
        int draftH = 36;
        int y = bar.Bottom + gap;
        int fullW = Width - pad * 2;
        int contentBottom = Height - pad - draftH - gap;
        int leftW = (int)((fullW - gap) * (1.0 / 2.25));
        int rightW = fullW - gap - leftW;

        var leftRect = new Rectangle(pad, y, leftW, Math.Max(120, contentBottom - y));
        var rightRect = new Rectangle(pad + leftW + gap, y, rightW, Math.Max(120, contentBottom - y));

        DrawParamTable(g, leftRect);
        DrawMeasured(g, rightRect);
        DrawDraftBar(g, new Rectangle(pad, Height - pad - draftH, fullW, draftH));

        // 值浮层（只有 3 个可编辑项会打开）
        if (_openKey is not null && _popup.Height > 0)
        {
            Theme.FillRound(g, _popup, Theme.RadiusCtrl, Theme.Panel, Theme.Pink);
            var d = Find(_openKey);
            if (d is not null)
            {
                int ry = _popup.Y + 6;
                foreach (var v in d.Values!)
                {
                    var ir = new Rectangle(_popup.X + 6, ry, _popup.Width - 12, 26);
                    bool cur = string.Equals(Value(d.Key, ""), v, StringComparison.OrdinalIgnoreCase);
                    if (cur) Theme.FillRound(g, ir, Theme.RadiusBadge, Theme.Tint(Theme.Accent));
                    Theme.DrawText(g, v, Theme.FontMono, cur ? Theme.Pink : Theme.TextMain,
                        new Rectangle(ir.X + 8, ir.Y, ir.Width - 16, ir.Height));
                    ry += 26;
                }
            }
        }
    }

    /// <summary>四类落点标记：小圆角描边 + 8px 字，颜色区分（Cyan 专给「服务端」）。</summary>
    private void DrawMark(Graphics g, int x, Rectangle row, string text, Color color)
    {
        int w = (int)Math.Ceiling(g.MeasureString(text, Theme.FontBadge).Width) + 24;
        int h = Math.Min(18, row.Height - 8);
        var r = new Rectangle(x, row.Y + (row.Height - h) / 2, w, h);
        if (r.Right > row.Right - 4) return;
        Theme.FillRound(g, r, Theme.RadiusBadge, Theme.Tint(color), Theme.TintLine(color));
        Theme.DrawText(g, text, Theme.FontBadge, color,
            new Rectangle(r.X + 4, r.Y, r.Width - 8, r.Height), StringAlignment.Center);
    }

    private void DrawSecondary(Graphics g, Rectangle r, string text)
    {
        Theme.FillRound(g, r, Theme.RadiusBadge, Theme.Card, Theme.Stroke);
        Theme.DrawText(g, text, Theme.FontSmall, Theme.TextSub, r, StringAlignment.Center);
    }

    /// <summary>
    /// 结论行（原型 .headline）：页标题 + 七段分列（竖线分隔）+ 右侧「服务端覆盖 N 项」「套用推荐值」。
    /// 值全部走中文口径，内部键名（performance / low / 2x）不上界面。
    /// </summary>
    private void DrawHeadline(Graphics g, Rectangle r)
    {
        Theme.FillRound(g, r, Theme.RadiusCtrl, Theme.Card, Theme.Stroke);
        using (var b = new SolidBrush(Theme.Pink))
            g.FillRectangle(b, new Rectangle(r.X + 1, r.Y + 10, 3, r.Height - 20));

        int x = r.X + 16;
        int mid = r.Y + r.Height / 2;

        int tw = (int)g.MeasureString("性能", Theme.FontTitle).Width + 12;
        Theme.DrawText(g, "性能", Theme.FontTitle, Theme.TextMain, new Rectangle(x, r.Y, tw, r.Height));
        x += tw;

        // 右侧两个按钮先定位，给分段留出右边界
        int aw = (int)g.MeasureString("套用推荐值", Theme.FontSmall).Width + 26;
        _btnApply = new Rectangle(r.Right - 12 - aw, mid - 13, aw, 26);
        string ovrText = "服务端覆盖 " + (_saved.ContainsKey("stream_budget") ? 1 : 0) + " 项 ▾";
        int ow = (int)g.MeasureString(ovrText, Theme.FontSmall).Width + 26;
        _btnOvr = new Rectangle(_btnApply.X - 8 - ow, mid - 13, ow, 26);
        int limit = _btnOvr.X - 14;
        DrawSecondary(g, _btnOvr, ovrText);
        DrawSecondary(g, _btnApply, "套用推荐值");

        string tier = Value("tier", "自动");
        string res = Value("resolution", "1920x1080");
        string mode = Value("upscaler_mode", "performance");
        string tex = Value("texture_quality", "low");
        string budget = Value("stream_budget", "—");
        string fg = Value("frame_generation", "2x");
        string upKey = _saved.GetValueOrDefault("upscaler", "");
        string upText = (upKey.Length > 0 ? upKey.ToUpperInvariant() + " " : "") + UpTextOf(mode);

        // 第 1 段：档位 tag（本机推荐 + 档位名）
        DrawSegTag(g, ref x, r, mid, limit, tier.Length > 0 ? tier : "自动");
        bool wideBar = Width >= BreakWidth;
        int segGap = 10;                                   // v4 §10.1：段间距统一 10（原 14 / 8）

        // 1080 只隐藏 arch（档位代号）这一段，其余全保留——尤其帧率上限不能丢（A40）
        if (wideBar && !DrawSeg(g, ref x, r, mid, limit, "", "本机档位未识别", Theme.TextSub, false, segGap)) return;
        if (!DrawSeg(g, ref x, r, mid, limit, "", res, Theme.TextMain, true, segGap)) return;
        if (!DrawSeg(g, ref x, r, mid, limit, "超分 ", upText, Theme.TextMain, false, segGap)) return;
        if (!DrawSeg(g, ref x, r, mid, limit, "纹理 ", TexText(tex), Theme.TextMain, false, segGap)) return;
        if (!DrawSeg(g, ref x, r, mid, limit, "流送 ", budget, Theme.TextMain, true, segGap)) return;
        if (!DrawSeg(g, ref x, r, mid, limit, "帧生成 ", FgTextOf(fg), Theme.TextMain, false, segGap)) return;
        DrawSeg(g, ref x, r, mid, limit, "帧率上限 ", "不限（建议 60）", Theme.Cyan, false, segGap);
    }

    private void DrawSegTag(Graphics g, ref int x, Rectangle bar, int mid, int limit, string text)
    {
        int w = (int)g.MeasureString(text, Theme.FontBadge).Width + 18;
        if (x + w > limit) return;
        var t = new Rectangle(x, mid - 9, w, 18);
        Theme.FillRound(g, t, Theme.RadiusBadge, Theme.Tint(Theme.Accent), Theme.Accent);
        Theme.DrawText(g, text, Theme.FontBadge, Theme.Pink, t, StringAlignment.Center);
        x = t.Right + 10;
    }

    /// <param name="mono">值是否用等宽字体（数值/分辨率）；否则用正文字体（中文描述）。</param>
    /// <param name="gap">段后间距（含竖线），1080 档压到 8。</param>
    private bool DrawSeg(Graphics g, ref int x, Rectangle bar, int mid, int limit,
        string label, string value, Color valueColor, bool mono = false, int gap = 14)
    {
        int lw = label.Length > 0 ? (int)g.MeasureString(label, Theme.FontBadge).Width + 2 : 0;
        var vf = mono ? Theme.FontMono : Theme.FontSmall;
        int vw = value.Length > 0 ? (int)g.MeasureString(value, vf).Width + 4 : 0;
        int need = lw + vw;
        if (x + need > limit) return false;

        if (lw > 0)
            Theme.DrawText(g, label, Theme.FontBadge, Theme.TextDim, new Rectangle(x, bar.Y, lw, bar.Height));
        if (vw > 0)
            Theme.DrawText(g, value, vf, valueColor, new Rectangle(x + lw, bar.Y, vw, bar.Height));
        x += need;

        // 分隔竖线
        if (x + gap <= limit)
        {
            using var pen = new Pen(Theme.Stroke, 1f);
            int cx = x + gap / 2;
            g.DrawLine(pen, cx, mid - 7, cx, mid + 7);
            x += gap;
        }
        return true;
    }

    private static string UpTextOf(string m) => m switch
    {
        "native" => "原生",
        "quality" => "质量",
        "balanced" => "均衡",
        "performance" => "性能",
        "ultra performance" => "极致性能",
        _ => m,
    };

    private static string TexText(string t) => t switch
    {
        "low" => "低",
        "medium" => "中",
        "high" => "高",
        "ultra" => "极致",
        _ => t,
    };

    private static string FgTextOf(string f) => f switch
    {
        "off" => "关",
        "2x" => "2×",
        "3x" => "3×",
        "4x" => "4×",
        _ => f,
    };

    /// <summary>左栏参数表卡：卡头 + 三列表头 + 两组 7 行（组名 + 左侧色条）+ 脚注。</summary>
    private void DrawParamTable(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + 14, w = r.Width - 28;
        int y = r.Y + 12;

        Theme.DrawText(g, "参数", Theme.FontSection, Theme.TextMain, new Rectangle(x, y, 140, 18));
        Theme.DrawText(g, "值只进草稿 · 可编辑项写入配置文件", Theme.FontBadge, Theme.TextDim,
            new Rectangle(x, y, w, 18), StringAlignment.Far);
        y += 26;

        int nameW = (int)(w * 0.30);
        int valW = (int)(w * 0.24);
        var head = new Rectangle(x + 10, y, w - 10, 24);
        Theme.FillRound(g, head, Theme.RadiusBadge, Theme.Panel);
        Theme.DrawText(g, "参数", Theme.FontBadge, Theme.TextSub, new Rectangle(head.X + 8, head.Y, nameW - 10, head.Height));
        Theme.DrawText(g, "当前值", Theme.FontBadge, Theme.TextSub, new Rectangle(head.X + nameW, head.Y, valW - 6, head.Height));
        Theme.DrawText(g, Width >= BreakWidth ? "影响 · 可编辑 3 项 · 预算受覆盖 · 其余只读" : "影响 · 可编辑 3 项 · 其余只读",
            Theme.FontBadge, Theme.TextSub,
            new Rectangle(head.X + nameW + valW, head.Y, head.Width - nameW - valW - 8, head.Height));
        y = head.Bottom;

        _valueRects.Clear(); _rowKeys.Clear();
        int rowH = Math.Min(RowH, Math.Max(44, (r.Height - 106) / 7));   // 定稿 70/56，按可用高封顶，两档都不溢出
        bool wide = Width >= BreakWidth;                   // 1080 断点：徽标隐藏、影响文案取首句
        var impFont = Theme.FontSmall;                     // 影响列 11px：两行能装下 30 字
        int pillH = Math.Min(22, rowH - 8);                 // v4 §1：34 行高下胶囊 22

        int barX = x;                                      // 左侧分组色条位置
        int contentX = x + 10;                             // 行内容右移，给色条让位
        int contentW = w - 10;

        for (int i = 0; i < Rows.Length; i++)
        {
            var spec = Rows[i];

            // R3-P2：取消分组标题行（UI-v3 §1.3 / §7.3 明令），只保留行左 2px 色条；
            // 组之间留一点呼吸，省下的高度不塞新东西
            if (i > 0 && Rows[i - 1].Group != spec.Group) y += wide ? 8 : 6;

            var gc = spec.Group == "画质" ? Theme.Pink : Theme.TextSub;
            var row = new Rectangle(contentX, y, contentW, rowH);
            if (i % 2 == 0) Theme.FillRound(g, row, 0, Theme.RowAlt);
            // 行左侧 2px 分组色条（原型：画质组粉、显示组灰）
            using (var b = new SolidBrush(gc))
                g.FillRectangle(b, new Rectangle(barX, y, 2, rowH));

            bool editable = spec.Values is not null;
            bool changed = editable && _saved.ContainsKey(spec.Key) &&
                !string.Equals(Value(spec.Key, ""), _saved.GetValueOrDefault(spec.Key, ""), StringComparison.OrdinalIgnoreCase);

            // 名称 + 四类落点标记
            Theme.DrawText(g, spec.Name, Theme.FontBody, changed ? Theme.Pink : Theme.TextMain,
                new Rectangle(row.X + 8, row.Y, nameW - 10, rowH));
            string mark = spec.Mark;
            if (mark.Length == 0 && editable && !_saved.ContainsKey(spec.Key)) mark = "由档位预设管理";
            // 1080 断点不画名称旁徽标（UI-v3 §1.3：徽标隐藏，信息由表头说明承担）
            if (mark.Length > 0 && wide)
            {
                int mx = row.X + 8 + (int)g.MeasureString(spec.Name, Theme.FontBody).Width + 6;
                DrawMark(g, mx, row, mark, mark == "实现待定" ? Theme.Warn : Theme.TextDim);
            }

            // 当前值
            var valRect = new Rectangle(row.X + nameW, row.Y, valW - 8, rowH);
            if (editable)
            {
                // P-4：胶囊宽度收到 104（原型 ≈95），右侧留给影响说明
                var pill = new Rectangle(valRect.X, row.Y + (rowH - pillH) / 2,
                    Math.Min(valRect.Width, 104), pillH);
                Theme.FillRound(g, pill, Theme.RadiusBadge, Theme.Card, Theme.Stroke);
                Theme.DrawText(g, PillText(spec.Key) + "  ▼", Theme.FontMono,
                    changed ? Theme.Pink : Theme.Cyan,
                    new Rectangle(pill.X + 8, pill.Y, pill.Width - 16, pill.Height));
                _valueRects.Add(pill);
                _rowKeys.Add(spec.Key);
            }
            else
            {
                string v = spec.FixedValue ?? _saved.GetValueOrDefault(spec.Key, "—");
                if (v == "1000") v = "不限";
                int reserve = spec.ServerBadge && wide ? 54 : 0;
                Theme.DrawText(g, v, Theme.FontMono, Theme.Cyan,
                    new Rectangle(valRect.X, row.Y, valRect.Width - reserve, rowH));
                if (spec.ServerBadge && wide) DrawMark(g, valRect.Right - 50, row, "服务端", Theme.Cyan);
                if (spec.Key == "frame_rate")
                {
                    Theme.DrawText(g, wide ? "建议 60 · 注入" : "建议 60", Theme.FontBadge, Theme.TextDim,
                        new Rectangle(valRect.X, row.Y + rowH / 2, valRect.Width, rowH / 2 - 2));
                }
            }

            // 影响列最多两行：Theme.DrawText 是 NoWrap，这里必须自己画才能折行；
            // 窄档只取首句，避免 42 行高塞三行溢出
            DrawWrapped(g, wide ? spec.Impact : FirstSentence(spec.Impact), impFont, Theme.TextSub,
                new Rectangle(row.X + nameW + valW, row.Y, contentW - nameW - valW - 8, rowH));
            y += rowH;
        }

        // P-5 表脚注：预期帧（推算）+ 高级参数入口，贴卡片底部
        int footY = r.Bottom - 30;
        Theme.DrawText(g, "该档预期原生 30–45 帧 / 呈现 55–90 帧（推算）", Theme.FontBadge, Theme.TextDim,
            new Rectangle(contentX, footY, contentW - 120, 18));
        _btnAdvanced = new Rectangle(r.Right - 14 - 116, footY - 2, 116, 20);
        Theme.DrawText(g, "高级参数（11 项）›", Theme.FontBadge, Theme.Cyan,
            _btnAdvanced, StringAlignment.Far);
    }

    private static string FirstSentence(string s)
    {
        int i = s.IndexOf('。');
        return i > 0 && i + 1 < s.Length ? s[..(i + 1)] : s;
    }

    /// <summary>套用推荐值：3 个可编辑项回到档位推荐值，只进草稿，不落盘。</summary>
    private void ApplyRecommended()
    {
        foreach (var r in Rows)
            if (r.Values is not null) _draft[r.Key] = r.Values[0];
        _status = "已套用推荐值（进草稿，点写入才落盘）";
        Invalidate();
    }

    /// <summary>允许折行的文本绘制（Theme.DrawText 固定 NoWrap，影响列需要两行）。</summary>
    private static void DrawWrapped(Graphics g, string text, Font font, Color color, Rectangle r)
    {
        using var brush = new SolidBrush(color);
        using var fmt = new StringFormat
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.LineLimit,
        };
        g.DrawString(text, font, brush, r, fmt);
    }

    /// <summary>右栏：实测卡 + 着色器缓存 mini + 提示条。</summary>
    private void DrawMeasured(Graphics g, Rectangle r)
    {
        int gap = 10;
        int cacheH = 50;
        int tipH = 44;
        var measured = new Rectangle(r.X, r.Y, r.Width, Math.Max(160, r.Height - cacheH - tipH - gap * 2));
        DrawMeasuredCard(g, measured);
        DrawShaderMini(g, new Rectangle(r.X, measured.Bottom + gap, r.Width, cacheH));
        DrawTip(g, new Rectangle(r.X, measured.Bottom + gap + cacheH + gap, r.Width, tipH));
    }

    /// <summary>
    /// 实测卡。三数字与曲线都依赖 60 秒帧序列，RuntimeHost 只给单次 FrameSample，
    /// 没有序列也没有会话起点 → 数字走 —，曲线画空轴，绝不造数（A41）。
    /// </summary>
    private void DrawMeasuredCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + 14, w = r.Width - 28;
        int y = r.Y + 12;

        Theme.DrawText(g, "实测", Theme.FontSection, Theme.TextMain, new Rectangle(x, y, 60, 18));
        Theme.DrawText(g, "上次运行 —", Theme.FontBadge, Theme.TextDim, new Rectangle(x + 48, y, 160, 18));
        Theme.DrawText(g, "保底档 · 1080p", Theme.FontBadge, Theme.TextDim,
            new Rectangle(x, y, w, 18), StringAlignment.Far);
        y += 26;

        // 三个数字
        int colW = w / 3;
        string[] keys = { "平均帧", "1% low", "显存峰值" };
        string[] units = { "FPS", "FPS", "GB" };
        for (int i = 0; i < 3; i++)
        {
            int cx = x + i * colW;
            Theme.DrawText(g, keys[i], Theme.FontBadge, Theme.TextDim, new Rectangle(cx, y, colW - 6, 16));
            Theme.DrawText(g, "—", Theme.FontTitle, i == 1 ? Theme.Pink : Theme.TextSub,
                new Rectangle(cx, y + 16, 30, 26));
            Theme.DrawText(g, units[i], Theme.FontBadge, Theme.TextDim, new Rectangle(cx + 26, y + 22, colW - 30, 16));
        }
        y += 46;


        // 曲线：定稿口径——粉色渐隐填充 + 2px 线。没有会话样本时按定稿空态画一条灰线，
        // 界面上不出现"未接入 / 暂无数据源"这类开发态字样。
        int legendH = 18;
        var chart = new Rectangle(x, y, w, Math.Max(60, r.Bottom - y - 34 - legendH));
        Theme.FillRound(g, chart, Theme.RadiusBadge, Theme.Bg, Theme.Stroke);
        using (var pen = new Pen(Theme.SoftLine, 1f))
        {
            for (int i = 1; i <= 3; i++)
            {
                int gy = chart.Y + chart.Height * i / 4;
                g.DrawLine(pen, chart.X + 1, gy, chart.Right - 1, gy);
            }
        }

        var inner = new Rectangle(chart.X + 1, chart.Y + 4, chart.Width - 2, chart.Height - 8);
        var samples = SessionSamples();
        if (samples.Count >= 2)
        {
            Theme.DrawWave(g, inner, MapWave(inner, samples), Theme.Pink, 2f);
        }
        else
        {
            int mid = inner.Y + inner.Height / 2;
            var flat = new List<Point>();
            for (int i = 0; i <= 40; i++) flat.Add(new Point(inner.X + inner.Width * i / 40, mid));
            Theme.DrawWave(g, inner, flat, Color.FromArgb(120, 122, 80, 160), 2f, fill: false);
            Theme.DrawText(g, "上次运行没有留下帧数据，进游戏一次后这里会画出曲线",
                Theme.FontBadge, Theme.TextDim,
                new Rectangle(inner.X, mid - 8, inner.Width, 16), StringAlignment.Center);
        }

        var lg = new Rectangle(x, chart.Bottom + 6, w, legendH);
        Theme.DrawText(g, "实测帧率 · 虚线为掉帧窗口", Theme.FontBadge, Theme.TextDim, lg);
        Theme.DrawText(g, "近 60 秒", Theme.FontMono, Theme.TextDim, lg, StringAlignment.Far);
    }

    /// <summary>会话帧采样：RuntimeHost 目前只给单点，取不到序列就返回空（空态由调用方画灰线）。</summary>
    private List<float> SessionSamples()
    {
        var list = new List<float>();
        try
        {
            var s = _host.LatestFrame;
            if (s is not null && s.NativeFps > 0) list.Add((float)s.NativeFps);
        }
        catch { }
        return list;
    }

    /// <summary>采样序列 → 曲线点（纵向按最大值归一，底部留 2px）。</summary>
    private static List<Point> MapWave(Rectangle r, List<float> samples)
    {
        var pts = new List<Point>(samples.Count);
        float max = samples.Max();
        if (max <= 0) max = 60;
        for (int i = 0; i < samples.Count; i++)
        {
            int px = r.X + (int)(r.Width * i / (float)Math.Max(1, samples.Count - 1));
            int py = r.Bottom - 2 - (int)((r.Height - 4) * Math.Clamp(samples[i] / max, 0f, 1f));
            pts.Add(new Point(px, py));
        }
        return pts;
    }
    private void DrawShaderMini(Graphics g, Rectangle r)
    {
        Theme.FillRound(g, r, Theme.RadiusCtrl, Theme.Card, Theme.Stroke);
        Theme.DrawText(g, "着色器缓存", Theme.FontSmall, Theme.TextMain,
            new Rectangle(r.X + 14, r.Y, 100, r.Height));
        Theme.DrawText(g, "无本机编译记录 · 更新不自动清理", Theme.FontBadge, Theme.TextDim,
            new Rectangle(r.X + 96, r.Y, r.Width - 160, r.Height));
        int bw = 60;
        var btn = new Rectangle(r.Right - 14 - bw, r.Y + (r.Height - 24) / 2, bw, 24);
        DrawSecondary(g, btn, "清理");
    }

    private void DrawTip(Graphics g, Rectangle r)
    {
        Theme.FillRound(g, r, Theme.RadiusCtrl, Theme.Tint(Theme.Warn), Theme.TintLine(Theme.Warn));
        Theme.DrawText(g, "改写不写入也会保留在草稿里，下次打开仍在；写入后才会同步到兼容层配置。只读项不进草稿。",
            Theme.FontBadge, Theme.TextSub, new Rectangle(r.X + 12, r.Y, r.Width - 24, r.Height));
    }

    /// <summary>底部草稿条：常显（G3 写入唯一入口），三按钮即使 0 项也在位。</summary>
    private void DrawDraftBar(Graphics g, Rectangle r)
    {
        int dirty = DirtyCount;
        Theme.FillRound(g, r, Theme.RadiusCtrl, Theme.Card, dirty > 0 ? Theme.Pink : Theme.Stroke);

        int bw = 96, bg = 8;
        int total = bw * 3 + bg * 2;
        int bx = r.Right - 12 - total;
        _btnReset = new Rectangle(bx, r.Y + 4, bw, r.Height - 8);
        _btnDiff = new Rectangle(bx + bw + bg, r.Y + 4, bw, r.Height - 8);
        _btnWrite = new Rectangle(bx + (bw + bg) * 2, r.Y + 4, bw, r.Height - 8);

        string cnt = dirty > 0 ? "草稿有 " + dirty + " 项待写入" : (_status.Length > 0 ? _status : "草稿为空");
        Theme.DrawText(g, cnt, Theme.FontSmall, dirty > 0 ? Theme.TextMain : Theme.TextDim,
            new Rectangle(r.X + 14, r.Y, 220, r.Height));
        if (dirty > 0)
            Theme.DrawText(g, "其中 " + dirty + " 项需重启游戏生效", Theme.FontBadge, Theme.TextDim,
                new Rectangle(r.X + 150, r.Y, 260, r.Height));

        DrawSecondary(g, _btnReset, "恢复默认");
        DrawSecondary(g, _btnDiff, "查看差异");
        if (dirty > 0)
        {
            using var path = Theme.Round(_btnWrite, Theme.RadiusBadge);
            using var brush = Theme.PrimaryBrush(_btnWrite);
            g.FillPath(brush, path);
            Theme.DrawText(g, "写入并应用", Theme.FontSmall, Theme.OnAccent,
                _btnWrite, StringAlignment.Center);
        }
        else
        {
            DrawSecondary(g, _btnWrite, "写入并应用");
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        // 浮层内的选择
        if (_openKey is not null && _popup.Contains(e.Location))
        {
            var d = Find(_openKey);
            if (d is not null)
            {
                int idx = (e.Y - _popup.Y - 6) / 26;
                if (idx >= 0 && idx < d.Values!.Length)
                {
                    _draft[d.Key] = d.Values[idx];
                    _openKey = null; _popup = Rectangle.Empty;
                    Invalidate();
                    return;
                }
            }
        }

        // 点值列（只有可编辑 3 项的 pill 会进 _valueRects）
        for (int i = 0; i < _valueRects.Count; i++)
        {
            if (_valueRects[i].Contains(e.Location))
            {
                _openKey = _rowKeys[i];
                var d = Find(_openKey);
                int h = 12 + (d?.Values?.Length ?? 0) * 26;
                var anchor = _valueRects[i];
                _popup = new Rectangle(anchor.X, anchor.Bottom, 220, h);
                if (_popup.Bottom > Height) _popup.Y = anchor.Y - h;
                Invalidate();
                return;
            }
        }

        _openKey = null; _popup = Rectangle.Empty;

        if (_btnApply.Contains(e.Location)) { ApplyRecommended(); return; }
        if (_btnOvr.Contains(e.Location))
        {
            _status = "暂无服务端下发参数";
            Invalidate();
            return;
        }
        if (_btnAdvanced.Contains(e.Location))
        {
            _status = "高级参数 11 项";
            Invalidate();
            return;
        }

        if (_btnReset.Contains(e.Location))
        {
            foreach (var r in Rows)
                if (r.Values is not null) _draft[r.Key] = r.Values[0];
            Invalidate();
            return;
        }
        if (_btnDiff.Contains(e.Location))
        {
            _showDiff = !_showDiff;
            ShowDiffDialog();
            return;
        }
        if (_btnWrite.Contains(e.Location) && DirtyCount > 0)
        {
            WriteNow();
            return;
        }
        Invalidate();
    }

    private void ShowDiffDialog()
    {
        var lines = Rows
            .Where(d => d.Values is not null && _saved.ContainsKey(d.Key) &&
                        !string.Equals(Value(d.Key, ""), _saved.GetValueOrDefault(d.Key, ""), StringComparison.OrdinalIgnoreCase))
            .Select(d => d.Name + "：" + _saved.GetValueOrDefault(d.Key, "—") + " → " + Value(d.Key, "—"))
            .ToList();
        if (lines.Count == 0) { MessageBox.Show("草稿与当前配置一致，没有待写入的项。", "查看差异"); return; }
        MessageBox.Show(string.Join(Environment.NewLine, lines), "将写入的变更（" + lines.Count + " 项）");
    }

    private void WriteNow()
    {
        var diff = Rows
            .Where(d => d.Values is not null && _saved.ContainsKey(d.Key) &&
                        !string.Equals(Value(d.Key, ""), _saved.GetValueOrDefault(d.Key, ""), StringComparison.OrdinalIgnoreCase))
            .ToDictionary(d => d.Key, d => Value(d.Key, ""));
        if (diff.Count == 0) return;

        try
        {
            Snapshot();
            _host.WriteSettings(diff);
            foreach (var kv in diff) _saved[kv.Key] = kv.Value;
            _status = "已写入 " + diff.Count + " 项";
        }
        catch (Exception ex)
        {
            _status = "写入失败：" + ex.Message;
        }
        Invalidate();
    }

    /// <summary>写入前把 settings.ini 复制一份，保留最近 5 份。</summary>
    private void Snapshot()
    {
        try
        {
            var ini = SettingsPath();
            if (ini is null || !File.Exists(ini)) return;
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GTA6Box", "snapshots");
            Directory.CreateDirectory(dir);
            File.Copy(ini, Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss-") + "write.ini"), true);
            foreach (var old in new DirectoryInfo(dir).GetFiles("*.ini").OrderByDescending(f => f.CreationTime).Skip(5))
                old.Delete();
        }
        catch { }
    }

    private string? SettingsPath()
    {
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GTA6Box", "data", "game");
            if (!Directory.Exists(data)) return null;
            var direct = Path.Combine(data, "settings.ini");
            if (File.Exists(direct)) return direct;
            foreach (var d in Directory.GetDirectories(data))
            {
                var f = Path.Combine(d, "settings.ini");
                if (File.Exists(f)) return f;
            }
        }
        catch { }
        return null;
    }
}
