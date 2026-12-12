using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 全界面唯一的「当前生效值」来源：真读兼容层的 settings.ini 与 data\launch-overrides.json。
///
/// 为什么要有它：同一个数值曾在四处各算一遍（结论条、影响列、参数表、启动台摘要），
/// 结果启动台写 3×、性能页写 2×、游戏里实际是 2×。档位表里的 3× 只是"12GB 档的推荐值"，
/// 不是磁盘上生效的值——档位推荐只允许在文件里没有这个键时兜底。
///
/// 规则：
/// 1. 只有这里能读生效值，别处不许再自己读一遍文件或读档位表；
/// 2. 值必须落在该参数的白名单里，不在白名单（如历史脏值 frame_rate=1000、
///    被写坏的 display_mode 乱码）一律当"未设置"处理，交给默认值，绝不原样上界面；
/// 3. 取不到就退档位推荐，并记 <see cref="Source"/> 为「档位推荐」，界面口径不变。
/// </summary>
public sealed class EffectiveValues
{
    /// <summary>参数键 → 生效值。缺失的键不放进字典。</summary>
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>参数键 → 这个值从哪来（settings.ini / launch-overrides.json / 档位推荐）。</summary>
    public Dictionary<string, string> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>生效值文件的路径（回执与断言要能说清读的是哪个文件）。</summary>
    public string IniPath { get; private init; } = "";

    public string OverridesPath { get; private init; } = "";

    /// <summary>超分后端（settings.ini 的 upscaler：dlss / fsr / dittosr / off）。
    /// 影响列要写「后端 DLSS」这类话，必须读这个键，不能拿档位或屏幕分辨率猜。</summary>
    public string Backend { get; private set; } = "";

    /// <summary>取某个键的生效值；没有就返回 null，由调用方兜底。</summary>
    public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;

    /// <summary>取生效值，缺失时用 fallback。所有显示点都应走这一句。</summary>
    public string GetOr(string key, string fallback) => Get(key) ?? fallback;

    public string SourceOf(string key) => Sources.TryGetValue(key, out var s) ? s : "未设置";

    /// <summary>读一次。root 是安装根；ini 走 ParamEditor.RealIniPath（沙箱开关下才落 root\data）。</summary>
    public static EffectiveValues Read(string root)
    {
        var ini = "";
        try { ini = ParamEditor.RealIniPath(root); } catch { ini = ""; }
        return ReadFrom(root, ini);
    }

    /// <summary>
    /// 读**游戏实际读的那份** settings.ini（不吃沙箱开关）。
    /// 门禁要用它做交叉校验：只跟自己的沙箱文件对答案，等于自己跟自己对齐
    /// （那正是「界面纹理 中 / 磁盘 high」这条假绿的来源）。
    /// </summary>
    public static EffectiveValues ReadReal(string root)
    {
        var ini = "";
        try { ini = ParamEditor.RealIniPathNoSandbox(); } catch { ini = ""; }
        return ReadFrom(root, ini);
    }

    private static EffectiveValues ReadFrom(string root, string ini)
    {
        var ovr = "";
        try { ovr = Path.Combine(root ?? "", "data", "launch-overrides.json"); } catch { ovr = ""; }

        var eff = new EffectiveValues { IniPath = ini, OverridesPath = ovr };

        // settings.ini：只认 A/B/C/D 四类参数里落 ini 的键；注释与 [section] 一律跳过
        try
        {
            if (!string.IsNullOrEmpty(ini) && File.Exists(ini))
            {
                foreach (var raw in File.ReadAllLines(ini))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line[0] == ';' || line[0] == '#' || line[0] == '[') continue;
                    var m = Regex.Match(line, @"^([A-Za-z0-9_]+)\s*=\s*(.*)$");
                    if (!m.Success) continue;
                    var key = m.Groups[1].Value;
                    var val = m.Groups[2].Value.Trim();
                    if (val.Length == 0) continue;
                    if (!IsKnownKey(key)) continue;
                    if (key == "upscaler")
                    {
                        if (val is "dlss" or "fsr" or "dittosr" or "off") eff.Backend = val;
                        continue;
                    }
                    if (!InWhitelist(key, val)) continue;   // 脏值/乱码值：当没设置
                    eff.Values[key] = val;
                    eff.Sources[key] = "settings.ini";
                }
            }
        }
        catch { }

        // launch-overrides.json：预算走覆盖通道（play.ps1 以 --stream-budget 传给兼容层）
        try
        {
            if (!string.IsNullOrEmpty(ovr) && File.Exists(ovr))
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ovr));
                if (dict is not null)
                {
                    if (dict.TryGetValue("budget", out var b) && !string.IsNullOrWhiteSpace(b) && InWhitelist("stream_budget", b.Trim()))
                    {
                        eff.Values["stream_budget"] = b.Trim();
                        eff.Sources["stream_budget"] = "launch-overrides.json";
                    }
                    // 帧生成/纹理/超分若也被覆盖通道写过，以覆盖为准（覆盖优先于 ini）
                    foreach (var key in new[] { "frame_generation", "texture_quality", "upscaler_mode", "display_mode" })
                        if (dict.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) && InWhitelist(key, v.Trim()))
                        {
                            eff.Values[key] = v.Trim();
                            eff.Sources[key] = "launch-overrides.json";
                        }
                }
            }
        }
        catch { }

        return eff;
    }

    private static bool IsKnownKey(string key) => key switch
    {
        "texture_quality" or "upscaler_mode" or "frame_generation" or "display_mode"
            or "resolution" or "frame_rate" or "stream_budget" or "upscaler" => true,
        _ => false,
    };

    /// <summary>白名单：白名单外（1000、乱码、英文标签）一律不认，避免把非法值当生效值显示。</summary>
    private static bool InWhitelist(string key, string value)
    {
        foreach (var d in ParamEditor.Defs)
            if (string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase))
                return Array.IndexOf(d.Values, value) >= 0;
        return false;
    }
}
