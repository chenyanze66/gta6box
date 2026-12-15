using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using GTA6Box.Core;

namespace GTA6Box.Client.Core;

public sealed record RegisterResponse(
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("new")] bool IsNew);

public sealed record ClaimResponse(
    [property: JsonPropertyName("granted")] bool Granted,
    [property: JsonPropertyName("retry_after")] int? RetryAfter,
    [property: JsonPropertyName("lease")] string? Lease,
    [property: JsonPropertyName("ttl")] int? Ttl,
    [property: JsonPropertyName("holder_age")] double? HolderAge,
    [property: JsonPropertyName("manifest")] Manifest? Manifest,
    // 新服务端在 granted 响应里带 lease_probe=true：表示 /api/progress 已支持“无字节增长的纯租约探活”
    // （不刷新 last_progress）。旧服务端没有该字段 → 默认 false → 客户端不发无增长的探活，兼容旧行为。
    [property: JsonPropertyName("lease_probe")] bool LeaseProbe = false);

public sealed record PendingItem(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("kind")] string Kind);

public sealed record PendingResponse(
    [property: JsonPropertyName("items")] List<PendingItem> Items);

public sealed record ProgressResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("revoked")] bool Revoked,
    [property: JsonPropertyName("ttl")] int? Ttl);

/// <summary>激活失败（激活码不存在/被占用/停用）。</summary>
public sealed class ActivationException(string message) : Exception(message);

public sealed class ApiClient : IDisposable
{
    /// <summary>显卡信息（型号 · 显存 · 分辨率@刷新率），由客户端启动时填入，上报给后台。</summary>
    public static string? GpuText;

    /// <summary>CPU 型号（"i5-12400F / 12 核"）与内存 GB，注册和上报都带上。</summary>
    public static string? CpuText;
    public static int RamMb;

    private readonly HttpClient _http;

    /// <summary>
    /// 测试专用：非空时所有 ApiClient 都指向这个 base（本地 mock）。
    /// 只给自测用，生产路径永远走 AppConfig 里的服务端地址。
    /// </summary>
    public static string? BaseOverride { get; set; }
    private readonly string _base;

    public ApiClient(string baseUrl, TimeSpan? timeout = null)
    {
        // 门禁用：把 base 指到本地 mock（随机空闲端口），绝不改线上地址、绝不写死。
        baseUrl = BaseOverride ?? baseUrl;
        _base = baseUrl.TrimEnd('/');
        _http = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(90) };
    }

    private static readonly JsonSerializerOptions Opts = new() { PropertyNameCaseInsensitive = true };

    public async Task<RegisterResponse> RegisterAsync(string fingerprint, string clientVersion,
        string? payloadVersion, CancellationToken ct, string? code = null)
    {
        var body = new
        {
            fingerprint,
            code,
            client_ver = clientVersion,
            payload_ver = payloadVersion,
            platform = Environment.OSVersion.VersionString,
            gpu = GpuText ?? Environment.GetEnvironmentVariable("GTA6BOX_GPU") ?? "",
            host = Environment.MachineName,
            cpu = CpuText ?? "",
            ram_mb = RamMb,
        };
        using var resp = await _http.PostAsJsonAsync(_base + "/api/register", body, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string detail = text;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("detail", out var d)) detail = d.GetString() ?? text;
            }
            catch { }
            throw new ActivationException(detail);
        }
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<RegisterResponse>(Opts, ct).ConfigureAwait(false))!;
    }

    public sealed record CompatResult(string Gpu, int Attempts, int Crashes, double FailRate, bool Suspect);

    /// <summary>授权状态（`GET /api/entitlement`）：active / disabled / none，附掩码码表。</summary>
    public sealed record EntitlementResult(string State, string Detail, IReadOnlyList<string> Codes);

    /// <summary>换绑结论（`POST /api/rebind`）：rebound / same 成功，invalid / disabled / bound / no_device 失败。</summary>
    public sealed record RebindResult(bool Ok, string State, string Detail, string Code);

    /// <summary>试码结论（`POST /api/check-code`）：unused / same / bound / disabled / invalid，**不占码**。</summary>
    public sealed record CodeProbeResult(string State, string Detail);

    /// <summary>先试码：能不能在本机用、会不会白占名额。不建站、不绑码。</summary>
    public async Task<CodeProbeResult> CheckCodeAsync(string code, string fingerprint, CancellationToken ct = default)
    {
        var body = new { code, fingerprint };
        using var resp = await _http.PostAsJsonAsync(_base + "/api/check-code", body, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new ActivationException("连不上服务器，稍后再试");
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;
        var state = root.TryGetProperty("state", out var s) ? s.GetString() ?? "invalid" : "invalid";
        var detail = root.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "";
        return new CodeProbeResult(state, detail);
    }

    /// <summary>
    /// 查本机授权状态。客户端不保存激活码，所以"是否被停用"只能问这一句；
    /// 网络失败抛异常，由调用方按最近已知状态处理。
    /// </summary>
    public async Task<EntitlementResult> EntitlementAsync(string deviceId, string token, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(
            _base + "/api/entitlement?device_id=" + Uri.EscapeDataString(deviceId)
                  + "&token=" + Uri.EscapeDataString(token), ct).ConfigureAwait(false);
        // 服务端还没上这个接口时是 404：这不是"网络异常"，调用方要按"本地已绑定即可用"处理，
        // 否则所有老服务端上的机器都会卡在"未知授权"里开不了游戏。
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new NotSupportedException("服务端未提供授权查询");
        if (!resp.IsSuccessStatusCode) throw new ActivationException("查不到授权状态");
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;
        var state = root.TryGetProperty("state", out var s) ? s.GetString() ?? "none" : "none";
        var detail = root.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "";
        var codes = new List<string>();
        if (root.TryGetProperty("codes", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
            foreach (var item in arr.EnumerateArray())
                if (item.GetString() is { Length: > 0 } c) codes.Add(c);
        return new EntitlementResult(state, detail, codes);
    }

    /// <summary>把本机绑定换到一个新码（旧码保持停用、不解绑）。</summary>
    public async Task<RebindResult> RebindAsync(string deviceId, string token, string code, CancellationToken ct = default)
    {
        var body = new { device_id = deviceId, token, code };
        using var resp = await _http.PostAsJsonAsync(_base + "/api/rebind", body, ct).ConfigureAwait(false);
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;
        var ok = root.TryGetProperty("ok", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.True;
        var state = root.TryGetProperty("state", out var s) ? s.GetString() ?? "" : "";
        var detail = root.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "";
        var used = root.TryGetProperty("code", out var c) ? c.GetString() ?? code : code;
        return new RebindResult(ok, state, detail, used);
    }

    /// <summary>查询这个显卡型号的历史成功率；查不到就是 unknown（放行）。</summary>
    public async Task<CompatResult?> CompatVerdictAsync(string gpu, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(_base + "/api/compat?gpu=" + Uri.EscapeDataString(gpu), ct)
            .ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("mine", out var mine) || mine.ValueKind == System.Text.Json.JsonValueKind.Null)
            return null;
        var name = mine.TryGetProperty("gpu", out var g) ? g.GetString() ?? gpu : gpu;
        var attempts = mine.TryGetProperty("attempts", out var a) ? a.GetInt32() : 0;
        var crashes = mine.TryGetProperty("crash", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Number
            ? c.GetInt32() : 0;
        var rate = mine.TryGetProperty("fail_rate", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.Number
            ? f.GetDouble() : 0;
        var verdict = mine.TryGetProperty("verdict", out var v) ? v.GetString() : "unknown";
        return new CompatResult(name, attempts, crashes, rate, verdict == "suspect");
    }

    public async Task<ClaimResponse> ClaimAsync(string deviceId, string token, string? curVer, CancellationToken ct)
    {
        var body = new { device_id = deviceId, token, cur_ver = curVer };
        using var resp = await _http.PostAsJsonAsync(_base + "/api/claim", body, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("服务端不认这台设备（401），需要重新注册");
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<ClaimResponse>(Opts, ct).ConfigureAwait(false))!;
    }

    public async Task ReportExtractAsync(string deviceId, string token, string phase, int percent, string? file,
        CancellationToken ct)
    {
        var body = new { device_id = deviceId, token, phase, percent, file };
        using var resp = await _http.PostAsJsonAsync(_base + "/api/extract", body, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<HeartbeatResult> HeartbeatAsync(string deviceId, string token, bool running,
        string clientVer, string? payloadVer, CancellationToken ct)
    {
        var body = new { device_id = deviceId, token, running, client_ver = clientVer, payload_ver = payloadVer };
        using var resp = await _http.PostAsJsonAsync(_base + "/api/heartbeat", body, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<HeartbeatResult>(json) ?? new HeartbeatResult();
        }
        catch { return new HeartbeatResult(); }
    }

    public async Task<ProgressResponse> ProgressAsync(string deviceId, string token, string lease,
        long done, long total, CancellationToken ct)
    {
        var body = new { device_id = deviceId, token, lease, done, total };
        using var resp = await _http.PostAsJsonAsync(_base + "/api/progress", body, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<ProgressResponse>(Opts, ct).ConfigureAwait(false))!;
    }

    public async Task<List<PendingItem>> PendingAsync(string deviceId, string token, CancellationToken ct)
    {
        using var resp = await _http
            .GetAsync(_base + "/api/pending?device_id=" + Uri.EscapeDataString(deviceId)
                      + "&token=" + Uri.EscapeDataString(token), ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return new List<PendingItem>();
        var parsed = await resp.Content.ReadFromJsonAsync<PendingResponse>(Opts, ct).ConfigureAwait(false);
        return parsed?.Items ?? new List<PendingItem>();
    }

    public async Task AckAsync(string deviceId, string token, IEnumerable<int> ids, CancellationToken ct)
    {
        var body = new { device_id = deviceId, token, ids = ids.ToArray() };
        using var resp = await _http.PostAsJsonAsync(_base + "/api/ack", body, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task DiagUploadAsync(string deviceId, string token, string gzBase64, object meta,
        CancellationToken ct)
    {
        var body = new { device_id = deviceId, token, gz_b64 = gzBase64, meta };
        using var resp = await _http.PostAsJsonAsync(_base + "/api/diag", body, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task ReportAsync(string deviceId, string token, string kind, string? version,
        bool ok, string? detail, CancellationToken ct, string? summary = null,
        string? clientVer = null, string? payloadVer = null,
        double? durationS = null, string? osName = null)
    {
        var body = new
        {
            device_id = deviceId, token, kind, version, ok, detail, summary,
            client_ver = clientVer, payload_ver = payloadVer, gpu = GpuText,
            cpu = CpuText, ram_mb = RamMb,
            duration_s = durationS, os_name = osName,
        };
        using var resp = await _http.PostAsJsonAsync(_base + "/api/report", body, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<Manifest?> LatestAsync(CancellationToken ct)
    {
        using var resp = await _http.GetAsync(_base + "/api/latest", ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<Manifest>(Opts, ct).ConfigureAwait(false);
    }

    public void Dispose() => _http.Dispose();
}


public sealed class HeartbeatResult
{
    [System.Text.Json.Serialization.JsonPropertyName("need_update")] public bool NeedUpdate { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("latest")] public string? Latest { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("position")] public int Position { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("head")] public string? Head { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("retry_after")] public int RetryAfter { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("params")] public Dictionary<string, string>? Params { get; set; }
}
