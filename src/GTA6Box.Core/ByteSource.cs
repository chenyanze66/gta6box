using System.Net;
using System.Net.Http.Headers;

namespace GTA6Box.Core;

public interface IByteSource
{
    /// <summary>把 file 的完整内容落到 partPath；已有内容时从断点续传。返回本次新写入字节数。</summary>
    Task<long> FetchAsync(ManifestFile file, string partPath, Action<long>? onBytes, CancellationToken ct);
}

/// <summary>本地目录源：等价离线包/网盘解出来的那份。</summary>
public sealed class LocalDirectorySource : IByteSource
{
    private readonly string _root;

    public LocalDirectorySource(string root) => _root = Path.GetFullPath(root);

    public async Task<long> FetchAsync(ManifestFile file, string partPath, Action<long>? onBytes, CancellationToken ct)
    {
        var src = Path.Combine(_root, Manifest.SafeRelative(file.Url));
        if (!File.Exists(src)) throw new FileNotFoundException("源文件不存在: " + src, src);

        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        var have = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (have > file.Size)
        {
            File.Delete(partPath);
            have = 0;
        }

        await using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read,
            1 << 20, FileOptions.Asynchronous);
        if (have > 0) input.Seek(have, SeekOrigin.Begin);

        await using var output = new FileStream(partPath, have > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);

        var buffer = new byte[1 << 20];
        long written = 0;
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            written += read;
            onBytes?.Invoke(written);
        }
        return written;
    }
}

/// <summary>HTTP 源：Range 续传；服务端不支持 Range 时退回整包重下。</summary>
public sealed class HttpByteSource : IByteSource, IDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    /// <summary>设备鉴权头：服务端只给已注册设备发文件。</summary>
    public string? DeviceId { get; init; }
    public string? DeviceToken { get; init; }

    public HttpByteSource(string baseUrl, HttpClient? http = null)
    {
        _baseUrl = baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
    }

    public async Task<long> FetchAsync(ManifestFile file, string partPath, Action<long>? onBytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        var have = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (have > file.Size)
        {
            File.Delete(partPath);
            have = 0;
        }

        // 本地已经下满（中断可能发生在校验/移动之前）：不发请求，交给上层校验 hash
        if (have >= file.Size && file.Size > 0) return 0;

        var uri = new Uri(new Uri(_baseUrl), file.Url);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        if (!string.IsNullOrEmpty(DeviceId)) request.Headers.TryAddWithoutValidation("X-Device-Id", DeviceId);
        if (!string.IsNullOrEmpty(DeviceToken)) request.Headers.TryAddWithoutValidation("X-Device-Token", DeviceToken);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // 服务端认为没有可续传的区间：把残件丢掉，整包重下一次
            File.Delete(partPath);
            return await FetchAsync(file, partPath, onBytes, ct).ConfigureAwait(false);
        }
        if (have > 0 && response.StatusCode == HttpStatusCode.OK)
        {
            File.Delete(partPath);
            have = 0;
        }
        else
        {
            response.EnsureSuccessStatusCode();
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(partPath, have > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);

        var buffer = new byte[1 << 20];
        long written = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            written += read;
            onBytes?.Invoke(written);
        }
        return written;
    }

    public void Dispose() => _http.Dispose();
}
