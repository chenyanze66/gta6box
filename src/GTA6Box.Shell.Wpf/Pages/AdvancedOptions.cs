using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 诊断页「高级（实验性）」的实验开关。不进主参数表：它调的是引擎内部的每帧预算，
/// 不是画质档位，放在参数表里会让人以为是画质项。
///
/// 管线等待预算：larp.exe 里原文是
/// `pipelines: graphics pipelines use opt-in per-frame wait budget (LARP_PIPELINE_WAIT_MS)`，
/// 含义是「每帧给图形管线编译的等待预算（毫秒）」，不设 = 不启用这套预算（按原样阻塞等待）。
///
/// 落点是 `data\launch-overrides.json` 的 **`env_LARP_PIPELINE_WAIT_MS`**（必须带 env_ 前缀）：
/// `play.ps1` 的 `env_*` 循环会把它 `Set-Item Env:` 给随后启动的 larp 子进程。
/// 不带 `env_` 前缀的键注入循环根本不看（`-like 'env_*'`），是死键。
///
/// 写入一律**读-改-写**：这个文件与 budget / threads / 其它 env_* 共用，整份覆盖会抹掉别的键。
/// </summary>
public static class AdvancedOptions
{
    /// <summary>键名：必须带 env_ 前缀，否则不会被注入。</summary>
    public const string PipelineKey = "env_LARP_PIPELINE_WAIT_MS";

    /// <summary>可选档位。「off」= 不启用（删掉这个键，引擎按原样阻塞等待）。</summary>
    public static readonly string[] Values = { "off", "4", "8", "16", "32" };

    /// <summary>界面文案：off 显示「不启用」，其余显示数字。</summary>
    public static string Label(string v) => string.IsNullOrEmpty(v) || v == "off" ? "不启用" : v;

    /// <summary>每档的取舍说明（给界面用，别让人凭感觉选）。</summary>
    public static string Hint(string v) => v switch
    {
        "off" => "不启用：引擎按原样阻塞等待，最稳但卡顿尖峰最明显",
        "4" => "最顺；容易出现贴图和几何短暂缺失",
        "8" => "保守起点，卡顿尖峰明显下降",
        "16" => "画面更完整，卡顿略多一点",
        "32" => "最完整，卡顿最多",
        _ => "",
    };

    private static string PathOf(string root) => System.IO.Path.Combine(root, "data", "launch-overrides.json");

    /// <summary>读当前值：键不存在或为空 → "off"。</summary>
    public static string Read(string root)
    {
        try
        {
            var p = PathOf(root);
            if (!File.Exists(p)) return "off";
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(p));
            if (dict is null || !dict.TryGetValue(PipelineKey, out var v) || string.IsNullOrWhiteSpace(v)) return "off";
            return v.Trim();
        }
        catch { return "off"; }
    }

    /// <summary>
    /// 写入并回读。value = "off" 时**删除**该键（不写空值，空值注入成环境变量等于设了个空串）。
    /// 返回 (是否一致, 回读到的实际值, 原因)。
    /// </summary>
    public static (bool Ok, string Actual, string Reason) Write(string root, string value)
    {
        try
        {
            var p = PathOf(root);
            var dict = new Dictionary<string, string>();
            if (File.Exists(p))
            {
                try
                {
                    dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(p))
                           ?? new Dictionary<string, string>();
                }
                catch { dict = new Dictionary<string, string>(); }
            }

            if (value == "off") dict.Remove(PipelineKey);
            else dict[PipelineKey] = value;

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
            File.WriteAllText(p, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }));

            // 强制回读：写进去不算，读回来一致才算
            var back = Read(root);
            bool ok = back == (value == "off" ? "off" : value);
            return (ok, back, ok ? "" : "写入后回读不一致");
        }
        catch (Exception ex)
        {
            return (false, "—", ex.GetType().Name);
        }
    }
}
