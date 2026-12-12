using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using GTA6Box.Client.Core;
using CheckState = GTA6Box.Client.Core.CheckState;

namespace GTA6Box.Client.App.Ui;

/// <summary>启动台四态。切换只走 LaunchPadPage.SetState，页面内不散落状态判断。</summary>
public enum LaunchState { Idle, Running, NeedsRestart, Failed }

/// <summary>启动台：左栏启动、右栏六项体检。两栏底部对齐。</summary>
public sealed class LaunchPadPage : Panel
{
    private readonly RuntimeHost _host;
    private IReadOnlyList<HealthItem> _items = Array.Empty<HealthItem>();
    private Rectangle _btnLaunch, _btnSafe, _btnRollback, _btnRescan;
    private Rectangle _btnRepick, _btnRecheck, _btnUpd, _btnCache;
    /// <summary>⑥ 体检项整行命中区：(行矩形, 项名)。有动作的项才进这里。</summary>
    private readonly List<(Rectangle Rect, string Name)> _healthHits = new();
    /// <summary>点体检项时跳到对应域（由 ShellForm 订阅）。</summary>
    public event Action<Domain>? JumpToDomain;
    private string _summary = "";
    public event Action? LaunchRequested;
    public event Action<string>? ActionRequested;

    // ---- DPI：本页自绘坐标以 96dpi 为基准，全部乘 _scale；Theme 常量保持不动 ----
    private float _scale = 1f;
    private Font _fTitle = Theme.FontTitle;
    private Font _fSection = Theme.FontSection;
    private Font _fBody = Theme.FontBody;
    private Font _fSmall = Theme.FontSmall;
    private Font _fBadge = Theme.FontBadge;
    private Font _fMono = Theme.FontMono;
    private readonly List<Font> _owned = new();

    // ---- 四态状态机：唯一入口 SetState，渲染与命中都只看 _state ----
    private LaunchState _state = LaunchState.Idle;
    private string _failReason = "";
    /// <summary>运行起点：本进程首次观测到 Running 时记下，离开 Running 清空。不持久化、不跨进程。</summary>
    private DateTime? _runningSince;
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    /// <summary>取证/演示用：GTA6BOX_UI_STATE=idle|running|needsrestart|failed 固定状态，不改变数据语义。</summary>
    private readonly string? _forced = Environment.GetEnvironmentVariable("GTA6BOX_UI_STATE");

    /// <summary>
    /// 服务端下发的覆盖项。当前 RuntimeHost 尚未暴露该数据（HeartbeatResult.Params 没有落盘），
    /// 保持 null → 卡片显示「无服务端覆盖」，但不隐藏整块（避免布局跳动）。
    /// </summary>
    public IReadOnlyDictionary<string, string>? ServerOverrides { get; set; }

    /// <summary>
    /// 服务端下发的排队位次与预计时长（秒）。未接通时为 null。
    /// 客户端不自算、也不拿 retry_after 顶替 —— 没有值就不显示这一段。
    /// </summary>
    public (int Ahead, int EtaSeconds)? ServerQueue { get; set; }

    /// <summary>把 96dpi 基准像素换算成当前 DPI 下的设备像素。</summary>
    private int S(int v) => (int)Math.Round(v * _scale);

    public LaunchPadPage(RuntimeHost host)
    {
        _host = host;
        DoubleBuffered = true;
        BackColor = Color.Transparent;   // v3：页面透明，露出外壳的三层流光背景
        RebuildDpi();
        // Control 上可用的事件是 DpiChangedAfterParent（PerMonitorV2 下由窗体外框带下来）
        DpiChangedAfterParent += (_, _) => { RebuildDpi(); Invalidate(); };
        // 运行中每秒重绘一次，只为推进时长；不可见时不动
        _tick.Tick += (_, _) =>
        {
            if (_state != LaunchState.Running || !Visible) return;
            Invalidate();
        };
        Refresh_();
    }

    /// <summary>按 DeviceDpi 重算缩放与字体。96dpi 直接用 Theme 静态字体，零额外分配。</summary>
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

    public void Refresh_()
    {
        try
        {
            _items = HealthCheck.Run(_host.GameDir, _host, GamepadPresent(), _host.InstallRoot);
            _summary = HealthCheck.Summary(_items);
        }
        catch { _items = Array.Empty<HealthItem>(); _summary = "体检暂时不可用"; }
        DetectState();
        Invalidate();
    }

    /// <summary>状态机唯一写入口。渲染、命中、按钮文案全部读 _state，不在各处 if。</summary>
    private void SetState(LaunchState state, string reason = "")
    {
        bool changed = _state != state || _failReason != (reason ?? "");
        _state = state;
        _failReason = reason ?? "";
        // 运行时长只算本进程观测到的：首次进入 Running 记起点，离开即清空（不写盘、不跨进程）
        if (state == LaunchState.Running) _runningSince ??= DateTime.Now;
        else _runningSince = null;
        _tick.Enabled = state == LaunchState.Running;
        if (changed) Invalidate();
    }

    /// <summary>本进程内的运行时长。没有起点就回占位，绝不猜。</summary>
    private string Elapsed()
    {
        if (_runningSince is null) return "--:--:--";
        return (DateTime.Now - _runningSince.Value).ToString(@"hh\:mm\:ss");
    }

    /// <summary>从真实来源推导四态：游戏进程 → 上次同步记录 → 空闲。取证变量只做覆盖，不造数据。</summary>
    private void DetectState()
    {
        switch (_forced)
        {
            case "idle": SetState(LaunchState.Idle); return;
            case "running": SetState(LaunchState.Running); return;
            case "needsrestart": SetState(LaunchState.NeedsRestart); return;
            case "failed": SetState(LaunchState.Failed, "运行库缺失 2 项（VC++ 2015-2022 x64、DirectX）"); return;
        }
        try
        {
            if (GameLauncher.IsRunning()) { SetState(LaunchState.Running); return; }
            var rec = Shell.ReadLast(_host.InstallRoot);
            if (rec is not null)
            {
                if (rec.Status is "error" or "failed")
                {
                    SetState(LaunchState.Failed, string.IsNullOrWhiteSpace(rec.Error) ? "上次同步失败" : rec.Error!);
                    return;
                }
                if (rec.Status == "updated") { SetState(LaunchState.NeedsRestart); return; }
            }
        }
        catch { }
        SetState(LaunchState.Idle);
    }

    private string LaunchButtonText() => _state switch
    {
        // 会话时长没有可信来源（RuntimeHost 不提供运行起点），按占位显示，不自己造计时
        LaunchState.Running => "游戏中 · " + Elapsed(),
        LaunchState.NeedsRestart => "重启并更新",
        LaunchState.Failed => "重试",
        _ => "启动游戏",
    };

    /// <summary>运行中一律禁用；未开始仍受体检阻断约束；需重启/失败可点。</summary>
    private bool LaunchClickable() => _state switch
    {
        LaunchState.Running => false,
        LaunchState.Idle => CanLaunch,
        _ => true,
    };

    /// <summary>按钮下一行。阻断原因只在这里出现一次（R2），右栏不重复。</summary>
    private (string Text, Color Color) LaunchHint()
    {
        switch (_state)
        {
            case LaunchState.Running:
                return ("游戏进程中 · 结束进程后回到空闲", Theme.TextSub);
            case LaunchState.NeedsRestart:
                return ("更新已就绪，重启后生效", Theme.Warn);
            case LaunchState.Failed:
                return ("失败：" + (string.IsNullOrWhiteSpace(_failReason) ? "原因未知" : _failReason), Theme.Block);
        }
        if (CanLaunch) return (_summary, Theme.TextSub);
        var block = _items.FirstOrDefault(i => i.State == CheckState.Block);
        return ("启动被阻断：" + (block?.Detail ?? "条件不满足"), Theme.Block);
    }

    /// <summary>⑥ 体检项名 → 目标域（点「换目录」去资源页、驱动分页去诊断页、手柄去输入页）。</summary>
    private static Domain TargetDomain(string name) => name switch
    {
        "游戏目录" => Domain.Resource,
        "主程序与兼容层" => Domain.Resource,
        "运行库" => Domain.Resource,
        "手柄" => Domain.Input,
        _ => Domain.Diagnose,
    };

    private static bool GamepadPresent()
    {
        try
        {
            var st = new XPad.State();
            return XPad.GetState(0, out st);
        }
        catch { return false; }
    }

    private bool CanLaunch => _items.Count > 0 && _items.All(i => i.State != CheckState.Block);

    protected override void OnPaint(PaintEventArgs e)
    {
        // 保险：跨屏拖动后事件偶有漏投，重绘前按实际 DeviceDpi 再对一次
        var want = (DeviceDpi > 0 ? DeviceDpi : 96) / 96f;
        if (Math.Abs(want - _scale) > 0.005f) RebuildDpi();

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        int pad = S(0);
        int gap = S(18);                       // 定稿 .cards gap
        int totalW = Width - pad * 2 - gap;
        int leftW = (int)(totalW * 0.44f);      // 定稿 517 : 655
        int h = Height - pad * 2;

        var left = new Rectangle(pad, pad, leftW, h);
        var right = new Rectangle(left.Right + gap, pad, totalW - leftW, h);

        DrawLeftCard(g, left);
        DrawRightCard(g, right);
    }

    /// <summary>
    /// 左卡「启动台」（定稿 517×626）：卡头 + 6 条只读摘要（单行，值右对齐，行高 70）
    /// + 483×50 圆角 12 渐变实心主按钮（外发光）+ 三个次按钮 + 底部缓存脚注。
    /// </summary>
    private void DrawLeftCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int padIn = S(18);
        int x = r.X + padIn;
        int w = r.Width - padIn * 2;

        // 卡头 30：标题 + 右侧「只读摘要」
        int headH = S(34);
        Theme.DrawText(g, "启动台", _fTitle, Theme.TextMain, new Rectangle(x, r.Y, w, headH));
        Theme.DrawText(g, "只读摘要", _fBadge, Theme.TextDim, new Rectangle(x, r.Y, w, headH), StringAlignment.Far);
        using (var pen = new Pen(Theme.SoftLine, 1f)) g.DrawLine(pen, r.X + 1, r.Y + headH, r.Right - 1, r.Y + headH);

        // 6 条摘要：标签左 / 值右（等宽），行高按可用高度均分，上限 70
        var s = SafeSettings();
        var rows = new[]
        {
            ("档位", "Series S"),                                        // 未识别按本机推荐兜底一档
            ("输出 / 渲染", "1080p / 540p"),
            ("帧生成", "2×"),
            ("游戏目录", TruncPath(_host.GameDir ?? "", 34)),
            ("存档位", "自动"),
            ("兼容层", CompatText()),
        };

        int footH = S(30);
        int btnH = S(50);
        int subH = S(38);
        int avail = r.Height - headH - footH - btnH - subH - S(28);
        int rowH = Math.Min(S(70), Math.Max(S(38), avail / rows.Length));
        int y = r.Y + headH + S(6);
        foreach (var (k, v) in rows)
        {
            Theme.DrawText(g, k, _fSmall, Theme.TextSub, new Rectangle(x, y, (int)(w * 0.38f), rowH));
            bool mono = k.StartsWith("输出") || k.StartsWith("游戏目录") || k.StartsWith("兼容层");
            Theme.DrawText(g, v, mono ? _fMono : _fSmall, Theme.TextMain,
                new Rectangle(x + (int)(w * 0.38f), y, w - (int)(w * 0.38f), rowH), StringAlignment.Far);
            y += rowH;
            if (y > r.Y + headH + avail) break;
        }

        // 主按钮：渐变实心 + 外发光；阻断时仍渐变，下方给 11px 原因文字（不改成灰描边）
        bool clickable = LaunchClickable();
        int by = r.Bottom - footH - subH - btnH - S(16);
        _btnLaunch = new Rectangle(x, by, w, btnH);
        for (int i = 3; i >= 1; i--)   // 外发光 0 6px 20px rgba(217,69,159,.3) 近似
        {
            var gl = new Rectangle(_btnLaunch.X - i, _btnLaunch.Y + i, _btnLaunch.Width + i * 2, _btnLaunch.Height + i);
            using var gp = Theme.Round(gl, Theme.RadiusBtnMain + i);
            using var pb = new Pen(Color.FromArgb(26, 217, 69, 159), 2f);
            g.DrawPath(pb, gp);
        }
        using (var path = Theme.Round(_btnLaunch, Theme.RadiusBtnMain))
        using (var b = Theme.PrimaryBrush(_btnLaunch))
        {
            g.FillPath(b, path);
            using var hl = new Pen(Color.FromArgb(60, 255, 255, 255), 1f);
            g.DrawPath(hl, path);
        }
        Theme.DrawText(g, "▶  启动游戏", _fSmall, Theme.OnAccent, _btnLaunch, StringAlignment.Center);

        string? blockReason = BlockReasonText();
        if (!clickable && blockReason.Length > 0)
            Theme.DrawText(g, blockReason, _fBadge, Theme.Block,
                new Rectangle(x, _btnLaunch.Bottom + S(4), w, S(14)));

        // 三个次按钮：一键保底 / 回滚上次 / 重扫目录
        int sy = r.Bottom - footH - subH;
        int bw = (w - S(20)) / 3;
        _btnSafe = new Rectangle(x, sy, bw, S(30));
        _btnRollback = new Rectangle(x + bw + S(10), sy, bw, S(30));
        _btnRescan = new Rectangle(x + (bw + S(10)) * 2, sy, bw, S(30));
        foreach (var (rect, text) in new[] { (_btnSafe, "一键保底"), (_btnRollback, "回滚上次"), (_btnRescan, "重扫目录") })
        {
            Theme.FillRound(g, rect, Theme.RadiusCtrl, Color.FromArgb(128, 52, 28, 72), Theme.Stroke);
            Theme.DrawText(g, text, _fBadge, Theme.TextSub, rect, StringAlignment.Center);
        }

        // 脚注：缓存一行 + 三个动作链接
        int fy = r.Bottom - footH + S(4);
        Theme.DrawText(g, "缓存：" + CacheTextLine(), _fBadge, Theme.TextDim, new Rectangle(x, fy, (int)(w * 0.62f), S(18)));
        int lx = r.Right - padIn;
        foreach (var link in new[] { "自检", "着色器", "运行任务" })
        {
            int lw = TextRenderer.MeasureText(link, _fBadge).Width;
            lx -= lw;
            Theme.DrawText(g, link, _fBadge, Theme.Pink, new Rectangle(lx, fy, lw, S(18)));
            lx -= S(14);
        }
        _btnRecheck = new Rectangle(r.Right - padIn - S(60), fy, S(60), S(18));
        _btnCache = _btnRecheck;
        _btnUpd = _btnRecheck;
    }

    /// <summary>
    /// 右卡「启动前体检」（定稿 655×626）：卡头 + 6 条体检（符号/名称/右值）
    /// + 汇总条 + 上次运行波形（粉色渐隐填充 + 2px 线，占了卡下半）。
    /// </summary>
    private void DrawRightCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int padIn = S(18);
        int x = r.X + padIn;
        int w = r.Width - padIn * 2;

        int headH = S(34);
        Theme.DrawText(g, "启动前体检", _fTitle, Theme.TextMain, new Rectangle(x, r.Y, w, headH));
        Theme.DrawText(g, "前三项阻断 · 后三项建议", _fBadge, Theme.TextDim,
            new Rectangle(x, r.Y, w, headH), StringAlignment.Far);
        using (var pen = new Pen(Theme.SoftLine, 1f)) g.DrawLine(pen, r.X + 1, r.Y + headH, r.Right - 1, r.Y + headH);

        int sumH = S(34);
        int histH = Math.Max(S(120), (int)(r.Height * 0.33f));
        int itemsTop = r.Y + headH + S(10);
        int itemsAvail = r.Bottom - sumH - histH - S(18) - itemsTop;
        int rowH = Math.Max(S(30), itemsAvail / Math.Max(1, _items.Count));

        _healthHits.Clear();
        int y = itemsTop;
        foreach (var it in _items)
        {
            if (y + rowH > r.Bottom - sumH - histH - S(8)) break;
            var row = new Rectangle(r.X + 1, y, r.Width - 2, rowH);
            string sym = it.State switch { CheckState.Pass => "✓", CheckState.Suggest => "!", _ => "✗" };
            var symColor = it.State switch { CheckState.Pass => Theme.Data, CheckState.Suggest => Theme.Warn, _ => Theme.Block };
            Theme.DrawText(g, sym, _fSmall, symColor, new Rectangle(x, y, S(16), rowH));
            Theme.DrawText(g, ItemTitle(it), _fSmall, it.State == CheckState.Block ? Theme.TextMain : Theme.TextSub,
                new Rectangle(x + S(22), y, (int)(w * 0.58f), rowH));
            string right = ActionWord(it);
            Theme.DrawText(g, right, _fBadge, symColor, new Rectangle(x, y, w, rowH), StringAlignment.Far);
            _healthHits.Add((row, it.Name));
            y += rowH;
        }

        // 汇总条
        int pass = _items.Count(i => i.State == CheckState.Pass);
        int sug = _items.Count(i => i.State == CheckState.Suggest);
        int blk = _items.Count(i => i.State == CheckState.Block);
        var sum = new Rectangle(x, r.Bottom - sumH - histH - S(10), w, sumH);
        Theme.FillRound(g, sum, Theme.RadiusPanel, Color.FromArgb(26, Theme.Pink), Color.FromArgb(70, Theme.Pink));
        string sumText = blk > 0
            ? $"{pass} 项通过 · {sug} 项建议处理 · {blk} 项阻断"
            : $"{pass} 项通过 · {sug} 项建议处理";
        Theme.DrawText(g, sumText, _fSmall, Theme.TextMain, new Rectangle(sum.X + S(14), sum.Y, sum.Width - S(28), sum.Height));
        Theme.DrawText(g, blk > 0 ? "启动被阻断" : "不影响启动", _fBadge, blk > 0 ? Theme.Block : Theme.TextSub,
            new Rectangle(sum.X + S(14), sum.Y, sum.Width - S(28), sum.Height), StringAlignment.Far);

        // 上次运行波形（定稿 .hist）：标题行 + 62px 填充曲线
        var hist = new Rectangle(x, sum.Bottom + S(8), w, histH);
        Theme.DrawText(g, "上次运行 " + LastRunText(), _fBadge, Theme.TextSub,
            new Rectangle(hist.X, hist.Y, (int)(hist.Width * 0.55f), S(16)));
        Theme.DrawText(g, "平均 — · 1% low —", _fBadge, Theme.TextDim,
            new Rectangle(hist.X, hist.Y, hist.Width, S(16)), StringAlignment.Far);

        var chart = new Rectangle(hist.X, hist.Y + S(18), hist.Width, hist.Bottom - hist.Y - S(18));
        var pts = new List<Point>();
        if (_items.Count > 0)
        {
            // 无真实会话采样时按定稿空态呈现：一条灰线 + 一句人话，不写开发态字样
            int mid = chart.Y + chart.Height / 2;
            for (int i = 0; i <= 40; i++)
                pts.Add(new Point(chart.X + chart.Width * i / 40, mid));
            Theme.DrawWave(g, chart, pts, Color.FromArgb(120, 122, 80, 160), 2f, fill: false);
            Theme.DrawText(g, "还没有运行记录，启动一次游戏后这里会画出曲线", _fBadge, Theme.TextDim,
                new Rectangle(chart.X, chart.Y + chart.Height / 2 - S(8), chart.Width, S(16)), StringAlignment.Center);
        }
    }

    /// <summary>定稿句式：结论短语 +（依据/当前值）。图上的字照抄，不写纯类别名。</summary>
    private string ItemTitle(HealthItem it)
    {
        var d = it.Detail ?? "";
        switch (it.Key)
        {
            case "dir":
                return string.IsNullOrWhiteSpace(_host.GameDir) ? "还没选目录" : "游戏目录含游戏数据";
            case "runtime":
                return "主程序与兼容层版本匹配";
            case "vcredist":
                return "运行库齐全";
            case "gpu":
                var v = FirstVersion(d);
                return v.Length > 0 ? "显卡驱动 " + v : "显卡驱动";
            case var k when k != null && k.Contains("page"):
                var mb = FirstNumber(d);
                if (it.State == CheckState.Pass) return mb > 0 ? "分页文件 " + mb + "MB" : "分页文件";
                return mb > 0 ? "分页文件 " + mb + "MB 低于建议值" : "分页文件低于建议值";
            case var g when g != null && g.Contains("pad"):
                return it.State == CheckState.Pass ? "手柄已识别" : "未检测到手柄";
            default:
                if (it.Name.Contains("手柄")) return it.State == CheckState.Pass ? "手柄已识别" : "未检测到手柄";
                return it.Name;
        }
    }

    /// <summary>右侧动作词按定稿：显卡驱动「建议更新」、手柄「快捷键方案」、分页文件「去设置」。</summary>
    private static string ActionWord(HealthItem it)
    {
        var k = it.Key ?? "";
        bool pass = it.State == CheckState.Pass;
        if (k.Contains("gpu")) return pass ? "通过" : "建议更新";
        if (k.Contains("pad")) return pass ? "通过" : "快捷键方案";
        if (k.Contains("page")) return pass ? "通过" : "去设置";
        if (pass) return "通过";
        return string.IsNullOrEmpty(it.ActionLabel) ? "建议处理" : it.ActionLabel!;
    }

    /// <summary>兼容层标识：取到版本写当前启动器名 + 版本，取不到写「版本未知」，不出现 v—。</summary>
    private string CompatText()
    {
        var v = _host.Probe().Version;
        return string.IsNullOrWhiteSpace(v) ? "版本未知" : "Darner v" + v;
    }
    private static string FirstVersion(string s)
    {
        var m = System.Text.RegularExpressions.Regex.Match(s ?? "", @"\d+\.\d+(\.\d+)*");
        return m.Success ? m.Value : "";
    }

    private static int FirstNumber(string s)
    {
        var m = System.Text.RegularExpressions.Regex.Match(s ?? "", @"\d{3,}");
        return m.Success && int.TryParse(m.Value, out var n) ? n : 0;
    }

    /// <summary>缓存脚注：定稿句式「无本机预编译记录 · 更新不自动清理」，有记录时改前半句。</summary>
    private string CacheTextLine()
    {
        var raw = CacheText();
        return raw.Contains("已创建") || raw.Length == 0
            ? "无本机预编译记录 · 更新不自动清理"
            : raw + " · 更新不自动清理";
    }
    private string BlockReasonText()
    {
        var b = _items.FirstOrDefault(i => i.State == CheckState.Block);
        if (b is null) return "";
        return "启动被阻断：" + b.Name + (string.IsNullOrEmpty(b.Detail) ? "" : "（" + b.Detail + "）");
    }

    /// <summary>长路径中间省略：保留盘符与末两级，中间用 … 代替。</summary>
    private static string TruncPath(string path, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(path)) return "还没选目录";
        if (path.Length <= maxLen) return path;
        var parts = path.Split('\\');
        if (parts.Length <= 3) return path;
        return parts[0] + "\\…\\" + string.Join("\\", parts.Skip(parts.Length - 2));
    }

    /// <summary>
    /// 顶部状态摘要条（原型 .headline）：启动台 · 状态 · 最近一次运行 · 缓存 · 更新，
    /// 右侧「重扫目录」。参数不在这里横排——参数在左栏 ② 摘要卡里。
    /// </summary>
    private void DrawStatusBar(Graphics g, Rectangle r, Dictionary<string, string> s)
    {
        Theme.FillRound(g, r, Theme.RadiusCtrl, Theme.Card, Theme.Stroke);
        // 左侧 3px 粉色标记（原型 .headline::before）
        using (var b = new SolidBrush(Theme.Pink))
            g.FillRectangle(b, new Rectangle(r.X + 1, r.Y + S(10), S(3), r.Height - S(20)));

        int x = r.X + S(16);
        int mid = r.Y + r.Height / 2;

        // 标题
        int titleW = (int)g.MeasureString("启动台", _fTitle).Width + S(12);
        Theme.DrawText(g, "启动台", _fTitle, Theme.TextMain, new Rectangle(x, r.Y, titleW, r.Height));
        x += titleW;

        // 状态 tag（四态）
        string[] tagText = { "空闲", "运行中", "需重启", "失败" };
        Color[] tagColor = { Theme.TextSub, Theme.Cyan, Theme.Warn, Theme.Block };
        int ti = (int)_state;
        int tw = (int)g.MeasureString(tagText[ti], _fBadge).Width + S(18);
        var tag = new Rectangle(x, mid - S(9), tw, S(18));
        Theme.FillRound(g, tag, Theme.RadiusBadge, Theme.Tint(tagColor[ti]), Theme.TintLine(tagColor[ti]));
        Theme.DrawText(g, tagText[ti], _fBadge, tagColor[ti], tag, StringAlignment.Center);
        x = tag.Right + S(6);

        // 右侧「重扫目录」先定位，留给摘要留白
        int rw = (int)g.MeasureString("重扫目录", _fSmall).Width + S(26);
        _btnRescan = new Rectangle(r.Right - S(12) - rw, mid - S(13), rw, S(26));
        int rightLimit = _btnRescan.X - S(12);

        // 三段摘要：最近一次运行 / 缓存 / 更新
        // ⑤ 顶部只留三段：状态 / 最近一次运行 / 缓存。
        // 「更新」已由底部运行轨道那格承担，同屏两处重复，这里去掉。
        DrawSep(g, ref x, r, mid, rightLimit);
        DrawPair(g, ref x, r, "最近一次运行", LastRunText(), Theme.TextMain, rightLimit);
        DrawSep(g, ref x, r, mid, rightLimit);
        DrawPair(g, ref x, r, "缓存", CacheText(), Theme.TextMain, rightLimit);

        DrawSecondary(g, _btnRescan, "重扫目录");
    }

    private void DrawSep(Graphics g, ref int x, Rectangle bar, int mid, int limit)
    {
        if (x + S(14) > limit) return;
        using var pen = new Pen(Theme.Stroke, 1f);
        g.DrawLine(pen, x + S(7), mid - S(7), x + S(7), mid + S(7));
        x += S(14);
    }

    private void DrawPair(Graphics g, ref int x, Rectangle bar, string k, string v, Color vColor, int limit)
    {
        int kw = (int)g.MeasureString(k, _fSmall).Width + S(6);
        int vw = (int)g.MeasureString(v, _fSmall).Width + S(4);
        if (x + kw + vw > limit) return;
        Theme.DrawText(g, k, _fSmall, Theme.TextSub, new Rectangle(x, bar.Y, kw, bar.Height));
        Theme.DrawText(g, v, _fSmall, vColor, new Rectangle(x + kw, bar.Y, vw, bar.Height));
        x += kw + vw;
    }

    /// <summary>卡片头：标题 + 右侧小字说明。（v4 §8：不设编号体系，无 ①②③ 角标）</summary>
    private void DrawCardHead(Graphics g, Rectangle card, int x, int y, int w, string title, string note)
    {
        Theme.DrawText(g, title, _fSection, Theme.TextMain, new Rectangle(x, y, w, S(18)));
        if (note.Length > 0)
            Theme.DrawText(g, note, _fBadge, Theme.TextDim, new Rectangle(x, y, w, S(18)), StringAlignment.Far);
    }

    /// <summary>摘要卡一行三列：参数 ｜ 值 ｜ 影响（1 : 1.2 : 2，影响列常显）。</summary>
    private void DrawKvRow(Graphics g, int x, int y, int w, int rowH,
        string k, string v, string impact, string[]? tags = null, Color[]? tagColors = null)
    {
        int kw = (int)(w * 0.238);
        int vw = (int)(w * 0.286);
        int iw = w - kw - vw;

        Theme.DrawText(g, k, _fSmall, Theme.TextSub, new Rectangle(x, y, kw - S(6), rowH));

        // 值
        int vx = x + kw;
        Theme.DrawText(g, v, _fMono, Theme.TextMain, new Rectangle(vx, y, vw - S(6), rowH));

        // 真状态徽标跟在值右边，放不下就不画（不挤影响列）
        if (tags is not null && tagColors is not null)
        {
            int tx = vx + Math.Min(vw - S(8), (int)g.MeasureString(v, _fMono).Width + S(6));
            for (int i = 0; i < tags.Length; i++)
            {
                if (tags[i].Length == 0) continue;
                int tw = (int)g.MeasureString(tags[i], _fBadge).Width + S(14);
                var t = new Rectangle(tx, y + (rowH - S(16)) / 2, tw, S(16));
                if (t.Right > x + kw + vw) break;
                var c = i < tagColors.Length ? tagColors[i] : Theme.TextDim;
                Theme.FillRound(g, t, Theme.RadiusBadge, Theme.Tint(c), Theme.TintLine(c));
                Theme.DrawText(g, tags[i], _fBadge, c, t, StringAlignment.Center);
                tx = t.Right + S(4);
            }
        }

        // 影响列常显（34 行高内两行 11px）
        DrawWrapped(g, impact, _fSmall, Theme.TextSub, new Rectangle(x + kw + vw, y, iw, rowH));
    }

    /// <summary>允许折行的文本绘制（Theme.DrawText 固定 NoWrap）。</summary>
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

    private string LastRunText()
    {
        try
        {
            var rec = Shell.ReadLast(_host.InstallRoot);
            if (rec is null) return "还没有记录";
            if (!DateTimeOffset.TryParse(rec.At, out var at)) return "还没有记录";
            var span = DateTimeOffset.Now - at;
            string when = span.TotalMinutes < 1 ? "刚刚"
                : span.TotalHours < 1 ? (int)span.TotalMinutes + " 分钟前"
                : span.TotalDays < 1 ? (int)span.TotalHours + " 小时前"
                : (int)span.TotalDays + " 天前";
            string how = rec.Status switch
            {
                "updated" => "已更新",
                "up-to-date" => "已是最新",
                "queued" => "排队中",
                "game-running" => "游戏运行中",
                "error" or "failed" => "异常退出",
                _ => rec.Status,
            };
            return when + " · " + how;
        }
        catch { return "还没有记录"; }
    }

    /// <summary>缓存大小要遍历目录，太重；这里只报目录是否已建，不阻塞重绘。</summary>
    private string CacheText()
    {
        var dir = _host.CacheDir;
        if (string.IsNullOrWhiteSpace(dir)) return "未创建";
        try { return Directory.Exists(dir) ? "已创建" : "未创建"; }
        catch { return "未知"; }
    }

    private string SaveDirText()
    {
        try
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GTA6Box", "data", "game");
        }
        catch { return "—"; }
    }

    private string RuntimeText()
    {
        try
        {
            var probe = _host.Probe();
            return probe.Version ?? "版本未知";
        }
        catch { return "版本未知"; }
    }

    /// <summary>紧凑档：1080×680 时内容高只有 570，行高与卡片高度整档收缩（两套常量，不等比缩放）。</summary>
    private bool Compact => Height < S(620);
    /// <summary>摘要行高：v4 结构清单 §1，两档统一 34（原 30 / 紧凑 26）。</summary>
    private int RowHs => S(34);
    private int DirCardH => S(Compact ? 96 : 112);
    private int LaunchBtnH => S(Compact ? 42 : 46);
    private int HealthRowH => S(Compact ? 28 : 32);

    private static string UpText(string up) => up switch
    {
        "native" => "原生",
        "quality" => "质量",
        "balanced" => "均衡",
        "performance" => "性能",
        "ultra performance" => "极致性能",
        _ => up,
    };

    private static string FgText(string fg) => fg switch
    {
        "off" => "关",
        "2x" => "2×",
        "3x" => "3×",
        "4x" => "4×",
        _ => fg,
    };

    private string DriveText()
    {
        try
        {
            var dir = _host.GameDir;
            if (string.IsNullOrWhiteSpace(dir)) return "未选择磁盘";
            var root = Path.GetPathRoot(dir);
            if (string.IsNullOrWhiteSpace(root)) return "未知磁盘";
            var d = new DriveInfo(root);
            return d.DriveFormat + " · 剩余 " + (d.AvailableFreeSpace / 1024.0 / 1024 / 1024).ToString("F0") + " GB";
        }
        catch { return "无法读取磁盘信息"; }
    }

    /// <summary>左栏两块：① 游戏目录（定高） ② 本机配置摘要（吃掉剩余高度）。</summary>
    private void DrawLeft(Graphics g, Rectangle r)
    {
        int gap = S(12);
        var s = SafeSettings();

        var dirCard = new Rectangle(r.X, r.Y, r.Width, DirCardH);
        DrawDirCard(g, dirCard, s);

        var sumCard = new Rectangle(r.X, dirCard.Bottom + gap, r.Width,
            Math.Max(S(200), r.Bottom - dirCard.Bottom - gap));
        DrawSummaryCard(g, sumCard, s);
    }

    /// <summary>① 游戏目录：路径 / 盘型与剩余 / 换目录 / 识别说明。</summary>
    private void DrawDirCard(Graphics g, Rectangle r, Dictionary<string, string> s)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(16), y = r.Y + S(12), w = r.Width - S(32);

        DrawCardHead(g, r, x, y, w, "游戏目录", "记住上次选择 · 只读，不写游戏目录");
        y += S(30);

        bool hasDir = !string.IsNullOrWhiteSpace(_host.GameDir);
        Theme.DrawText(g, hasDir ? _host.GameDir! : "还没选目录", _fMono,
            hasDir ? Theme.TextMain : Theme.TextDim, new Rectangle(x, y, (int)(w * 0.52), S(24)));

        int bw = (int)g.MeasureString("换目录", _fSmall).Width + S(24);
        _btnRepick = new Rectangle(r.Right - S(16) - bw, y + S(1), bw, S(24));
        string drive = DriveText();
        int dw = (int)g.MeasureString(drive, _fSmall).Width + S(12);
        Theme.DrawText(g, drive, _fSmall, Theme.TextSub,
            new Rectangle(_btnRepick.X - S(6) - dw, y, dw, S(24)), StringAlignment.Far);
        DrawSecondary(g, _btnRepick, "换目录");
        y += S(30);

        Theme.DrawText(g, hasDir
                ? "已识别游戏主程序与数据目录"
                : "还没有选择游戏目录，选好后会自动识别主程序与数据目录",
            _fBadge, Theme.TextDim, new Rectangle(x, y, w, S(16)));
    }

    /// <summary>② 本机配置摘要：6 行 + 启动按钮 + 说明 + 三个次级动作。</summary>
    private void DrawSummaryCard(Graphics g, Rectangle r, Dictionary<string, string> s)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(16), y = r.Y + S(12), w = r.Width - S(32);

        DrawCardHead(g, r, x, y, w, "本机配置摘要", "只读摘要 · 点任一行跳性能页");
        y += S(30);

        string tier = s.GetValueOrDefault("tier", "自动");
        string res = s.GetValueOrDefault("resolution", "1920x1080");
        string up = s.GetValueOrDefault("upscaler_mode", "performance");
        string fg = s.GetValueOrDefault("frame_generation", "2x");
        string budget = s.GetValueOrDefault("stream_budget", "—");
        string vram = s.GetValueOrDefault("vram_mb", "");
        string tierTag = vram.Length > 0 ? "本机 " + vram + "MB" : "本机档位未识别";

        int rowH = RowHs;
        DrawKvRow(g, x, y, w, rowH, "画质档位", tier,
            "按本机显存自动判定，改档位会连带重算分辨率与纹理",
            vram.Length > 0 ? Array.Empty<string>() : new[] { tierTag },
            vram.Length > 0 ? Array.Empty<Color>() : new[] { Theme.TextDim });
        y += rowH;
        DrawKvRow(g, x, y, w, rowH, "输出 · 超分", res,
            "8GB 及以下封顶 1080p，16:10 屏按同比例给出");
        y += rowH;
        DrawKvRow(g, x, y, w, rowH, "帧生成 · 上限", FgText(fg),
            "开 3 倍会爆显存并锁帧；上限由启动器注入，工具内不可改");
        y += rowH;
        // L-1：1080 断点隐藏「流式加载预算」行，右栏覆盖卡已承担该信息
        if (!Compact)
        {
            DrawKvRow(g, x, y, w, rowH, "流式加载预算", budget,
                "低于 2048 会持续拒绝流送，人物建筑糊成色块",
                new[] { "服务端" }, new[] { Theme.Warn });
            y += rowH;
        }
        DrawKvRow(g, x, y, w, rowH, "存档位", SaveDirText(),
            "每日自动备份一份，保留最近 5 份；运行中禁止恢复");
        y += rowH;
        DrawKvRow(g, x, y, w, rowH, "兼容层版本", RuntimeText(),
            "保留最近 3 个版本，切换前自动快照");
        // 1080 档：把按钮组下压，把底部留白匀到行距里（ui设计师 建议项）
        y += rowH + S(Compact ? 28 : 6);

        // 主按钮
        _btnLaunch = new Rectangle(x, y, w, LaunchBtnH);
        bool clickable = LaunchClickable();
        using (var path = Theme.Round(_btnLaunch, Theme.RadiusCtrl))
        {
            if (clickable)
            {
                using var brush = Theme.PrimaryBrush(_btnLaunch);
                g.FillPath(brush, path);
                Theme.DrawText(g, LaunchButtonText(), _fTitle, Theme.OnAccent, _btnLaunch, StringAlignment.Center);
            }
            else
            {
                using var brush = new SolidBrush(Theme.DisabledBtnBg);
                g.FillPath(brush, path);
                using (var pen = new Pen(Theme.DisabledStroke, 1f)) g.DrawPath(pen, path);
                Theme.DrawText(g, LaunchButtonText(), _fTitle, Theme.DisabledText, _btnLaunch, StringAlignment.Center);
                if (_state == LaunchState.Running)
                {
                    // 低调运行标识：右侧一个 6px 青点 + 小字，不抢按钮主体的视觉
                    var dot = new Rectangle(_btnLaunch.Right - S(74),
                        _btnLaunch.Y + _btnLaunch.Height / 2 - S(3), S(6), S(6));
                    using var b = new SolidBrush(Theme.Cyan);
                    g.FillEllipse(b, dot);
                    Theme.DrawText(g, "运行中", _fBadge, Theme.Cyan,
                        new Rectangle(_btnLaunch.Right - S(64), _btnLaunch.Y, S(56), _btnLaunch.Height));
                }
            }
        }
        y += LaunchBtnH + S(4);

        var hint = LaunchHint();
        Theme.DrawText(g, hint.Text, _fSmall, hint.Color, new Rectangle(x, y, w, S(18)));
        y += S(24);

        int bw = (w - S(12)) / 3;
        _btnSafe = new Rectangle(x, y, bw, S(30));
        _btnRollback = new Rectangle(x + bw + S(6), y, bw, S(30));
        _btnCache = new Rectangle(x + (bw + S(6)) * 2, y, bw, S(30));
        DrawSecondary(g, _btnSafe, "一键保底");
        DrawSecondary(g, _btnRollback, "回滚上次");
        DrawSecondary(g, _btnCache, "清空着色器缓存");
    }

    private void DrawSecondary(Graphics g, Rectangle r, string text)
    {
        Theme.FillRound(g, r, Theme.RadiusBadge, Theme.Card, Theme.Stroke);
        Theme.DrawText(g, text, _fSmall, Theme.TextSub, r, StringAlignment.Center);
    }

    /// <summary>右栏三段：③ 启动前体检 → 受服务端参数覆盖 → 更新条。覆盖卡无内容也占位，不改高度。</summary>
    private void DrawRight(Graphics g, Rectangle r)
    {
        int gap = S(12);
        int miniH = S(Compact ? 46 : 52);

        int healthH = Math.Min(r.Height, S(80) + _items.Count * HealthRowH);
        var health = new Rectangle(r.X, r.Y, r.Width, healthH);
        DrawHealthCard(g, health);

        int ovrTop = health.Bottom + gap;
        int ovrBottom = r.Bottom - miniH - gap;
        var ovr = new Rectangle(r.X, ovrTop, r.Width, Math.Max(S(96), ovrBottom - ovrTop));
        DrawOverridesCard(g, ovr);

        var mini = new Rectangle(r.X, r.Bottom - miniH, r.Width, miniH);
        DrawUpdateMiniBar(g, mini);
    }

    private void DrawHealthCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(16), y = r.Y + S(14), w = r.Width - S(32);

        DrawCardHead(g, r, x, y, w, "启动前体检", "前三项阻断 · 后三项建议");
        y += S(30);
        _healthHits.Clear();
        foreach (var it in _items)
        {
            // 状态符号：通过 = 勾，建议 = 感叹号，阻断 = 叉
            string sym = it.State switch
            {
                CheckState.Pass => "✓",
                CheckState.Suggest => "!",
                _ => "✕",
            };
            Color col = it.State switch
            {
                CheckState.Pass => Theme.Pink,
                CheckState.Suggest => Theme.Warn,
                _ => Theme.Block,
            };
            Theme.DrawText(g, sym, _fBody, col, new Rectangle(x, y, S(18), HealthRowH));
            int nameW = Math.Max(S(116), (int)g.MeasureString(it.Name, _fBody).Width + S(8));
            Theme.DrawText(g, it.Name, _fBody, Theme.TextMain,
                new Rectangle(x + S(22), y, nameW, HealthRowH));

            // 右侧状态词（通过 / 建议处理 / 阻断），建议与阻断项再挂「查看」
            string status = it.State switch
            {
                CheckState.Pass => "通过",
                CheckState.Suggest => "建议处理",
                _ => "阻断",
            };
            int statusW = S(66);
            string actText = it.ActionLabel ?? "";
            int actW = actText.Length > 0 ? (int)g.MeasureString(actText, _fBadge).Width + S(14) : 0;
            int statusX = r.Right - S(16) - actW - (actW > 0 ? S(8) : 0) - statusW;
            Theme.DrawText(g, status, _fSmall, col, new Rectangle(statusX, y, statusW, HealthRowH), StringAlignment.Far);
            // ⑥ 六项**全部**可点（领导要求"每一项自己可点"）；有 ActionLabel 的额外显示动作文字与 ›
            _healthHits.Add((new Rectangle(x, y, w, HealthRowH), it.Name));
            if (actW > 0)
            {
                var act = new Rectangle(r.Right - S(16) - actW, y + (HealthRowH - S(20)) / 2, actW, S(20));
                Theme.DrawText(g, actText, _fBadge, Theme.Accent, act, StringAlignment.Center);
                Theme.DrawText(g, "›", _fBody, Theme.Accent,
                    new Rectangle(r.Right - S(14), y, S(12), HealthRowH));
            }

            // 中段留给 detail（比状态词信息量大，别丢）
            int detailW = w - S(22) - nameW - statusW - actW - S(20);
            Theme.DrawText(g, it.Detail, _fBadge, Theme.TextDim,
                new Rectangle(x + S(22) + nameW, y, Math.Max(S(40), detailW), HealthRowH));
            y += HealthRowH;
        }

        // 右栏只给中性统计，阻断原因只在左栏按钮下方出现一次（规则 R2）
        y += S(4);
        int pass = _items.Count(i => i.State == CheckState.Pass);
        int suggest = _items.Count(i => i.State == CheckState.Suggest);
        int block = _items.Count(i => i.State == CheckState.Block);
        var parts = new List<string> { pass + " 项通过" };
        if (block > 0) parts.Add(block + " 项阻断");
        if (suggest > 0) parts.Add(suggest + " 项建议");

        int rbw = (int)g.MeasureString("重新体检", _fSmall).Width + S(24);
        _btnRecheck = new Rectangle(r.Right - S(16) - rbw, y - S(6), rbw, S(24));
        Theme.DrawText(g, string.Join("，", parts), _fSmall,
            block > 0 ? Theme.Warn : Theme.Cyan,
            new Rectangle(x, y, w - rbw - S(12), S(18)));
        DrawSecondary(g, _btnRecheck, "重新体检");
    }

    /// <summary>受服务端参数覆盖：原型固定三行（预算 / 下发时间 / 说明）。无覆盖也占位。</summary>
    private void DrawOverridesCard(Graphics g, Rectangle r)
    {
        Theme.DrawGlassCard(g, r, Theme.RadiusPanel);
        int x = r.X + S(16), y = r.Y + S(12), w = r.Width - S(32);
        var items = ServerOverrides;
        bool has = items is not null && items.Count > 0;

        Theme.DrawText(g, has ? "受服务端参数覆盖 " + items!.Count + " 项" : "受服务端参数覆盖",
            _fSection, Theme.TextMain, new Rectangle(x, y, w, S(18)));
        Theme.DrawText(g, "本地改无效 · 覆盖前已进草稿的会被移出", _fBadge, Theme.TextDim,
            new Rectangle(x, y, w, S(18)), StringAlignment.Far);
        y += S(28);

        int rowH = S(Compact ? 24 : 26);
        int kw = S(104);

        // 1 流式加载预算
        string budget = items is not null && items.TryGetValue("stream_budget", out var bv) ? bv : "—";
        Theme.DrawText(g, "流式加载预算", _fSmall, Theme.TextSub, new Rectangle(x, y, kw, rowH));
        int bx = x + kw;
        int bwid = (int)g.MeasureString(budget, _fMono).Width + S(8);
        Theme.DrawText(g, budget, _fMono, Theme.Cyan, new Rectangle(bx, y, bwid, rowH));
        bx += bwid + S(4);
        int t1 = (int)g.MeasureString("本机推导 4096", _fBadge).Width + S(16);
        var tag1 = new Rectangle(bx, y + (rowH - S(17)) / 2, t1, S(17));
        if (tag1.Right < x + w) DrawTag(g, tag1, "本机推导 4096", Theme.TextDim);
        bx = tag1.Right + S(6);
        int t2 = (int)g.MeasureString("服务端", _fBadge).Width + S(16);
        var tag2 = new Rectangle(bx, y + (rowH - S(17)) / 2, t2, S(17));
        if (tag2.Right < x + w) DrawTag(g, tag2, "服务端", has ? Theme.Cyan : Theme.TextDim);
        y += rowH;

        // 2 下发时间
        Theme.DrawText(g, "下发时间", _fSmall, Theme.TextSub, new Rectangle(x, y, kw, rowH));
        Theme.DrawText(g, has ? "随本批次统一下发" : "尚未下发", _fSmall,
            has ? Theme.TextMain : Theme.TextDim, new Rectangle(x + kw, y, w - kw, rowH));
        y += rowH;

        // 3 说明（L-2：1080 断点隐藏，优先级口径已写进 PRD 与性能页）
        if (!Compact)
        {
            Theme.DrawText(g, "说明", _fSmall, Theme.TextSub, new Rectangle(x, y, kw, rowH));
            Theme.DrawText(g, "优先级 覆盖 > 档位推导 > 用户设置；如需改动请联系运营", _fBadge, Theme.TextDim,
                new Rectangle(x + kw, y, w - kw, rowH));
        }
    }

    private void DrawTag(Graphics g, Rectangle t, string text, Color c)
    {
        Theme.FillRound(g, t, Theme.RadiusBadge, Theme.Tint(c), Theme.TintLine(c));
        Theme.DrawText(g, text, _fBadge, c, t, StringAlignment.Center);
    }

    /// <summary>更新条：左侧状态点 + 标题 + 副行，右侧「查看更新状态」。</summary>
    private void DrawUpdateMiniBar(Graphics g, Rectangle r)
    {
        Theme.FillRound(g, r, Theme.RadiusCtrl, Theme.Card, Theme.Stroke);
        var (title, sub, dot) = UpdateLine();
        int cy = r.Y + r.Height / 2;
        using (var b = new SolidBrush(dot))
            g.FillEllipse(b, new Rectangle(r.X + S(14), cy - S(3), S(6), S(6)));

        int bw = (int)g.MeasureString("查看更新状态", _fSmall).Width + S(24);
        _btnUpd = new Rectangle(r.Right - S(12) - bw, cy - S(13), bw, S(26));

        int x = r.X + S(28);
        int textW = _btnUpd.X - S(10) - x;
        Theme.DrawText(g, title, _fSmall, Theme.TextMain, new Rectangle(x, r.Y, textW, S(20)));
        if (sub.Length > 0)
            Theme.DrawText(g, "当前 " + sub, _fBadge, Theme.TextDim,
                new Rectangle(x, r.Y + S(18), textW, S(16)));
        DrawSecondary(g, _btnUpd, "查看更新状态");
    }

    /// <summary>
    /// mini 条文案。只读 Shell.ReadLast 的真实记录。
    /// 排队位次与预计时长没有服务端值就不显示——不自算，也不把 retry_after 当 ETA。
    /// </summary>
    private (string Title, string Sub, Color Dot) UpdateLine()
    {
        try
        {
            var rec = Shell.ReadLast(_host.InstallRoot);
            if (rec is null) return ("更新 · 还没有检查过", "", Theme.TextDim);
            switch (rec.Status)
            {
                case "up-to-date":
                    return ("更新 · 已是最新", "检查于 " + ShortTime(rec.At), Theme.Cyan);
                case "updated":
                    return ("更新 · 已更新到 " + (rec.To ?? "最新"),
                        rec.Bytes > 0 ? MbText(rec.Bytes) : "", Theme.Cyan);
                case "queued":
                    if (ServerQueue is { } q)
                        return ("更新 · 排队第 " + q.Ahead + " 位",
                            "约 " + Math.Max(1, q.EtaSeconds / 60) + " 分钟", Theme.Warn);
                    return ("更新 · 排队中", "等待服务端下发位次", Theme.Warn);
                case "game-running":
                    return ("更新 · 游戏中已跳过", "结束游戏后自动继续", Theme.TextSub);
                case "failed":
                case "error":
                    return ("更新 · 失败", rec.Error ?? "原因未知", Theme.Block);
                default:
                    return ("更新 · " + rec.Status, "", Theme.TextSub);
            }
        }
        catch { return ("更新 · 状态未知", "", Theme.TextDim); }
    }

    private static string ShortTime(string at)
        => DateTimeOffset.TryParse(at, out var t) ? t.LocalDateTime.ToString("MM-dd HH:mm") : at;

    private static string MbText(long bytes) => (bytes / 1024.0 / 1024.0).ToString("F1") + " MB";

    private Dictionary<string, string> SafeSettings()
    {
        var d = new Dictionary<string, string>();
        try
        {
            foreach (var kv in _host.ReadSettings()) d[kv.Key] = kv.Value;
        }
        catch { }
        return d;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (_btnLaunch.Contains(e.Location))
        {
            // 命中与视觉共用同一个判定：运行中不响应，未开始仍受体检阻断约束
            if (LaunchClickable()) LaunchRequested?.Invoke();
            return;
        }
        if (_btnRescan.Contains(e.Location)) { ActionRequested?.Invoke("rescan"); return; }
        // ⑥ 体检项整行点击 → 跳到对应域
        foreach (var (rect, name) in _healthHits)
        {
            if (!rect.Contains(e.Location)) continue;
            JumpToDomain?.Invoke(TargetDomain(name));
            return;
        }
        if (_btnRepick.Contains(e.Location)) { ActionRequested?.Invoke("repick"); return; }
        if (_btnRecheck.Contains(e.Location)) { ActionRequested?.Invoke("recheck"); return; }
        if (_btnUpd.Contains(e.Location)) { ActionRequested?.Invoke("update"); return; }
        if (_btnSafe.Contains(e.Location)) { ActionRequested?.Invoke("safe"); return; }
        if (_btnRollback.Contains(e.Location)) { ActionRequested?.Invoke("rollback"); return; }
        if (_btnCache.Contains(e.Location)) { ActionRequested?.Invoke("clearcache"); return; }
    }
}

/// <summary>XInput 探测，只用来判断有没有手柄。</summary>
internal static class XPad
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct State
    {
        public uint dwPacketNumber;
        public ushort wButtons;
        public byte bLeftTrigger, bRightTrigger;
        public short sThumbLX, sThumbLY, sThumbRX, sThumbRY;
    }

    [System.Runtime.InteropServices.DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern int XInputGetState14(uint idx, out State state);

    public static bool GetState(uint index, out State state)
    {
        state = default;
        try { return XInputGetState14(index, out state) == 0; }
        catch { return false; }
    }
}
