using System;
using System.Windows;
using System.Windows.Controls;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>我的：关于 / 更新 / 合规声明 / 即将上线 / 本机环境 / 运行与缓存，全部本机已有信息。</summary>
public partial class MinePage : UserControl
{
    /// <summary>安装根（由 PageFactory 注入）。</summary>
    public string Root { get; set; } = "";

    /// <summary>最近一个实例：门禁要读它显示的运行环境串，验证三处同源。</summary>
    public static MinePage? Last { get; private set; }
    public string CompatText => VtCompat.Text;
    public string BuildText => VtBuild.Text;
    /// <summary>构建标签行是否显示（BUILD 与二进制冲突时必须整行隐藏）。</summary>
    public bool BuildRowVisible => RowBuild.Visibility == Visibility.Visible;

    public MinePage()
    {
        InitializeComponent();
        Last = this;
        // 四态与启动台主按钮、顶部状态条同一份状态，这里只显示
        Loaded += (_, _) => Authorization.Changed += OnAuthChanged;
        Unloaded += (_, _) => Authorization.Changed -= OnAuthChanged;
    }

    private void OnAuthChanged(AuthState _)
    {
        if (IsLoaded) RefreshAuthBlock();
    }

    /// <summary>激活块：状态 + 掩码码尾号 + 最近复核时间 + 对应动作（不自己算状态）。</summary>
    private void RefreshAuthBlock()
    {
        var state = Authorization.Current;
        if (FindName("VtAuthState") is TextBlock st)
        {
            st.Text = state switch
            {
                AuthState.Active => "已激活",
                AuthState.Disabled => "已停用",
                AuthState.Unknown => "待确认",
                _ => "未激活",
            };
            try
            {
                st.Foreground = (System.Windows.Media.Brush)FindResource(
                    state == AuthState.Disabled ? "B.Block" : state == AuthState.Active ? "B.Cyan" : "B.Warn");
            }
            catch { }
        }
        if (FindName("VtAuthCode") is TextBlock code) code.Text = Authorization.MaskedCode.Length > 0 ? Authorization.MaskedCode : "—";
        if (FindName("VtAuthAt") is TextBlock at)
            at.Text = Authorization.LastCheckedAt == default ? "—" : Authorization.LastCheckedAt.ToString("HH:mm");
        if (FindName("TxtAuthMine") is TextBlock btn)
            btn.Text = state switch
            {
                AuthState.Active => "已激活",
                AuthState.Disabled => "重新激活",
                AuthState.Unknown => "重试",
                _ => "输入激活码",
            };
        if (FindName("BtnAuthMine") is Button b) b.IsEnabled = state != AuthState.Active;
        if (FindName("BtnAuthMine") is Button nb)
            System.Windows.Automation.AutomationProperties.SetName(nb,
                state switch
                {
                    AuthState.Active => "已激活",
                    AuthState.Disabled => "重新激活",
                    AuthState.Unknown => "重试",
                    _ => "输入激活码",
                });
    }

    private async void OnAuthMine(object sender, RoutedEventArgs e)
    {
        if (Authorization.Current == AuthState.Unknown)
        {
            await Authorization.CheckAsync(Root, force: true);
            RefreshAuthBlock();
            ShellStatus.Note("已重新确认授权状态");
            return;
        }
        var owner = Window.GetWindow(this);
        var dlg = new ActivationWindow(Root, owner);
        dlg.Closed += async (_, _) =>
        {
            if (!dlg.Succeeded) return;
            await Authorization.CheckAsync(Root, force: true);
            RefreshAuthBlock();
            ShellStatus.Note("激活成功");
        };
        dlg.Show();
    }

    public void Apply(UiSnapshot s)
    {
        VtShell.Text = s.ShellVer;
        VtPack.Text = s.PayloadVer;
        VtCompat.Text = s.Compat;
        VtBuild.Text = s.BuildLabel;
        // BUILD.txt 与二进制冲突时 buildLabel 为空：整行隐藏（不写「未知」、不加提示）
        bool showBuild = !string.IsNullOrWhiteSpace(s.BuildLabel);
        RowBuild.Visibility = showBuild ? Visibility.Visible : Visibility.Collapsed;
        TxtBuildNote.Visibility = showBuild ? Visibility.Visible : Visibility.Collapsed;
        VtUpdateState.Text = s.UpdateState;
        VtUpdateDesc.Text = s.UpdateDesc;
        VtVram.Text = s.VramText;
        VtDrive.Text = s.DriveInfo;
        VtGameDir.Text = s.GameDir;
        VtLastRun.Text = s.LastRunLine;
        // 缓存这行在我的页不再显示内部规则（产品 §7.1.1：这类概念只留性能页着色器块）
        VtCache.Text = "";
        VtCache.Visibility = Visibility.Collapsed;
        RefreshAuthBlock();
        VtDirState.Text = s.DirState;
        ShowInstallPath();   // Root 由对象初始化器在构造后赋值，所以在这里读
    }

    /// <summary>安装位置只显示盘符 + 末段，完整路径留 tooltip（界面不露绝对路径）。</summary>
    private void ShowInstallPath()
    {
        if (string.IsNullOrWhiteSpace(Root))
        {
            VtInstall.Text = "—";
            VtInstall.ToolTip = null;
            return;
        }
        VtInstall.Text = UiSnapshot.ShortPath(Root);
        VtInstall.ToolTip = Root;
    }

    /// <summary>检查更新：只读本机已装版本并回执，不联网、不伪造「已是最新」。</summary>
    private void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        string pack = "版本未知", compat = "版本未知";
        try
        {
            var v = new GTA6Box.Core.AppPaths(Root).ReadCurrent();
            if (!string.IsNullOrWhiteSpace(v)) pack = v!;
        }
        catch { }
        try
        {
            var ver = RuntimeSetup.Host(Root).Probe().Version;
            if (!string.IsNullOrWhiteSpace(ver)) compat = "Darner v" + ver;
        }
        catch { }

        VtPack.Text = pack;
        VtCompat.Text = compat;
        ShellStatus.Note($"检查更新：本机已装运行环境包 {pack}");
    }
}
