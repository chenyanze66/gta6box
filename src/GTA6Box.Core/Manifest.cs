using System.Text.Json;
using System.Text.Json.Serialization;

namespace GTA6Box.Core;

public sealed class ManifestFile
{
    [JsonPropertyName("path")] public string RelativePath { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";

    /// <summary>可选文件：首装先不下（如 DLSS 组件），装好后后台补。</summary>
    [JsonPropertyName("optional")] public bool Optional { get; set; }
}

/// <summary>兼容 rollout 的两种写法：字符串（老）和对象（新）。</summary>
public sealed class RolloutConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString() ?? "all";
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return doc.RootElement.TryGetProperty("mode", out var mode) ? (mode.GetString() ?? "all") : "all";
        }
        if (reader.TokenType == JsonTokenType.Null) return "all";
        using var skip = JsonDocument.ParseValue(ref reader);
        return "all";
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        => writer.WriteStringValue(value);
}

public sealed class ClientInfo
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }

    /// <summary>
    /// 壳灰度分桶：{ mode: "all"|"percent", percent: int, allowlist: [device_id] }。
    /// 原样保留 JsonElement：**字段缺失 = ValueKind Undefined = 0%**，绝不当默认放行。
    /// </summary>
    [JsonPropertyName("wpf_rollout")] public JsonElement WpfRollout { get; set; }
}

public sealed class ArchiveInfo
{
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
}

public sealed class Manifest
{
    [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
    [JsonPropertyName("latest")] public string Latest { get; set; } = "";
    [JsonPropertyName("min")] public string? Min { get; set; }
    // 服务端 v2 起 rollout 是对象（mode/percent/allowlist）；老客户端只关心"是否全员"
    [JsonPropertyName("rollout"), JsonConverter(typeof(RolloutConverter))] public string Rollout { get; set; } = "all";
    [JsonPropertyName("revoked")] public List<string> Revoked { get; set; } = new();
    [JsonPropertyName("total_bytes")] public long TotalBytes { get; set; }
    [JsonPropertyName("files")] public List<ManifestFile> Files { get; set; } = new();

    /// <summary>发布模式：files=逐文件下载，archive=整包压缩下载后本地解压。</summary>
    [JsonPropertyName("mode")] public string Mode { get; set; } = "files";
    [JsonPropertyName("archive")] public ArchiveInfo? Archive { get; set; }

    /// <summary>按显卡厂商分发的运行环境包（nvidia / amd）。缺省回落到 Archive。</summary>
    [JsonPropertyName("variants")] public Dictionary<string, ArchiveInfo>? Variants { get; set; }
    [JsonPropertyName("notes")] public string? Notes { get; set; }

    /// <summary>客户端自身的更新信息（可选）。</summary>
    [JsonPropertyName("client")] public ClientInfo? Client { get; set; }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    public static Manifest Parse(string json)
    {
        var manifest = JsonSerializer.Deserialize<Manifest>(json, JsonOptions)
                       ?? throw new InvalidDataException("manifest 解析结果为空");
        manifest.Validate();
        return manifest;
    }

    public static async Task<Manifest> LoadAsync(string pathOrUrl, CancellationToken ct = default)
    {
        string json;
        if (pathOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            json = await http.GetStringAsync(pathOrUrl, ct).ConfigureAwait(false);
        }
        else
        {
            json = await File.ReadAllTextAsync(pathOrUrl, ct).ConfigureAwait(false);
        }
        return Parse(json);
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Latest)) throw new InvalidDataException("manifest 缺少 latest");
        if (Files.Count == 0) throw new InvalidDataException("manifest 的 files 为空");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Files)
        {
            if (string.IsNullOrWhiteSpace(f.RelativePath)) throw new InvalidDataException("存在空 path");
            if (f.Size < 0) throw new InvalidDataException("size 非法: " + f.RelativePath);
            if (f.Sha256.Length != 64) throw new InvalidDataException("sha256 长度不对: " + f.RelativePath);
            SafeRelative(f.RelativePath);
            if (!seen.Add(f.RelativePath.Replace('\\', '/')))
                throw new InvalidDataException("path 重复: " + f.RelativePath);
        }
    }

    /// <summary>manifest 里的 posix 相对路径转平台路径，并拒绝目录穿越。</summary>
    public static string SafeRelative(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) throw new InvalidDataException("空路径");
        var normalized = relative.Replace('\\', '/').Trim();
        if (normalized.StartsWith('/') || normalized.Contains(':'))
            throw new InvalidDataException("绝对路径或非法盘符: " + relative);
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) throw new InvalidDataException("空路径: " + relative);
        foreach (var s in segments)
        {
            if (s == "." || s == "..") throw new InvalidDataException("目录穿越: " + relative);
        }
        return string.Join(Path.DirectorySeparatorChar, segments);
    }
}
