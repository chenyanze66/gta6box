using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GTA6Box.Client.Core;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>产品 §1.1 的四态。</summary>
public enum AuthState
{
    /// <summary>S0 未激活：从没绑过码。</summary>
    None,
    /// <summary>S1 已激活·正常。</summary>
    Active,
    /// <summary>S2 已激活·被停用（停用优先于一切宽限，不许放行）。</summary>
    Disabled,
    /// <summary>S3 绑定冲突 / 网络异常且无法判定：不确定就不放行。</summary>
    Unknown,
}

/// <summary>
/// 授权判定与激活动作。四个查询时机：进界面 / 每次点启动前 / 挂机 >30 分钟 / 换码后。
/// 客户端**不保存激活码**，所以"是否被停用"只能靠服务端 `GET /api/entitlement`；
/// 网络拿不到时按最近一次已知状态处理（缓存在 data\entitlement.json）。
/// </summary>
public static class Authorization
{
    /// <summary>门禁注入：直接给判定结果，不联网。</summary>
    public static Func<Task<AuthState>>? Override { get; set; }

    /// <summary>门禁注入：模拟 check-code / register / rebind 的返回，不联网。</summary>
    public static Func<string, Task<ActivationOutcome>>? ActivationOverride { get; set; }

    public static AuthState Current { get; private set; } = AuthState.None;
    public static DateTime LastCheckedAt { get; private set; }
    /// <summary>S2/S3 时界面要显示的那句人话。</summary>
    public static string Detail { get; private set; } = "";
    /// <summary>当前绑定的码（掩码，服务端给的形如 GTA6-****-****-1234）。</summary>
    public static string MaskedCode { get; private set; } = "";

    public static event Action<AuthState>? Changed;

    private static DateTime _lastFull = default;

    /// <summary>30 分钟复核一次：挂机久了状态会变（后台可能停用/解禁）。</summary>
    public static bool DueForPeriodicCheck => DateTime.Now - _lastFull > TimeSpan.FromMinutes(30);

    private static string CachePath(string root) => Path.Combine(root, "data", "entitlement.json");

    /// <summary>查一次授权状态。force=false 时 30 分钟内复用上次结果。</summary>
    public static async Task<AuthState> CheckAsync(string root, bool force = false)
    {
        if (!force && !DueForPeriodicCheck && Current != AuthState.None) return Current;

        // 本地是否绑过码：没绑过就是 S0，不必联网
        var identity = DeviceIdentity.Load(Path.Combine(root, "data", "device.json"));
        if (!identity.Registered)
        {
            Apply(AuthState.None, "还没有激活。输入激活码后就能开始。");
            _lastFull = DateTime.Now;
            return Current;
        }

        AuthState state;
        string detail;
        try
        {
            if (Override is not null)
            {
                state = await Override();
                detail = DetailFor(state, "");
            }
            else
            {
                var cfg = AppConfig.Load(root);
                using var api = new ApiClient(cfg.Server);
                var r = await api.EntitlementAsync(identity.DeviceId, identity.Token, CancellationToken.None);
                state = r.State switch
                {
                    "active" => AuthState.Active,
                    "disabled" => AuthState.Disabled,
                    _ => AuthState.None,
                };
                detail = DetailFor(state, r.Detail);
                if (r.Codes.Count > 0) MaskedCode = r.Codes[0];
            }
        }
        catch (NotSupportedException)
        {
            // 服务端还没有 /api/entitlement（目前只出了补丁）：本地已绑定就按可用处理，
            // 不能因为"服务端没这个接口"把所有已激活的机器锁死。
            state = ClassifyStatus(404, identity.Registered);
            detail = "";
        }
        catch
        {
            // 网络不通：按最近一次已知状态；从未查过就进 S3（不确定不放行）
            var cached = ReadCache(root);
            if (cached is null) { state = AuthState.Unknown; detail = "需要联网确认授权状态"; }
            else if (cached.Value.State == AuthState.Disabled) { state = AuthState.Disabled; detail = DetailFor(state, ""); }
            else if (cached.Value.State == AuthState.Active) { state = AuthState.Active; detail = ""; }
            else { state = AuthState.Unknown; detail = "需要联网确认授权状态"; }
        }

        Apply(state, detail);
        _lastFull = DateTime.Now;
        WriteCache(root, state);
        return Current;
    }

    private static string DetailFor(AuthState s, string serverDetail) => s switch
    {
        AuthState.Active => "",
        AuthState.Disabled => "激活码已被停用，无法启动。可输入新的激活码重新激活",
        AuthState.None => "还没有激活。输入激活码后就能开始。",
        _ => serverDetail.Length > 0 ? serverDetail : "需要联网确认授权状态",
    };

    /// <summary>
    /// HTTP 状态 → 判定。**404 是临时放宽分支**：`/api/entitlement` 目前只有后端补丁、还没上线，
    /// 严格按"查不到就不放行"会把所有已激活机器锁死。规则：200 才判严格（按服务端 state）、
    /// 404 且本地已绑定 → 放行、其余（5xx/超时）→ S3 不确定。
    /// 这条规则被门禁 `[ACT] 404 放宽` 锁住：接口上线后要删这一支，必须先改那条断言。
    /// </summary>
    public static AuthState ClassifyStatus(int httpStatus, bool registered, string? entitlementState = null)
    {
        if (httpStatus == 404) return registered ? AuthState.Active : AuthState.None;
        if (httpStatus == 200)
            return entitlementState switch
            {
                "active" => AuthState.Active,
                "disabled" => AuthState.Disabled,
                _ => AuthState.None,
            };
        return AuthState.Unknown;
    }

    private static void Apply(AuthState state, string detail)
    {
        bool changed = state != Current || detail != Detail;
        Current = state;
        Detail = detail;
        LastCheckedAt = DateTime.Now;
        if (changed) Changed?.Invoke(state);
    }

    /// <summary>换码/激活成功后，本机状态由服务端结论决定；此处只刷新显示。</summary>
    public static void MarkActive(string maskedCode)
    {
        MaskedCode = maskedCode;
        Apply(AuthState.Active, "");
    }

    private static (AuthState State, DateTime At)? ReadCache(string root)
    {
        try
        {
            var p = CachePath(root);
            if (!File.Exists(p)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(p));
            var st = doc.RootElement.GetProperty("state").GetString() switch
            {
                "active" => AuthState.Active,
                "disabled" => AuthState.Disabled,
                _ => AuthState.Unknown,
            };
            var at = DateTime.TryParse(doc.RootElement.GetProperty("at").GetString(), out var t) ? t : DateTime.Now;
            return (st, at);
        }
        catch { return null; }
    }

    private static void WriteCache(string root, AuthState state)
    {
        try
        {
            var p = CachePath(root);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, JsonSerializer.Serialize(new
            {
                state = state switch { AuthState.Active => "active", AuthState.Disabled => "disabled", _ => "unknown" },
                at = DateTime.Now.ToString("s"),
            }));
        }
        catch { }
    }

    /// <summary>主按钮该不该可点：只有 S1 放行；S0 可点（点了弹激活浮层）；S2/S3 真禁用。</summary>
    public static bool LaunchAllowed => Current == AuthState.Active;
    public static bool LaunchClickable => Current is AuthState.Active or AuthState.None;

    /// <summary>主按钮下方那一行提示（S1 为空）。</summary>
    public static string BannerText => Current switch
    {
        AuthState.None => "本工具需要激活后启动游戏 · 点这里激活",
        AuthState.Disabled => "激活码已被停用，无法启动。可输入新的激活码重新激活",
        AuthState.Unknown => "需要联网确认授权状态",
        _ => "",
    };

    /// <summary>门禁：把状态机复位到"未判定"，避免用例互相污染。</summary>
    public static void ResetForTest()
    {
        Current = AuthState.None;
        Detail = "";
        MaskedCode = "";
        _lastFull = default;
        Override = null;
        ActivationOverride = null;
    }
}

/// <summary>一次激活/换码的结果（check-code → register / rebind 串起来后的结论）。</summary>
public sealed record ActivationOutcome(bool Ok, string State, string Detail)
{
    public static ActivationOutcome Fail(string state, string detail) => new(false, state, detail);
    public static ActivationOutcome Success(string state) => new(true, state, "");
}
