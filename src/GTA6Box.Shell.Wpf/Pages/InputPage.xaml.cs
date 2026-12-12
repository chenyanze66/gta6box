using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Threading.Tasks;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>输入：键位只读表 + 输入设备 + 手柄键位 + 已知问题。改键后置，界面不给假入口。</summary>
public partial class InputPage : UserControl
{
    /// <summary>安装根（由 PageFactory 注入），重新检测与定位键位配置要用。</summary>
    public string Root { get; set; } = "";

    /// <summary>跳域请求（去启动游戏 / 快捷键方案回跳）。</summary>
    public event Action<NavTarget>? ActionRequestedNav;

    public InputPage()
    {
        InitializeComponent();
        // 只认"当前加载中"的实例：切页会重建页面，指向已卸载的旧实例会让异步续体直接 return
        Loaded += (_, _) => LastForTest = this;
        Unloaded += (_, _) => { if (ReferenceEquals(LastForTest, this)) LastForTest = null; };
        // 手柄热插拔：设备变化后外壳会让体检执行器重跑一轮，这里跟着刷新本页
        Loaded += (_, _) => HealthRunner.Completed += OnHealthDone;
        Unloaded += (_, _) => HealthRunner.Completed -= OnHealthDone;
        Loaded += (_, _) => FitRightColumn();
        SizeChanged += (_, _) => FitRightColumn();
    }

    /// <summary>
    /// 1080×680 下右栏三卡合计比可用高多 18px（实测 `OUT:Grid@663>645`）。
    /// 窄档把卡内上下内边距 12→8、卡间距 10→6 赚回来；1280 档一个像素不动。
    /// </summary>
    private void FitRightColumn()
    {
        if (FindName("RightCol") is not Grid g) return;
        bool narrow = Breakpoint.IsNarrow(this);
        var pad = narrow ? new Thickness(16, 8, 16, 8) : new Thickness(16, 12, 16, 12);
        double gap = narrow ? 6 : 10;
        foreach (var b in g.Children.OfType<Border>()) b.Padding = pad;
        for (int i = 1; i < g.RowDefinitions.Count; i += 2)
            if (Math.Abs(g.RowDefinitions[i].Height.Value - gap) > 0.1)
                g.RowDefinitions[i].Height = new GridLength(gap);
    }

    private void OnHealthDone(UiSnapshot snap, DateTime at)
    {
        if (!IsLoaded) return;
        Apply(snap);
    }

    // ── 两张键位表（产品 §12.2）：动作名相同，各 9 行，只换中间与说明两列 ──
    private static readonly (string Key, string Note)[] KbTable =
    {
        ("W / A / S / D", "八个方向；蹲下另按 Ctrl"),
        ("鼠标", "灵敏度在游戏内单独调"),
        ("左 Shift", "连按可短距离加速"),
        ("空格", "靠近矮墙时变翻越"),
        ("E", "拾取、开车门、对话"),
        ("Q", "滚轮也可循环切换"),
        ("F", "靠近车辆再按才生效"),
        ("M", "导航、标记与快速移动"),
        ("方向键上", "拍照、联系人与任务"),
    };

    private static readonly (string Xbox, string Ps, string Note)[] PadTable =
    {
        ("左摇杆", "左摇杆", "推满为跑"),
        ("右摇杆", "右摇杆", "灵敏度在游戏内单独调"),
        ("L3（左摇杆按下）", "L3（左摇杆按下）", "连按可短距离加速"),
        ("A", "×", "靠近矮墙时变翻越"),
        ("X", "□", "拾取、开车门、对话"),
        ("Y", "△", "方向键左右也可循环"),
        ("B", "○", "靠近车辆再按才生效"),
        ("View / Back", "触摸板左侧", "导航、标记与快速移动"),
        ("方向键上", "方向键上", "拍照、联系人与任务"),
    };

    /// <summary>手动切过哪张表：null = 没切过，跟随活跃输入（只在本会话记住，产品 §12.1）。</summary>
    private static bool? _manualPad;

    /// <summary>门禁用：把手动选择清回"没切过"，好验证"接上手柄自动出手柄表"。</summary>
    public static void ResetManualChoiceForTest() => _manualPad = null;

    private bool _showPad;
    private GamepadInfo _pad = GamepadInfo.None;
    private bool _checking;

    private bool IsPlayStation =>
        _pad.Name.Contains("dualsense", StringComparison.OrdinalIgnoreCase)
        || _pad.Name.Contains("dualshock", StringComparison.OrdinalIgnoreCase)
        || _pad.Name.Contains("playstation", StringComparison.OrdinalIgnoreCase);

    /// <summary>按当前该显示哪张表重画：中间列键位、说明列、分段控件、卡头两行。</summary>
    private void RenderTable()
    {
        bool pad = _showPad && _pad.Connected;
        for (int i = 0; i < 9; i++)
        {
            int n = i + 1;
            if (FindName("Key" + n) is not TextBlock cell || FindName("Note" + n) is not TextBlock note) continue;
            if (pad)
            {
                cell.Text = IsPlayStation ? PadTable[i].Ps : PadTable[i].Xbox;
                note.Text = PadTable[i].Note;
            }
            else
            {
                cell.Text = KbTable[i].Key;
                note.Text = KbTable[i].Note;
            }
        }

        // 卡头：当前用的是什么 + 次行方案说明（设备名过长截断，全文进 tooltip）
        string shown = pad ? Short(_pad.Name) : "键鼠";
        CurInput.Text = "当前：" + shown;
        CurInput.ToolTip = pad ? _pad.Name : null;
        SchemeNote.Text = pad
            ? "手柄键位（" + (IsPlayStation ? "PlayStation 布局" : "Xbox 布局") + "）· 以游戏内设置为准"
            : "默认键位 · 以游戏内设置为准";

        // 分段控件：未接手柄时「手柄」段真禁用，不画可用态
        bool canPad = _pad.Connected;
        if (FindName("BtnSegPad") is Button segPad)
        {
            segPad.IsEnabled = canPad;
            segPad.ToolTip = canPad ? null : "未检测到手柄";
        }
        ApplySegStyle(FindName("BtnSegKb") as Button, FindName("TxtSegKb") as TextBlock, !pad);
        ApplySegStyle(FindName("BtnSegPad") as Button, FindName("TxtSegPad") as TextBlock, pad);
    }

    private static void ApplySegStyle(Button? b, TextBlock? t, bool selected)
    {
        if (b is not null) b.Style = (Style)b.FindResource(selected ? "Btn.MainGhost" : "Btn.Ghost");
        if (t is not null)
        {
            var key = selected ? "B.Ink" : "B.Ink3";
            try { t.Foreground = (System.Windows.Media.Brush)t.FindResource(key); } catch { }
        }
    }

    private static string Short(string s) => s.Length <= 22 ? s : s[..21] + "…";

    private void OnSegKb(object sender, RoutedEventArgs e)
    {
        _manualPad = false;
        _showPad = false;
        RenderTable();
        ShellStatus.Note("键位表已切到键鼠");
    }

    private void OnSegPad(object sender, RoutedEventArgs e)
    {
        if (!_pad.Connected) return;   // 禁用段不响应
        _manualPad = true;
        _showPad = true;
        RenderTable();
        ShellStatus.Note("键位表已切到手柄");
    }

    public void Apply(UiSnapshot s)
    {
        _pad = s.Pad;
        // 活跃输入决定默认表：拔掉手柄一律回键鼠；接着手柄且用户没手选过，就默认手柄表
        _showPad = s.Pad.Connected && (_manualPad ?? true);
        RenderTable();

        // 三档：已识别（带设备名）/ 识别到设备但不可用 / 没接手柄。看探测结果，不看标题里有没有某个词。
        VtPad.Text = _pad.Connected ? "已识别" : _pad.Present ? "识别到设备但不可用" : "未检测到手柄";
        VtPad.Foreground = (System.Windows.Media.Brush)FindResource(_pad.Connected ? "B.Cyan" : "B.Warn");
        VtPadName.Text = _pad.Connected && _pad.Name.Length > 0 ? _pad.Name : "没接手柄";
        VtPadKind.Text = _pad.Connected ? _pad.Kind + " · " + _pad.Transport : "—";
        VtScheme.Text = _pad.Connected ? "手柄" : "键鼠";
        VtPadHint.Text = _pad.Connected
            ? "已识别到 " + _pad.Name + "。键位按手柄方案生效，键位本身在游戏内设置里改。"
            : _pad.Present
                ? "系统里有这个设备但读不到按键。换一个 USB 口、装一次官方驱动再看；也可以直接用键鼠。"
                : "接上手柄会自动识别，不用重启本工具；识别到之后键位会切到手柄方案。";

        ShowKeyState();
    }

    /// <summary>键位配置能不能读到：读不到就说真实原因并给下一步，不装作有数据。</summary>
    private void ShowKeyState()
    {
        var installRoot = RuntimeSetup.InstallRoot(Root);
        var controls = Path.Combine(installRoot, "controls.example.ini");
        bool ok = File.Exists(controls);
        if (ok)
        {
            TxtInputNote.Text = "这一页只展示当前键位；要改键，请到游戏内设置里改。";
            TxtInputNote.Foreground = (System.Windows.Media.Brush)FindResource("B.Ink3");
            if (FindName("BtnGoLaunchFromInput") is Button b) b.Visibility = Visibility.Collapsed;
            return;
        }
        TxtInputNote.Text = "没找到键位配置，当前显示的是游戏默认键位；进一次游戏后这里会读到你的实际键位。";
        TxtInputNote.Foreground = (System.Windows.Media.Brush)FindResource("B.Warn");
        if (FindName("BtnGoLaunchFromInput") is Button go) go.Visibility = Visibility.Visible;
    }

    private void OnRecheck(object sender, RoutedEventArgs e)
    {
        if (_checking) return;
        RunRecheck();
    }

    /// <summary>
    /// 「重新检测」两者都检（产品 §12.3）：① 手柄在位与型号（走体检执行器，与体检第 6 项同一份）；
    /// ② 键鼠按键配置是否可得。完成给「检测于 HH:mm」，期间按钮真禁用（单飞）。
    /// </summary>
    private async void RunRecheck()
    {
        await RunRecheckCore();
    }

    /// <summary>门禁：直接驱动一次「重新检测」，不依赖按钮点击（切页会重建页面，点击的异步续体可能落到旧实例）。</summary>
    public Task RunRecheckForTest() => RunRecheckCore();

    /// <summary>最近一个实例：门禁在页面被重建后还能抓住当前这页。</summary>
    public static InputPage? LastForTest { get; private set; }

    private async Task RunRecheckCore()
    {
        _checking = true;
        var btn = FindName("BtnRecheckInput") as Button;
        if (btn is not null)
        {
            btn.IsEnabled = false;
            if (btn.Content is TextBlock inner) inner.Text = "检测中…";
        }
        if (FindName("DetectedAt") is TextBlock at) at.Visibility = Visibility.Collapsed;

        UiSnapshot snap = UiSnapshot.Empty;
        try { snap = await HealthRunner.RunAsync(Root, sync: false); }
        catch { snap = UiSnapshot.Empty; }

          _checking = false;
          // 先恢复按钮状态：它不依赖页面是否还在可视树上。
          // 之前这句「先 return」写在恢复前面，页面被切页重建时按钮会永远停在「检测中…」的禁用态。
          if (btn is not null) btn.IsEnabled = true;
          if (!IsLoaded) return;
          Apply(snap);
        ShowKeyState();
        if (FindName("DetectedAt") is TextBlock at2)
        {
            at2.Text = "检测于 " + DateTime.Now.ToString("HH:mm");
            at2.Visibility = Visibility.Visible;
        }
        if (btn is not null)
        {
            btn.IsEnabled = true;
            if (btn.Content is TextBlock inner) inner.Text = "重新检测";
        }
        ShellStatus.Note("检测完成 · 手柄" + (_pad.Connected ? "已识别" : "未接") + " · " + snap.Summary);
    }

    private void OnGoLaunch(object sender, RoutedEventArgs e)
    {
        ShellStatus.Note("去启动游戏");
        ActionRequestedNav?.Invoke(NavTarget.Launch);
    }
}
