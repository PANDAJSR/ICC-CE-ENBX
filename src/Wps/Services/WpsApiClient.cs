using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using ICC.CE.ENBX.Wps.Models;

namespace ICC.CE.ENBX.Wps.Services;

public sealed class WpsAuthenticationException : Exception
{
    public WpsAuthenticationException() : base("WPS 登录已过期，请在账号菜单中重新登录。") { }
}

public sealed class WpsApiClient : IDisposable
{
    public const string LoginUrl = "https://www.kdocs.cn/latest?from=docs";
    private static readonly Uri ApiBase = new("https://drive.kdocs.cn");
    private readonly WpsAccount _account;
    private readonly CookieContainer _cookies;
    private readonly HttpClient _http;
    private readonly HttpClient _download;
    private const int PageSize = 100;
    private const long MaxDownloadSize = 2L * 1024 * 1024 * 1024;

    public WpsApiClient(WpsAccount account, HttpMessageHandler? apiHandler = null, HttpMessageHandler? downloadHandler = null)
    {
        _account = account;
        _cookies = account.CreateCookies();
        _http = new HttpClient(apiHandler ?? new HttpClientHandler
        {
            CookieContainer = _cookies, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(30) };
        _download = new HttpClient(downloadHandler ?? new HttpClientHandler
        {
            UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task ValidateAsync(CancellationToken ct)
    {
        var data = await GetJsonAsync("/api/v3/userinfo", ct);
        var id = Text(data, "id");
        if (string.IsNullOrWhiteSpace(id)) throw new WpsAuthenticationException();
        if (_account.UserId.Length > 0 && _account.UserId != id) throw new InvalidDataException("WPS 会话与所选账号不一致，请重新登录。");
        _account.UserId = id;
        _account.Name = Text(data, "name") is { Length: > 0 } name ? name : "WPS 用户";
        _account.AvatarUrl = Text(data, "avatar");
        _account.IsExpired = false;
    }

    public async Task<List<WpsGroup>> GetGroupsAsync(CancellationToken ct)
    {
        var result = new List<WpsGroup>();
        var seen = new HashSet<string>();
        for (var offset = 0; ; offset += PageSize)
        {
            var data = await GetJsonAsync($"/api/v3/groups?limit={PageSize}&offset={offset}", ct);
            var page = Array(data, "groups");
            foreach (var group in page)
            {
                var id = Text(group, "id");
                if (id.Length == 0 || !seen.Add(id)) throw new InvalidDataException("WPS 空间分页重复或缺少 ID，请刷新重试。");
                result.Add(new WpsGroup(id, Text(group, "name")));
            }
            if (!Flag(data, "has_next") && page.Length < PageSize) break;
            if (page.Length == 0) throw new InvalidDataException("WPS 空间分页未完成，请刷新重试。");
        }
        return result;
    }

    public async Task<List<WpsFileItem>> GetFilesAsync(string group, string parent, CancellationToken ct)
    {
        var result = new List<WpsFileItem>();
        var seen = new HashSet<string>();
        // v3 filters folders and files separately; enumerate both so folders are never lost.
        foreach (var filter in new[] { "folder", "file" })
        {
            for (var offset = 0; ;)
            {
                var data = await GetJsonAsync($"/api/v3/groups/{Uri.EscapeDataString(group)}/files?parentid={Uri.EscapeDataString(parent)}&filter={filter}&offset={offset}&limit={PageSize}", ct);
                var page = Array(data, "files");
                foreach (var item in page)
                {
                    var id = Text(item, "id");
                    if (id.Length == 0 || !seen.Add(id)) throw new InvalidDataException("WPS 目录分页重复或缺少 ID，请刷新重试。");
                    result.Add(new WpsFileItem(id, group, parent, Text(item, "fname"), Text(item, "ftype") == "folder",
                        Number(item, "fsize"), Number(item, "mtime"), Text(item, "fver")));
                }
                if (page.Length == 0)
                {
                    if (Flag(data, "has_more") || Flag(data, "has_next")) throw new InvalidDataException("WPS 目录分页未完成，请刷新重试。");
                    break;
                }
                // This endpoint can ignore limit. Advance by the actual count and read to an empty page.
                offset = checked(offset + page.Length);
            }
        }
        return result.OrderByDescending(x => x.IsFolder).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<string> DownloadAsync(WpsFileItem item, string cacheRoot, IProgress<double>? progress, CancellationToken ct)
    {
        if (item.IsFolder) throw new InvalidOperationException("请选择文件");
        var metadata = await GetJsonAsync($"/api/v5/groups/{Uri.EscapeDataString(item.GroupId)}/files/{Uri.EscapeDataString(item.Id)}/download?support_checksums=md5,sha1,sha256", ct);
        var url = Https(Text(metadata, "url"));
        var size = Number(metadata, "fsize", -1);
        if (size > MaxDownloadSize) throw new IOException("文件超过 2 GiB 下载上限。");
        var checksums = metadata.TryGetProperty("checksums", out var sums) ? sums : default;
        var sha256 = Text(checksums, "sha256");
        var sha1 = Text(checksums, "sha1");
        if (sha256.Length > 0 && !IsHash(sha256, 64) || sha1.Length > 0 && !IsHash(sha1, 40))
            throw new InvalidDataException("WPS 下载校验信息格式无效。");
        var version = Text(metadata, "fver");
        version = version.Length > 0 ? version : item.Version;
        var folder = Path.Combine(cacheRoot, SafeName(_account.AccountId), SafeName(item.GroupId), SafeName(item.Id));
        Directory.CreateDirectory(folder);
        var cache = new WpsDownloadCache(folder, SafeName(item.Name), version, size, sha256, sha1);
        var cached = await cache.FindAsync(ct);
        if (cached != null) { progress?.Report(100); return cached; }
        var target = Path.Combine(folder, SafeName(item.Name));
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".part";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        try
        {
            using var response = await GetDownloadAsync(url, token);
            var type = response.Content.Headers.ContentType?.MediaType ?? "";
            var extension = Path.GetExtension(target).ToLowerInvariant();
            if ((type.Contains("html", StringComparison.OrdinalIgnoreCase) && extension is not (".html" or ".htm")) ||
                (type.Contains("json", StringComparison.OrdinalIgnoreCase) && extension != ".json") ||
                (type.Contains("xml", StringComparison.OrdinalIgnoreCase) && extension is not (".xml" or ".svg")))
                throw new InvalidDataException("下载接口返回了网页或错误信息，文件未保存。");
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            using (var hash256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var hash1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, token)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadSize) throw new IOException("文件超过 2 GiB 下载上限。");
                    hash256.AppendData(buffer, 0, read);
                    hash1.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    progress?.Report(size > 0 ? Math.Min(100, total * 100d / size) : 0);
                }
                if (total == 0 || size >= 0 && total != size) throw new InvalidDataException("下载文件大小不匹配，请重试。");
                if (sha256.Length > 0 && !Convert.ToHexString(hash256.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase) ||
                    sha1.Length > 0 && !Convert.ToHexString(hash1.GetHashAndReset()).Equals(sha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("下载文件校验失败，请重试。");
            }
            await ValidateFileHeaderAsync(temporary, Path.GetExtension(target), token);
            token.ThrowIfCancellationRequested();
            target = cache.Publish(temporary);
            progress?.Report(100);
            return target;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task<HttpResponseMessage> GetDownloadAsync(Uri url, CancellationToken ct)
    {
        // Signed URLs receive no API cookies, CSRF, or other credentials, on any hop.
        for (var i = 0; i < 8; i++)
        {
            var response = await _download.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location == null) throw new InvalidDataException("下载重定向缺少地址。");
                url = Https(new Uri(url, location).AbsoluteUri);
                continue;
            }
            if (response.IsSuccessStatusCode) return response;
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new IOException($"下载失败（HTTP {status}），请重试。");
        }
        throw new IOException("下载重定向次数过多。");
    }

    private async Task<JsonElement> GetJsonAsync(string path, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        ct = timeout.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, path));
        request.Headers.Accept.ParseAdd("application/json");
        var csrf = _cookies.GetCookies(request.RequestUri!).Cast<Cookie>().FirstOrDefault(c => c.Name == "csrf");
        if (csrf != null) request.Headers.TryAddWithoutValidation("X-CSRFToken", csrf.Value);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized || (int)response.StatusCode is >= 300 and < 400)
        {
            _account.IsExpired = true;
            throw new WpsAuthenticationException();
        }
        if (!response.IsSuccessStatusCode) throw new IOException($"WPS 请求失败（HTTP {(int)response.StatusCode}）。");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var bytes = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(bytes, ct)) > 0)
        {
            if (buffer.Length + count > 8 * 1024 * 1024) throw new InvalidDataException("WPS 响应过大。");
            buffer.Write(bytes, 0, count);
        }
        JsonDocument document;
        try { document = JsonDocument.Parse(buffer.ToArray()); }
        catch (JsonException) { throw new InvalidDataException("WPS 未返回有效数据，请重新登录或稍后重试。"); }
        using (document)
        {
            var root = document.RootElement;
            var result = Text(root, "result");
            if (result is "not_login" or "unauthorized" or "login_required" or "session_expired")
            {
                _account.IsExpired = true;
                throw new WpsAuthenticationException();
            }
            if (result.Length > 0 && result != "ok" && result != "success") throw new IOException("WPS 拒绝了请求，请检查访问权限或重新登录。");
            return root.Clone();
        }
    }

    private static async Task ValidateFileHeaderAsync(string path, string extension, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var header = new byte[8];
        var count = await stream.ReadAsync(header, ct);
        var zip = count >= 4 && header.AsSpan(0, 4).SequenceEqual(new byte[] { 0x50, 0x4b, 3, 4 });
        var ole = count == 8 && header.AsSpan().SequenceEqual(new byte[] { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 });
        if (extension.ToLowerInvariant() is ".docx" or ".xlsx" or ".pptx" && !zip ||
            extension.ToLowerInvariant() is ".doc" or ".xls" or ".ppt" && !ole)
            throw new InvalidDataException("文件格式与 Office 扩展名不符，下载未保留。");
    }

    internal static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (safe.Length == 0) safe = "file";
        var stem = Path.GetFileNameWithoutExtension(safe).ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(COM|LPT)[1-9]$")) safe = "_" + safe;
        if (safe.Length > 140) safe = safe[..100] + Path.GetExtension(safe)[..Math.Min(Path.GetExtension(safe).Length, 20)];
        return safe;
    }

    private static bool IsHash(string value, int length) => value.Length == length && value.All(Uri.IsHexDigit);
    private static Uri Https(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length > 0)
            throw new InvalidDataException("WPS 返回的下载地址无效。");
        return uri;
    }
    private static JsonElement[] Array(JsonElement root, string name) => root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
        ? array.EnumerateArray().ToArray() : throw new InvalidDataException("WPS 响应缺少列表字段。");
    internal static string Text(JsonElement root, string key) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : "";
    private static long Number(JsonElement root, string key, long fallback = 0) => long.TryParse(Text(root, key), out var value) ? value : fallback;
    private static bool Flag(JsonElement root, string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
    public void CaptureCookies()
    {
        _account.Cookies = _cookies.GetAllCookies().Cast<Cookie>().Where(c => !c.Expired && WpsCookie.IsWpsDomain(c.Domain))
            .Select(c => new WpsCookie
            {
                Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path, Secure = c.Secure,
                HttpOnly = c.HttpOnly, Expires = c.Expires == DateTime.MinValue ? null : c.Expires.ToUniversalTime()
            }).ToList();
    }
    public void Dispose() { _http.Dispose(); _download.Dispose(); }
}
