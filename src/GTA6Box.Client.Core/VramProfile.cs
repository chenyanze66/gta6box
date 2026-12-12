namespace GTA6Box.Client.Core;

/// <summary>
/// 一档显存规格（PRD v3 附件 A §一）。判定轴只有显存，不含厂商、不含机型名。
/// 区间口径：**含下不含上**，单位 MB（识别后的 vram_mb）。
/// <para>
/// 值与说明分开：`Output` / `Internal` / `Upscaler` / `Texture` / `Budget` / `FrameGen` 只放**纯值**，
/// 括号里的解释一律进对应的 `*Note`（工具提示/说明列用）。界面值胶囊只许拿纯值——
/// 带括号的长串塞进胶囊会溢出压到左边标签上（老板截图那张就是这个）。
/// </para>
/// </summary>
public sealed record VramTier(
    string Code,            // tier-8g
    string Label,           // 8GB 档
    int MaxMb,              // 该档上界（含）
    string Output,          // 输出分辨率上限（纯值，如 2560×1440）
    string OutputNote,      // 输出分辨率的适用条件（只进说明，不进值）
    string Internal,        // 内部渲染分辨率（纯值）
    string Upscaler,        // 超分模式（纯值）
    string UpscalerNote,    // 超分后端/限制（DLSS / FSR / balanced / 可手升质量）
    string Texture,         // 纹理品质（纯值）
    string TextureNote,     // 纹理上限说明
    string Budget,          // 流送预算（纯值；default = 交官方自动值）
    string BudgetNote,      // 预算说明
    string FrameGen,        // 帧生成倍数（纯值）
    string FrameGenNote,    // 帧生成限制说明
    string FpsCap,          // 帧率上限
    double GuardPercent,    // 显存警戒线
    string ExpectNative,    // 预期原生帧
    string ExpectPresent,   // 呈现帧
    string RtShadow)        // 光追太阳阴影
{
    /// <summary>首屏结论句（附件 A §2 / §2.1 的口径拼法）：全用纯值，说明不进句子。</summary>
    public string SummaryLine(int vramMb) =>
        $"本机 {vramMb / 1024.0:0.#}GB 显存：{Output} / 纹理{Texture} / 超分{Upscaler} / 帧生成{FrameGen} / 帧率{FpsCap} / 预期 {ExpectNative} 帧";
}

/// <summary>
/// 显存分档查表（附件 A §一 六档）。只做一件事：给显存 MB，返回整档参数。
/// 参数一律从表里读，不散在 if 里；界面只许调这里，不许自己写死档位名。
/// </summary>
public static class VramProfile
{
    /// <summary>A16：显存识别全部失败时的保守档（6144MB，不是 8192）。</summary>
    public const int FallbackMb = 6144;

    public static readonly IReadOnlyList<VramTier> Tiers = new[]
    {
        new VramTier("tier-4g", "4GB 档", 4096,
            Output: "1280×720", OutputNote: "",
            Internal: "640×360",
            Upscaler: "极致性能", UpscalerNote: "FSR",
            Texture: "low", TextureNote: "",
            Budget: "1500", BudgetNote: "",
            FrameGen: "关闭", FrameGenNote: "",
            "不限（建议 60）", 0.90, "20–30", "20–30", "关"),
        new VramTier("tier-6g", "6GB 档", 6144,
            Output: "1920×1080", OutputNote: "",
            Internal: "960×540",
            Upscaler: "性能", UpscalerNote: "",
            Texture: "low", TextureNote: "",
            Budget: "1500", BudgetNote: "",
            FrameGen: "2×", FrameGenNote: "",
            "不限（建议 60）", 0.90, "25–35", "50–70", "关"),
        new VramTier("tier-8g", "8GB 档", 8192,
            Output: "1920×1080", OutputNote: "",
            Internal: "960×540",
            Upscaler: "性能", UpscalerNote: "DLSS",
            Texture: "low", TextureNote: "上限 medium，high 置灰",
            Budget: "2800", BudgetNote: "",
            FrameGen: "2×", FrameGenNote: "3× 置灰",
            "不限（建议 60）", 0.90, "30–45", "60–90", "关"),
        new VramTier("tier-10g", "10GB 档", 10240,
            Output: "1920×1080", OutputNote: "",
            Internal: "960×540",
            Upscaler: "性能", UpscalerNote: "",
            Texture: "low", TextureNote: "",
            Budget: "2800", BudgetNote: "",
            FrameGen: "2×", FrameGenNote: "3× 置灰",
            "不限（建议 60）", 0.90, "35–50", "70–100", "关"),
        new VramTier("tier-12g", "12GB 档", 12288,
            Output: "2560×1440", OutputNote: "主屏宽 ≥2560，否则 1080p",
            Internal: "1280×720",
            Upscaler: "平衡", UpscalerNote: "balanced",
            Texture: "medium", TextureNote: "",
            Budget: "3200", BudgetNote: "",
            FrameGen: "3×", FrameGenNote: "",
            "不限（建议 60）", 0.90, "55–75", "165–225", "medium"),
        new VramTier("tier-16g+", "16GB 以上档", int.MaxValue,
            Output: "2560×1440", OutputNote: "主屏宽 ≥2560",
            Internal: "1440×810",
            Upscaler: "平衡", UpscalerNote: "可手升质量",
            Texture: "medium", TextureNote: "",
            Budget: "default", BudgetNote: "交官方自动值",
            FrameGen: "3×", FrameGenNote: "",
            "不限（建议 60）", 0.90, "70–100", "210–300", "medium"),
    };

    /// <summary>按显存（MB）查档；区间含下不含上。</summary>
    public static VramTier For(int vramMb)
    {
        foreach (var t in Tiers)
            if (vramMb <= t.MaxMb) return t;
        return Tiers[^1];
    }

    /// <summary>
    /// A16：显存取不到时按 6144 保守档处理，并标 <paramref name="unknown"/> = true，
    /// 界面要显示「本机档位未识别」，不许假装识别到了。
    /// </summary>
    public static (VramTier Tier, int VramMb, bool Unknown) Resolve(int? vramMb)
    {
        if (vramMb is > 0) return (For(vramMb.Value), vramMb.Value, false);
        return (For(FallbackMb), FallbackMb, true);
    }

    /// <summary>界面显示用的档位名：未识别时说明保守档，不写机型名。</summary>
    public static string DisplayName(int? vramMb)
    {
        var (tier, mb, unknown) = Resolve(vramMb);
        return unknown ? "本机档位未识别（按 " + (mb / 1024.0).ToString("0") + "GB 保守处理）" : tier.Label;
    }

    /// <summary>值胶囊里显示的"输出 / 渲染"：只拼纯值，绝不带括号说明。</summary>
    public static string OutputPair(VramTier t) => t.Output + " / " + t.Internal;

    // ── 主屏封顶（附件 A：「2560×1440（主屏宽 ≥2560，否则 1080p）」这半句必须真的生效）──
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int n);

    /// <summary>主屏物理像素（进程是 PerMonitorV2，拿到的是真分辨率而不是缩放后的 DIP）。</summary>
    public static (int W, int H) PrimaryScreen()
    {
        try { return (GetSystemMetrics(0), GetSystemMetrics(1)); }   // SM_CXSCREEN / SM_CYSCREEN
        catch { return (0, 0); }
    }

    /// <summary>把 "2560×1440" 拆成数字。</summary>
    private static (int W, int H) Parse(string s)
    {
        var parts = s.Split('×', 'x');
        if (parts.Length != 2) return (0, 0);
        return (int.TryParse(parts[0].Trim(), out var w) ? w : 0,
                int.TryParse(parts[1].Trim(), out var h) ? h : 0);
    }

    /// <summary>
    /// 档位值是**上限**，不等于必给：输出 = min(档位上限, 主屏)；被封顶时内部渲染按 0.5 重算
    /// （不能用"按 1440p 算出来的 1280×720"套到 1080p 上）。没封顶就用表里的内部值。
    /// </summary>
    public static (string Output, string Internal) OutputFor(VramTier t, int screenW, int screenH)
    {
        if (screenW <= 0 || screenH <= 0) return (t.Output, t.Internal);
        var (ow, oh) = Parse(t.Output);
        if (ow == 0 || oh == 0) return (t.Output, t.Internal);

        int w = Math.Min(ow, screenW), h = Math.Min(oh, screenH);
        if (w == ow && h == oh) return (t.Output, t.Internal);   // 主屏够大，给档位表的值

        int cw = Math.Max(16, w / 2), ch = Math.Max(16, h / 2);   // 超分 0.5 缩放
        return (w + "×" + h, cw + "×" + ch);
    }

    /// <summary>值胶囊用：先按主屏封顶，再拼"输出 / 渲染"。</summary>
    public static string OutputPairFor(VramTier t, int screenW = -1, int screenH = -1)
    {
        if (screenW < 0 || screenH < 0) (screenW, screenH) = PrimaryScreen();
        var (o, i) = OutputFor(t, screenW, screenH);
        return o + " / " + i;
    }
}
