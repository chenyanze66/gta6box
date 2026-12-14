using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 确保 `data\launch-overrides.json` 里存在 `env_LARP_DSTORAGE_CACHE_GB`，默认 20 GB。
///
/// 背景（老板 12-13 拍板）：larp 的 `LARP_DSTORAGE_CACHE_GB` **默认上限是 256 GB**，
/// 也就是说用户磁盘迟早会被 DirectStorage 资产缓存吃光。之前只是在一台机器上手工写了配置，
/// 用户机器上没有这条 —— 这一笔把它变成「每台机器启动时自动兜住」。
///
/// 为什么只写一个环境变量、不碰任何文件：这个键由引擎自己按上限轮转，
/// 我们删它的文件反而可能删到正在使用的数据。设上限的风险为零。
///
/// 写入一律**读-改-写**（这个文件与 budget / threads / 其它 env_* 共用），
/// 且 **已存在就一律不覆盖**——用户自己设了 10 或 30，尊重他的值。
/// 键名必须带 `env_` 前缀：`play.ps1` 的注入循环是 `-like 'env_*'`，不带前缀的键是死键。
/// </summary>
public static class CacheCap
{
    /// <summary>键名：必须带 env_ 前缀，否则不会被注入成环境变量。</summary>
    public const string Key = "env_LARP_DSTORAGE_CACHE_GB";

    /// <summary>默认上限（GB）。取值依据见 `output\缓存复用与清理规则.md`：本机现状 7.9 GB 的约 2.5 倍。</summary>
    public const string DefaultGb = "20";

    public static string PathOf(string root) => Path.Combine(root, "data", "launch-overrides.json");

    /// <summary>
    /// 容错读取：这个文件里既有字符串也有数字（手工写过 20 就是 Int32），
    /// 统一按字符串取，避免 `Dictionary&lt;string,string&gt;` 反序列化直接抛。
    /// </summary>
    private static Dictionary<string, string> ReadAll(string path)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path)) return d;
        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) return d;
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return d;
        foreach (var p in doc.RootElement.EnumerateObject())
            d[p.Name] = p.Value.ValueKind == JsonValueKind.String
                ? (p.Value.GetString() ?? "")
                : p.Value.ToString();
        return d;
    }

    private static void WriteAll(string path, IDictionary<string, string> d)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(d,
            new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>读当前值；键不存在返回 null。</summary>
    public static string? ReadRaw(string root)
    {
        try
        {
            var d = ReadAll(PathOf(root));
            return d.TryGetValue(Key, out var v) ? v : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 确保上限存在。返回 (是否一致, 回读到的值, 来源)。
    /// 来源：`existing` = 用户已有值（不覆盖、不写盘）、`default` = 本次写入默认值、`error` = 失败。
    /// </summary>
    public static (bool Ok, string Actual, string Source) Ensure(string root)
    {
        try
        {
            var path = PathOf(root);
            var d = ReadAll(path);

            if (d.TryGetValue(Key, out var cur) && !string.IsNullOrWhiteSpace(cur))
            {
                // 尊重用户已有的值：不写盘、不覆盖
                var v = cur.Trim();
                Log(root, $"cache_cap_ensure=dstorage_gb={v}\tsource=existing\treadback={v}\tok=True");
                return (true, v, "existing");
            }

            d[Key] = DefaultGb;
            WriteAll(path, d);

            // 强制回读：写进去不算，读回来一致才算
            var back = ReadRaw(root) ?? "";
            var ok = back == DefaultGb;
            Log(root, $"cache_cap_ensure=dstorage_gb={DefaultGb}\tsource=default\treadback={back}\tok={ok}");
            return (ok, back, "default");
        }
        catch (Exception ex)
        {
            Log(root, $"cache_cap_ensure=failed\terror={ex.GetType().Name}");
            return (false, "—", "error");
        }
    }

    /// <summary>门禁/取证用：列出当前文件里的键。</summary>
    public static IReadOnlyList<string> KeysOf(string root)
    {
        try { return ReadAll(PathOf(root)).Keys.ToList(); }
        catch { return Array.Empty<string>(); }
    }

    private static void Log(string root, string line)
    {
        try
        {
            var dir = Path.Combine(root, "logs");
            Directory.CreateDirectory(dir);
            // 全 ASCII：记事本按 GBK 打开这条日志，写中文会糊
            File.AppendAllText(Path.Combine(dir, "cache-cap.log"),
                $"{DateTime.Now:s}\t{line}{Environment.NewLine}");
        }
        catch { }
    }
}
