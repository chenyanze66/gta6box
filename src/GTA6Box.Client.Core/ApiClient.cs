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
    [property: JsonPropertyName("manifest")] Manifest? Manifest);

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
    private readonly string _base;

    public ApiClient(string baseUrl, TimeSpan? timeout = null)
    {
        _base = baseUrl.TrimEnd('/');
        _http = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(30) };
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
