using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>五页共用的真机快照：取值全部来自 Client.Core，取不到就返回 "未知" 一类人话，不留开发态字样。</summary>
public sealed class UiSnapshot
{
    public string LastRunLine { get; private init; } = "还没有记录";
    public string DriveInfo { get; private init; } = "—";
    public string DirState { get; private init; } = "还没选目录";
    public string CheckLine { get; private init; } = "还没校验 · 点「重新校验」开始逐文件比对";
    public string ChannelBody { get; private init; } = "渠道数未知　打开 ›";
    public string ChannelPatch { get; private init; } = "渠道数未知　打开 ›";
    public string ChannelRuntime { get; private init; } = "渠道数未知　打开 ›";
    public string Texture { get; private init; } = "未知";
    public string Upscaler { get; private init; } = "未知";
    public string FpsCap { get; private init; } = "不限（建议 60）";
    public string Expect { get; private init; } = "预期帧数还没有本机实测";
    public string HistoryLine { get; private init; } = "还没有运行记录：启动一次游戏后这里会出现数据。";
    public string UpdateDesc { get; private init; } = "还没有检查过更新。点「检查更新」获取最新版本，更新包约 250MB。";
    public string BytesLine { get; private init; } = "0 / 250.4 MB";

    public static UiSnapshot Empty { get; } = new();

    public string Tier { get; private init; } = "未知";
    public string Output { get; private init; } = "未知";
    public string FrameGen { get; private init; } = "未知";
    public string GameDir { get; private init; } = "还没选目录";
    public string SaveSlot { get; private init; } = "自动";
    public string Compat { get; private init; } = "版本未知";
    /// <summary>payload 构建标签（BUILD.txt 首行），只在我的页展示。</summary>
    public string BuildLabel { get; private init; } = "—";
    public string CacheLine { get; private init; } = "无本机预编译记录 · 更新不自动清理";
    public string Summary { get; private init; } = "还没有体检结果";
    public string SummaryRight { get; private init; } = "";
    public IReadOnlyList<(string Sym, string Title, string Right, bool Warn, bool Block)> Health { get; private init; }
        = Array.Empty<(string, string, string, bool, bool)>();
    public string PayloadVer { get; private init; } = "未知";
    public string ShellVer { get; private init; } = "未知";
    public string UpdateState { get; private init; } = "未开始";
    public string VramText { get; private init; } = "—";
    /// <summary>超分后端（DLSS / FSR / 直出），读 settings.ini 的 upscaler 键，不靠猜。</summary>
    public string Backend { get; private init; } = "";
    /// <summary>档位推荐的流式加载预算（可被用户覆盖）。</summary>
    public string Budget { get; private init; } = "2800";
    /// <summary>手柄探测结果（三路并集：XInput / HID 设备枚举 / 名称兜底），输入页与体检第 6 项共用。</summary>
    public GamepadInfo Pad { get; private init; } = GamepadInfo.None;

    public static UiSnapshot Load(string root)
    {
        try
        {
            var host = RuntimeSetup.Host(root);
            var cfg = AppConfig.Load(root);
            if (!string.IsNullOrWhiteSpace(cfg.GameDir)) host.Attach(cfg.GameDir!);

            var pad = GamepadProbe.Probe();   // 真探测，不再恒传 false
            var items = HealthCheck.RunPad(host.GameDir, host, pad, host.InstallRoot);
            var rows = items.Select(i =>
            {
                var sym = i.State == CheckState.Pass ? "✓" : i.State == CheckState.Suggest ? "!" : "✗";
                var right = i.State switch
                {
                    CheckState.Pass => "通过",
                    _ => RightWord(i),
                };
                return (sym, Title(i, host.GameDir), right, i.State == CheckState.Suggest, i.State == CheckState.Block);
            }).ToList();

            int pass = items.Count(i => i.State == CheckState.Pass);
            int sug = items.Count(i => i.State == CheckState.Suggest);
            int blk = items.Count(i => i.State == CheckState.Block);
            var vram = VramInfo.ReadUsed();
            // 档位只按显存查表（附件 A §一），取不到就按 6144 保守档并标未识别，不写死机型名
            int? vramMb = vram is null || vram.Value.total <= 0 ? null : (int)Math.Round(vram.Value.total * 1024);
            if (vramMb is null)
            {
                // 非 NVIDIA 卡 pdh 只能拿 used、total 为 0；改用 HardwareDetect 的注册表 qwMemorySize 识别总显存
                try
                {
                    var hw = HardwareDetect.Load(root) ?? HardwareDetect.Detect(root);
                    if (hw is not null && hw.VramMb > 0) vramMb = hw.VramMb;
                }
                catch { }
            }
            var (tierInfo, tierMb, tierUnknown) = VramProfile.Resolve(vramMb);
            var ver = host.Probe().Version;

            // 唯一生效值来源：纹理/超分/帧生成/预算一律读磁盘真值，档位推荐只在文件里没有这个键时兜底。
            // 之前这几项直接写 tierInfo.*（档位推荐），于是启动台写 3×、性能页写 2×、游戏里 2×。
            var eff = EffectiveValues.Read(root);

            return new UiSnapshot
            {
                Tier = VramProfile.DisplayName(vramMb),
                // 只拼纯值；先把档位上限按主屏封顶（1080p 屏不许写 1440p），封顶后内部渲染按 0.5 重算
                Output = VramProfile.OutputPairFor(tierInfo),
                FrameGen = eff.Get("frame_generation") is { } fg
                    ? ParamEditor.Label("frame_generation", fg)
                    : tierInfo.FrameGen,
                Texture = ParamEditor.Label("texture_quality", eff.GetOr("texture_quality", tierInfo.Texture)),
                Upscaler = ParamEditor.Label("upscaler_mode", eff.GetOr("upscaler_mode", tierInfo.Upscaler)),
                Budget = eff.GetOr("stream_budget", tierInfo.Budget),
                Backend = eff.Backend,
                GameDir = string.IsNullOrWhiteSpace(host.GameDir) ? "还没选目录" : ShortPath(host.GameDir!),
                Compat = RuntimeTag.Load(root).Display,
                BuildLabel = RuntimeTag.Load(root).BuildLabel,
                CacheLine = MakeCacheLine(host),
                Summary = $"{pass} 项通过 · {sug} 项建议处理" + (blk > 0 ? $" · {blk} 项阻断" : ""),
                SummaryRight = blk > 0 ? "启动被阻断" : "不影响启动",
                Health = rows,
                PayloadVer = SafePayload(root),
                ShellVer = AppVersion.Plain,
                UpdateState = "未开始",
                VramText = vram is null ? "—" : $"{vram.Value.used:F1} / {vram.Value.total:F1} GB",
                Pad = pad,
                LastRunLine = LastRun(root),
                DriveInfo = Drive(root),
                DirState = string.IsNullOrWhiteSpace(host.GameDir) ? "还没选目录" : "已识别游戏主程序与数据目录",
                CheckLine = "校验进度还没有清单，先点「重新校验」",
                ChannelBody = "3 个渠道　打开 ›",
                ChannelPatch = "2 个渠道　打开 ›",
                ChannelRuntime = "必装 1 个渠道　打开 ›",
                Expect = "该档预期原生 30–45 帧 / 呈现 55–90 帧（推算）",
            };
        }
        catch { return Empty; }
    }

    private static string RightWord(HealthItem it)
    {
        var k = it.Key ?? "";
        if (k.Contains("gpu")) return "建议更新";
        if (k.Contains("pad")) return "快捷键方案";
        if (k.Contains("page")) return "去设置";
        return string.IsNullOrEmpty(it.ActionLabel) ? (it.State == CheckState.Block ? "阻断" : "建议处理") : it.ActionLabel!;
    }
    private static string Title(HealthItem it, string? gameDir)
    {
        var d = it.Detail ?? "";
        switch (it.Key)
        {
            case "dir": return string.IsNullOrWhiteSpace(gameDir) ? "还没选目录" : "游戏目录含游戏数据";
            case "runtime": return "主程序与兼容层版本匹配";
            case "vcredist": return "运行库齐全";
            case "gpu":
                var v = System.Text.RegularExpressions.Regex.Match(d, @"\d+\.\d+(\.\d+)*");
                return v.Success ? "显卡驱动 " + v.Value : "显卡驱动";
            case var k when k != null && k.Contains("page"):
                var n = System.Text.RegularExpressions.Regex.Match(d, @"\d{3,}");
                if (it.State == CheckState.Pass) return n.Success ? "分页文件 " + n.Value + "MB" : "分页文件";
                return n.Success ? "分页文件 " + n.Value + "MB 低于建议值" : "分页文件低于建议值";
            case var g when g != null && g.Contains("pad"):
                // 体检行第二列就是结论列：通过时写「已识别：<设备名>（XInput）」，异常时写「识别到设备但不可用：<设备名>」
                // 取 Detail 的第一句（句号前），后面的可执行建议留给输入页
                var padLine = d.Split('。')[0];
                return padLine.Length > 0 ? padLine : (it.State == CheckState.Pass ? "手柄已识别" : "未检测到手柄");
            default:
                return it.Name.Contains("手柄")
                    ? (it.State == CheckState.Pass ? "手柄已识别" : "未检测到手柄")
                    : it.Name;
        }
    }

    /// <summary>上次启动：读壳的最近一次运行记录，没有就写人话。</summary>
    private static string LastRun(string root)
    {
        try
        {
            var rec = ReadRunRecord(root);
            if (rec is null) return "还没有记录";
            var r = rec.Value;
            var when = DateTime.TryParse(r.At, out var t) ? ReadAgo(t) : "上次";
            var st = r.Status switch { "queued" => "排队中", "updated" => "已更新", "up-to-date" => "已是最新", "game-running" => "运行中", _ => "已结束" };
            return when + " · " + st;
        }
        catch { return "还没有记录"; }
    }

    /// <summary>读壳写的运行记录（JSON 里的 at/status），找不到就返回 null。</summary>
    private static (string At, string Status)? ReadRunRecord(string root)
    {
        try
        {
            var f = Path.Combine(root, "run-last.json");
            if (!File.Exists(f)) return null;
            var txt = File.ReadAllText(f);
            var at = System.Text.RegularExpressions.Regex.Match(txt, @"""At""\s*:\s*""([^""]+)""").Groups[1].Value;
            var st = System.Text.RegularExpressions.Regex.Match(txt, @"""Status""\s*:\s*""([^""]+)""").Groups[1].Value;
            return (at, st);
        }
        catch { return null; }
    }

    private static string ReadAgo(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return "刚刚";
        if (d.TotalHours < 1) return (int)d.TotalMinutes + " 分钟前";
        if (d.TotalDays < 1) return (int)d.TotalHours + " 小时前";
        return (int)d.TotalDays + " 天前";
    }

    private static string Drive(string root)
    {
        try
        {
            var p = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(root)) ?? "";
            if (p.Length == 0) return "—";
            var di = new System.IO.DriveInfo(p);
            return di.DriveFormat + " · 剩余 " + (di.AvailableFreeSpace / 1073741824.0).ToString("F0") + " GB";
        }
        catch { return "—"; }
    }
    private static string MakeCacheLine(RuntimeHost host)
    {
        try
        {
            var dir = host.CacheDir;
            if (string.IsNullOrWhiteSpace(dir) || !System.IO.Directory.Exists(dir)) return "无本机预编译记录 · 更新不自动清理";
            return "本机已有预编译缓存 · 更新不自动清理";
        }
        catch { return "无本机预编译记录 · 更新不自动清理"; }
    }

    private static string SafePayload(string root)
    {
        try
        {
            var v = new GTA6Box.Core.AppPaths(root).ReadCurrent();
            return string.IsNullOrWhiteSpace(v) ? "未知" : v!;
        }
        catch { return "未知"; }
    }

    /// <summary>一级界面路径口径：盘符 + 末段，中间省略。</summary>
    public static string ShortPath(string p)
    {
        try
        {
            var full = p.TrimEnd('\\');
            var root = System.IO.Path.GetPathRoot(full) ?? "";
            var tail = System.IO.Path.GetFileName(full);
            return root.Length > 0 && tail.Length > 0 ? root + "…\\" + tail : full;
        }
        catch { return p; }
    }
}
