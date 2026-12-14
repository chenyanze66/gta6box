using System.Drawing;
using System.Windows.Forms;
using GTA6Box.Client.Core;
using GTA6Box.Core;

namespace GTA6Box.Client.App;

/// <summary>激活窗口：没绑激活码之前，客户端只显示这一个窗口。</summary>
public sealed class ActivationForm : Form
{
    private readonly string _root;
    private readonly DeviceIdentity _identity;
    private readonly TextBox _code = new() { Width = 190, Font = new Font("Consolas", 12f) };
    private readonly Label _msg = new() { AutoSize = false, Width = 310, Height = 34, ForeColor = Color.FromArgb(185, 28, 28) };
    private readonly Button _ok = new() { Text = "激活", Width = 90, Height = 32 };
    private readonly Button _quit = new() { Text = "退出", Width = 90, Height = 32, DialogResult = DialogResult.Cancel };

    public string DeviceId { get; private set; } = "";

    /// <summary>换码后的掩码激活码（换码模式才有）。</summary>
    public string MaskedCode { get; private set; } = "";

    /// <summary>换码模式：已注册的机器换用另一个可用码（走 /api/rebind），不新建窗口。</summary>
    private readonly bool _rebind;

    public ActivationForm(string root, DeviceIdentity identity, string? presetCode = null, bool rebind = false)
    {
        _root = root;
        _identity = identity;
        _rebind = rebind;
        if (!string.IsNullOrWhiteSpace(presetCode))
        {
            // 探针传进来的激活码：预填并自动提交，用户不用再输一遍
            _code.Text = presetCode.Trim().ToUpperInvariant();
            Shown += async (_, _) => { await Task.Delay(200); await ActivateAsync(); };
        }

        Text = rebind ? "GTA6Box 更换激活码" : "GTA6Box 激活";
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Paint += Theme.PaintFrame;
        ClientSize = new Size(360, 250);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        Font = new Font("Microsoft YaHei", 9.5f);
        ShowIcon = false;

        var title = new Label
        {
            Text = rebind ? "更换激活码" : "请输入激活码",
            Font = Theme.TitleFont,
            ForeColor = Theme.Accent,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(20, 22),
        };
        var hint = new Label
        {
            Text = rebind
                ? "换码后旧码立即失效，只在新码可用时换。\r\n只在游戏启动不了（提示激活码被停用）时用。"
                : "激活码由管理员提供，形如 GTA6-XXXX-XXXX-XXXX。\r\n每台电脑只需激活一次。",
            AutoSize = true,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Location = new Point(22, 60),
        };

        if (rebind) _ok.Text = "确定";
        _code.BackColor = Theme.Card;
        _code.ForeColor = Theme.Text;
        _code.BorderStyle = BorderStyle.FixedSingle;
        _code.Location = new Point(22, 108);
        _code.CharacterCasing = CharacterCasing.Upper;
        _msg.Location = new Point(22, 148);
        _msg.Size = new Size(310, 34);
        _ok.Location = new Point(226, 107);
        _ok.Size = new Size(96, 30);
        _ok.FlatStyle = FlatStyle.Flat;
        _ok.BackColor = Theme.Accent;
        _ok.ForeColor = Color.FromArgb(5, 20, 30);
        _ok.FlatAppearance.BorderSize = 0;
        _quit.FlatStyle = FlatStyle.Flat;
        _quit.BackColor = Theme.Card;
        _quit.ForeColor = Theme.Text;
        _quit.FlatAppearance.BorderColor = Theme.Line;
        _ok.Click += async (_, _) => await ActivateAsync().ConfigureAwait(true);
        _quit.Location = new Point(262, 200);
        _quit.Click += (_, _) => Close();

        AcceptButton = _ok;
        CancelButton = _quit;

        Controls.AddRange(new Control[] { title, hint, _code, _msg, _ok, _quit });
        Shown += (_, _) => _code.Focus();
    }

    private async Task ActivateAsync()
    {
        var code = _code.Text.Trim().ToUpperInvariant();
        if (code.Length < 8)
        {
            _msg.Text = "激活码不完整，检查一下";
            return;
        }

        _ok.Enabled = false;
        _msg.ForeColor = Color.FromArgb(37, 99, 235);
        _msg.Text = "正在校验…";
        try
        {
            var cfg = AppConfig.Load(_root);
            using var api = new ApiClient(cfg.Server);

            // 换码：已注册的机器不走注册（会撞"一码一机"），走 RebindFlow（check-code → rebind）。
            // 与 `--rebind-selftest` 是同一段逻辑，自测跑通的就是按钮真会走的路。
            if (_rebind)
            {
                var res = await RebindFlow.RunAsync(api, _identity, code).ConfigureAwait(true);
                if (!res.Ok)
                {
                    _msg.ForeColor = Color.FromArgb(185, 28, 28);
                    _msg.Text = res.Message;
                    _ok.Enabled = true;
                    return;
                }
                MaskedCode = res.Masked;
                DialogResult = DialogResult.OK;
                Close();
                return;
            }

            var reg = await api.RegisterAsync(_identity.Fingerprint, UpdateClient.ClientVersion, null,
                CancellationToken.None, code).ConfigureAwait(true);
            _identity.DeviceId = reg.DeviceId;
            _identity.Token = reg.Token;
            _identity.FirstSeen = DateTime.Now.ToString("s");
            var paths = new AppPaths(_root);
            _identity.Save(Path.Combine(paths.DataDir, "device.json"));

            DeviceId = reg.DeviceId;
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (ActivationException ex)
        {
            _msg.ForeColor = Color.FromArgb(185, 28, 28);
            _msg.Text = ex.Message;
        }
        catch (Exception ex)
        {
            _msg.ForeColor = Color.FromArgb(185, 28, 28);
            _msg.Text = "连不上服务器：" + ex.Message;
        }
        finally
        {
            _ok.Enabled = true;
        }
    }
}
