using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 激活浮层（产品 §二/§七）：未激活、停用后换码、状态条、「我的」激活块四处共用同一个窗。
/// 非模态（模态会卡死门禁 Invoke，这是既有约束），登记到 ShellDialog.Open 以便统一收掉。
/// 输入框只收一个：`GTA6-XXXX-XXXX-XXXX`，边输边自动补横线、整串粘贴也会归一。
/// </summary>
public sealed class ActivationWindow : Window
{
    private readonly string _root;
    private readonly TextBlock _msg = new();
    private readonly Button _ok = new();
    private readonly TextBox _input = new();
    private bool _busy;

    /// <summary>本次窗口里是否成功激活过（调用方据此刷新界面）。</summary>
    public bool Succeeded { get; private set; }

    public ActivationWindow(string root, Window? owner)
    {
        _root = root;
        Title = "激活 GTA6Box";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = Brushes.Transparent;
        AllowsTransparency = false;
        if (owner is not null) Owner = owner;

        var panel = new StackPanel { Margin = new Thickness(0) };
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20, 18, 20, 18),
        };
        try { card.Background = (Brush)Application.Current.FindResource("B.Card"); } catch { card.Background = Brushes.Black; }
        try { card.BorderBrush = (Brush)Application.Current.FindResource("B.Stroke"); } catch { }
        card.BorderThickness = new Thickness(1);
        card.Child = panel;
        Content = card;

        panel.Children.Add(new TextBlock { Text = "输 入 激 活 码", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(new TextBlock
        {
            Text = "激活码与本机绑定，一码一机；激活成功后可离线使用。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.72,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 12),
        });

        _input.Height = 34;
        _input.FontFamily = new FontFamily("Consolas");
        _input.FontSize = 15;
        _input.CharacterCasing = CharacterCasing.Upper;
        _input.MaxLength = 24;
        System.Windows.Automation.AutomationProperties.SetName(_input, "激活码");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_input, "input-activation-code");
        _input.TextChanged += (_, _) => Normalize();
        panel.Children.Add(_input);

        _msg.TextWrapping = TextWrapping.Wrap;
        _msg.FontSize = 12;
        _msg.Margin = new Thickness(0, 10, 0, 0);
        _msg.VerticalAlignment = VerticalAlignment.Center;
        panel.Children.Add(_msg);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var cancel = new Button { Content = "稍后再说", Height = 30, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) => Close();
        _ok.Content = "激活";
        _ok.Height = 30;
        _ok.Padding = new Thickness(18, 0, 18, 0);
        _ok.IsDefault = true;
        _ok.Click += async (_, _) => await ActivateAsync();
        row.Children.Add(cancel);
        row.Children.Add(_ok);
        panel.Children.Add(row);

        System.Windows.Automation.AutomationProperties.SetName(_ok, "激活");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_ok, "btn-activate");
        System.Windows.Automation.AutomationProperties.SetName(cancel, "稍后再说");
        System.Windows.Automation.AutomationProperties.SetAutomationId(cancel, "btn-activate-cancel");

        ShowDialogLikeRegister(this);
        Loaded += (_, _) => _input.Focus();
    }

    /// <summary>只允许大写字母数字与横线，并自动补成 GTA6-XXXX-XXXX-XXXX（粘贴整串也走这条）。</summary>
    private void Normalize()
    {
        var raw = new string(_input.Text.ToUpperInvariant().Where(c => char.IsLetterOrDigit(c)).ToArray());
        if (raw.Length > 16) raw = raw[..16];
        string pretty = raw.Length <= 4 ? raw
            : raw[..4] + "-" + (raw.Length <= 8 ? raw[4..]
            : raw[4..8] + "-" + (raw.Length <= 12 ? raw[8..]
            : raw[8..12] + "-" + raw[12..]));
        if (pretty != _input.Text)
        {
            int caret = _input.CaretIndex;
            _input.Text = pretty;
            _input.CaretIndex = Math.Min(pretty.Length, caret + Math.Max(0, pretty.Length - raw.Length));
        }
    }

    /// <summary>归一成服务端认识的形态（去横线、大写）。</summary>
    public static string Canonical(string input) =>
        new(input.ToUpperInvariant().Where(c => char.IsLetterOrDigit(c)).ToArray());

    private async Task ActivateAsync()
    {
        if (_busy) return;
        var code = Canonical(_input.Text);
        if (code.Length < 8)
        {
            ShowMessage("激活码不完整，检查一下", err: true);
            return;
        }

        _busy = true;
        _ok.IsEnabled = false;
        ShowMessage("正在校验…", err: false);
        try
        {
            var outcome = await ActivateAsync(_root, code);
            if (!outcome.Ok)
            {
                // 失败一律停在浮层（不允许"浮层关了但按钮变可点"）
                ShowMessage(Friendly(outcome), err: true);
                return;
            }
            Succeeded = true;
            ShowMessage("激活成功", err: false);
            Close();
        }
        catch (Exception ex)
        {
            ShowMessage(ex is ActivationException ? ex.Message : "连不上服务器，稍后再试", err: true);
        }
        finally
        {
            _busy = false;
            _ok.IsEnabled = true;
        }
    }

    /// <summary>
    /// 激活/换码一次：先 check-code 试探（不占码），unused/same 才继续；
    /// 已注册的设备走 rebind（旧码保持停用、不解绑），未注册走 register。
    /// 静态公开是为了让门禁能在不弹窗的前提下驱动它（注入 `Authorization.ActivationOverride`）。
    /// </summary>
    public static async Task<ActivationOutcome> ActivateAsync(string root, string code)
    {
        if (Authorization.ActivationOverride is not null)
        {
            var injected = await Authorization.ActivationOverride(code);
            if (injected.Ok) Authorization.MarkActive(Mask(code));   // 注入分支也要把状态切到 S1
            return injected;
        }

        var cfg = AppConfig.Load(root);
        var identityPath = Path.Combine(root, "data", "device.json");
        var identity = DeviceIdentity.Load(identityPath);
        using var api = new ApiClient(cfg.Server);

        var probe = await api.CheckCodeAsync(code, identity.Fingerprint);
        if (probe.State is "invalid" or "disabled" or "bound")
            return ActivationOutcome.Fail(probe.State, probe.Detail);

        if (identity.Registered)
        {
            var rb = await api.RebindAsync(identity.DeviceId, identity.Token, code);
            if (!rb.Ok) return ActivationOutcome.Fail(rb.State, rb.Detail);
            Authorization.MarkActive(Mask(rb.Code));
            Log(root, code, "换码成功 · " + rb.State);
            return ActivationOutcome.Success(rb.State);
        }

        var reg = await api.RegisterAsync(identity.Fingerprint, UpdateClient.ClientVersion, null,
            System.Threading.CancellationToken.None, code);
        identity.DeviceId = reg.DeviceId;
        identity.Token = reg.Token;
        identity.FirstSeen = DateTime.Now.ToString("s");
        identity.Save(identityPath);
        Authorization.MarkActive(Mask(code));
        Log(root, code, "首次激活成功");
        return ActivationOutcome.Success("registered");
    }

    private static string Mask(string code) =>
        code.Length > 9 ? code[..5] + "-****-****-" + code[^4..] : code;

    private static void Log(string root, string code, string result)
    {
        try
        {
            var dir = Path.Combine(root, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "activation.log"),
                $"{DateTime.Now:s}\t{Mask(code)}\t{result}{Environment.NewLine}");
        }
        catch { }
    }

    private static string Friendly(ActivationOutcome o) => o.State switch
    {
        "invalid" => "激活码不存在，检查一下是否输错",
        "disabled" => "这个激活码已被停用",
        "bound" => "这个激活码已被其他电脑使用",
        "no_device" => "本机还没注册，先激活一次",
        _ => o.Detail.Length > 0 ? o.Detail : "激活失败，稍后再试",
    };

    private void ShowMessage(string text, bool err)
    {
        _msg.Text = text;
        try
        {
            _msg.Foreground = (Brush)Application.Current.FindResource(err ? "B.Block" : "B.Ink2");
        }
        catch { }
    }

    /// <summary>登记到浮层清单：门禁关窗时统一收掉（与 ShellDialog 一套）。</summary>
    private static void ShowDialogLikeRegister(Window w)
    {
        ShellDialog.Open.Add(w);
        w.Closed += (_, _) => ShellDialog.Open.Remove(w);
    }
}
