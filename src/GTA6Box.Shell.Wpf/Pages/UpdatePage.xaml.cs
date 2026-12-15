using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>界面用的进度视图（不直接吃 Core 的 record）。</summary>
public sealed record UpdateProgressView(
    string Phase, double Percent, long DoneBytes, long TotalBytes,
    string File, double SpeedBps, int QueuePosition, int EtaSeconds);

/// <summary>界面用的结果视图，带错误分类。</summary>
public sealed record ClientRunView(
    bool Updated, bool UpToDate, string? Error, string ErrorKind,
    int RetryAfter, string? FromVersion, string? ToVersion, long BytesFetched,
    // 显式结果类型（GameRunning / WaitingForSlot / LeaseRevoked / Updated / UpToDate / Failed …）。默认空串兼容旧构造调用。
    string Outcome = "");

public partial class UpdatePage : UserControl
{
    /// <summary>安装根（由 PageFactory 注入）。</summary>
    public string Root { get; set; } = "";

    /// <summary>可测试缝：门禁换成假实现驱动七态，不发真实请求。</summary>
    public Func<CancellationToken, IProgress<UpdateProgressView>, Task<ClientRunView>>? UpdateRunner { get; set; }

    /// <summary>只查版本、不占单槽（可替换，门禁给假值）。返回 latest；查询失败返回 null。</summary>
    public Func<CancellationToken, Task<string?>>? LatestProbe { get; set; }

    /// <summary>回执通道（默认写底轨，测试可替换）。</summary>
    public Action<string>? StatusSink { get; set; }

    // ── 供断言读的状态 ──
    public static int RunnerCalls { get; private set; }
    public string LastPhase { get; private set; } = "";
    public string LastErrorKind { get; private set; } = "";
    public string ProgressText { get; private set; } = "";
    public bool UpdateButtonEnabled => FindName("BtnUpdateNow") is Button b && b.IsEnabled;
    public bool Busy => _running;

    private bool _running;
    private DateTime _sampledAt;
    private long _sampledBytes;

    public UpdatePage()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshActivation();
    }

    public void Apply(UiSnapshot s)
    {
        TreeBinder.Replace(this, "2026.12.11.0547　当前运行", s.ShellVer + "　当前运行");
        TreeBinder.Replace(this, "2026.12.10.2249　待更新", s.PayloadVer + "　待更新");
        TreeBinder.Replace(this, "版本未知　可回退 2 个版本", s.Compat + "　可回退 2 个版本");
        TreeBinder.Replace(this, "还没有检查过更新。点「检查更新」获取最新版本，更新包约 250MB。", s.UpdateDesc);
        TreeBinder.Replace(this, "0 / 250.4 MB", s.BytesLine);
        RefreshActivation();
    }

    /// <summary>坑①：未激活设备点「立即更新」会抛 ActivationException——先把按钮禁掉并说明。</summary>
    private void RefreshActivation()
    {
        bool registered = IsRegistered();
        if (FindName("BtnUpdateNow") is Button b)
        {
            b.IsEnabled = registered && !_running;
            b.ToolTip = registered ? null : "先激活再更新";
        }
        if (!registered && FindName("VtUpdateDesc") is TextBlock d)
            d.Text = "还没有激活。先去激活设备，再来点「立即更新」。";
    }

    private bool IsRegistered()
    {
        try
        {
            var id = DeviceIdentity.Load(Path.Combine(Root, "data", "device.json"));
            return id.Registered;
        }
        catch { return false; }
    }

    /// <summary>按钮入口（门禁也调它，单飞在这里判）。</summary>
    public void BeginUpdate()
    {
        if (_running) return;              // 单飞：后两次直接返回
        _running = true;
        if (FindName("BtnUpdateNow") is Button b) b.IsEnabled = false;
        if (FindName("TxtUpdateNow") is TextBlock t) t.Text = "更新中…";
        _ = RunCore();
    }

    /// <summary>同步进度回调（Progress<T> 会 Post 到同步上下文，测试里容易丢）。</summary>
    private sealed class SyncProgress : IProgress<UpdateProgressView>
    {
        private readonly Action<UpdateProgressView> _a;
        public SyncProgress(Action<UpdateProgressView> a) => _a = a;
        public void Report(UpdateProgressView v) => _a(v);
    }

    private async Task RunCore()
    {
        try
        {
            // 坑②：先查 /api/latest 比对，已最新就不 claim（不白占单槽）
            var current = CurrentVersion();
            var latest = await (LatestProbe ?? RealLatest)(CancellationToken.None);
            if (latest is null)
            {
                OnDone(new ClientRunView(false, false, "查不到版本信息", "Network", 0, null, null, 0));
                return;
            }

            // 壳更新（生产接线）：拿到 latest 之后判灰度命中，命中才下载+落 pending，不碰界面、不退出。
            // 门禁通过 LatestProbe 注入假值，非空即不进这里——门禁绝不联网。
            if (LatestProbe is null) await TryStageShellAsync();

            if (!string.IsNullOrWhiteSpace(current) && SameVersion(latest, current))
            {
                OnDone(new ClientRunView(false, true, null, "", 0, current, latest, 0));
                return;
            }

            var progress = new SyncProgress(OnProgress);
            RunnerCalls++;   // 同步回调：Progress<T> 走 Post，门禁里没泵消息会丢进度
            try
            {
                var runner = UpdateRunner ?? RealRunner;
                var r = await runner(CancellationToken.None, progress);
                OnDone(r);
            }
            catch (Exception ex)
            {
                OnDone(new ClientRunView(false, false, ex.Message, "Unknown", 0, null, null, 0));
            }
        }
        finally
        {
            // 无论正常完成、提前 return 还是探测抛异常，都必须释放单飞锁并恢复按钮
            _running = false;
            if (FindName("BtnUpdateNow") is Button b) { b.IsEnabled = IsRegistered(); }
            if (FindName("TxtUpdateNow") is TextBlock t) t.Text = "立即更新";
        }
    }

    /// <summary>当前版本（current.txt）。</summary>
    private string CurrentVersion()
    {
        try { return new GTA6Box.Core.AppPaths(Root).ReadCurrent() ?? ""; }
        catch { return ""; }
    }

    /// <summary>只查版本：GET /api/latest，公开、无鉴权、不占单槽。</summary>
    private async Task<string?> RealLatest(CancellationToken ct)
    {
        try
        {
            var cfg = AppConfig.Load(Root);
            using var api = new GTA6Box.Client.Core.ApiClient(cfg.Server, TimeSpan.FromSeconds(8));
            var m = await api.LatestAsync(ct);
            return m?.Latest;
        }
        catch { return null; }
    }

    /// <summary>
    /// **壳更新的生产入口**（拿到 /api/latest 之后调）：
    /// 读 `client.wpf_rollout` 判命中（allowlist 含本机 / mode=all / 分桶 &lt; percent），
    /// 本地开关开（GTA6BOX_NEW_UI 未显式 =0），两条都满足才走 `TryFromLatest`：
    /// 下载 → sha 校验交给 StagePending → 只落 data\shell-pending.json，界面照常用，退出时才替换。
    /// </summary>
    private async Task TryStageShellAsync()
    {
        // 逻辑统一在 ShellUpdateCheck（后台定时器走的也是同一条），这里只是"更新页这条入口"。
        await ShellUpdateCheck.RunOnceAsync(Root, "update_page").ConfigureAwait(false);
    }

    private static bool SameVersion(string a, string b) =>
        string.Equals(a.Trim().TrimStart('v', 'V'), b.Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
    /// <summary>真链路：Shell.RunUpdateNow（页面 _running 管按钮重入，UpdateGate 管跨入口单飞）。</summary>
    private async Task<ClientRunView> RealRunner(CancellationToken ct, IProgress<UpdateProgressView> prog)
    {
        // 后台调度可能正在跑 UpdateClient：拿不到共享闸立即返回，绝不并发更新。
        if (!await UpdateGate.TryEnterAsync().ConfigureAwait(false))
            return new ClientRunView(false, false, UpdateGate.BusyMessage, "Busy", 0, null, null, 0);
        try
        {
            // 直接走 Client.Core（WPF 壳没引用 Client.App 的 Shell）
            var paths = new GTA6Box.Core.AppPaths(Root);
            paths.EnsureLayout();
            var cfg = AppConfig.Load(Root);
            var id = DeviceIdentity.Load(Path.Combine(Root, "data", "device.json"));
            var client = new UpdateClient(paths, cfg, id, m => (StatusSink ?? ShellStatus.Note)("更新：" + m));
            var run = await client.RunOnceAsync(true, ct).ConfigureAwait(false);
            var kind = Classify(run.Error);
            // 显式结果状态优先（不再让“任意 RetryAfter>0”被当成游戏运行中）
            if (run.Outcome == ClientRunOutcome.LeaseRevoked) kind = "Revoked";
            else if (run.Outcome == ClientRunOutcome.GameRunning) kind = "GameRunning";
            else if (run.Outcome == ClientRunOutcome.WaitingForSlot) kind = "Waiting";
            return new ClientRunView(
                run.Updated, run.UpToDate, run.Error, kind,
                run.RetryAfter, run.FromVersion, run.ToVersion, run.BytesFetched, run.Outcome.ToString());
        }
        finally
        {
            UpdateGate.Exit();
        }
    }

    private void OnProgress(UpdateProgressView p)
    {
        LastPhase = p.Phase;
        if (p.DoneBytes > 0)
        {
            var now = DateTime.UtcNow;
            if (_sampledAt != default && _sampledBytes > 0)
            {
                var secs = (now - _sampledAt).TotalSeconds;
                if (secs > 0.2) { p = p with { SpeedBps = (p.DoneBytes - _sampledBytes) / secs }; _sampledAt = now; _sampledBytes = p.DoneBytes; }
            }
            else { _sampledAt = now; _sampledBytes = p.DoneBytes; }
        }
        ProgressText = PhaseText(p) + (p.QueuePosition > 0 ? " · 排队 " + p.QueuePosition + " 位" : "");
        if (FindName("VtUpdateState") is TextBlock st) st.Text = ProgressText;
        if (FindName("BytesLine") is TextBlock bl) bl.Text = $"{p.DoneBytes / 1048576.0:F1} / {p.TotalBytes / 1048576.0:F1} MB · {p.Percent:F0}%";
        if (FindName("BarFill") is FrameworkElement fill && p.TotalBytes > 0)
            fill.Width = Math.Max(0, Math.Min(1, p.Percent / 100.0)) * 400;
    }

    private static string PhaseText(UpdateProgressView p) => p.Phase switch
    {
        "queued" => "排队中",
        "downloading" => $"下载中 {p.Percent:F0}%",
        "verifying" => "校验中",
        "applying" => "切换版本中",
        "done" => "已完成",
        "failed" => "失败",
        _ => "更新中",
    };

    private void OnDone(ClientRunView r)
    {
        LastErrorKind = r.ErrorKind;
        var text = DoneText(r);
        ProgressText = text;
        if (FindName("VtUpdateState") is TextBlock st) st.Text = text;
        (StatusSink ?? ShellStatus.Note)("立即更新：" + text);
    }

    /// <summary>
    /// 结果 → 用户可见文案（门禁/单测可直接调用）。显式 Outcome 优先，并兼容旧 ErrorKind；
    /// 不再用 RetryAfter&gt;0 猜“游戏运行中”（撤销/排队也会带 RetryAfter）。
    /// </summary>
    public static string DoneText(ClientRunView r)
    {
        if (r.UpToDate) return "已是最新版本";
        if (r.Updated) return "已更新到 " + (r.ToVersion ?? "新版本");
        var outcome = r.Outcome ?? "";
        if (outcome == "GameRunning" || r.ErrorKind == "GameRunning") return "游戏运行中，退出后再更新";
        if (outcome == "LeaseRevoked" || r.ErrorKind == "Revoked")
            return string.IsNullOrEmpty(r.Error) ? "下载名额被收回，本次已停止（已保留断点）" : r.Error!;
        if (outcome == "WaitingForSlot" || r.ErrorKind == "Waiting")
            return string.IsNullOrEmpty(r.Error) ? "正在排队等待下载名额，稍后会自动重试" : r.Error!;
        if (!string.IsNullOrEmpty(r.Error))
        {
            var kindText = KindText(r.ErrorKind);
            return string.IsNullOrEmpty(kindText) || kindText == r.Error ? r.Error! : kindText + "：" + r.Error;
        }
        return "这次没有完成更新";
    }

    /// <summary>错误分类：按契约的 ErrorKind 十值映射出人话，不直接抛异常字符串。</summary>
    public static string Classify(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return "";
        var e = error!.ToLowerInvariant();
        if (e.Contains("sha256") || e.Contains("hash") || e.Contains("校验")) return "Hash";
        if (e.Contains("磁盘") || e.Contains("disk") || e.Contains("no space")) return "Disk";
        if (e.Contains("权限") || e.Contains("denied") || e.Contains("access")) return "Permission";
        if (e.Contains("超时") || e.Contains("timeout")) return "Network";
        if (e.Contains("网络") || e.Contains("connect") || e.Contains("dns") || e.Contains("http")) return "Network";
        if (e.Contains("激活") || e.Contains("activation")) return "Activation";
        if (e.Contains("名额") || e.Contains("claim") || e.Contains("slot")) return "Claim";
        return "Unknown";
    }

    public static string KindText(string kind) => kind switch
    {
        "Hash" => "文件校验失败",
        "Disk" => "磁盘空间不足",
        "Permission" => "没有写入权限",
        "Network" => "网络不通",
        "Activation" => "设备未激活",
        "Claim" => "没抢到更新名额",
        "Busy" => "已有更新在进行中",
        "Revoked" => "下载名额被收回",
        "Waiting" => "正在排队等待下载名额",
        "GameRunning" => "游戏运行中",
        "Unknown" => "更新没完成",
        _ => "",
    };

    /// <summary>稍后：把延后时间点落盘（data\update-defer.json），状态行与回执都写清推迟到什么时候。</summary>
    private void OnLater(object sender, RoutedEventArgs e)
    {
        var until = DateTime.Now.AddHours(6);
        try
        {
            var dir = Path.Combine(Root, "data");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "update-defer.json"),
                "{\"until\":\"" + until.ToString("yyyy-MM-dd HH:mm:ss") + "\"}",
                new System.Text.UTF8Encoding(false));
        }
        catch { }

        var line = "已推迟到 " + until.ToString("HH:mm") + "，到时候顶部会再提示一次；进度不会清零。";
        TreeBinder.Replace(this, "还没有检查过更新。点「检查更新」获取最新版本，更新包约 250MB。", line);
        TreeBinder.Replace(this, "已推迟。想更新时再从这一页点「立即更新」，进度不会清零。", line);
        if (FindName("VtUpdateDesc") is TextBlock tb) tb.Text = line;
        ShellStatus.Note("稍后：已推迟到 " + until.ToString("HH:mm"));
    }

    /// <summary>立即更新：入口在这里，单飞与未激活判断都在 BeginUpdate。</summary>
    private void OnUpdateNow(object sender, RoutedEventArgs e) => BeginUpdate();
}
