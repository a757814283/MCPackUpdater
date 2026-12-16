using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace McPack.Core.Server;

public sealed record ReleaseServerLatestState(
    string CurrentVersion,
    ManifestDocument Manifest,
    IReadOnlyList<string> ExcludePatterns,
    long MaxUploadBytes);

public sealed record ReleaseServerPublishResult(
    string Version,
    string ManifestUrl,
    int Added,
    int Updated,
    int Removed,
    int Unchanged,
    int ImportAdded,
    int ImportUpdated,
    int ImportDeleted,
    int ImportMissingDeletes);

/// <summary>
/// 管理后台的最小 HTTP 客户端：读取服务器状态、latest manifest 与发布排除规则，
/// 并上传差异包直接发布新版本。
/// </summary>
public sealed class ReleaseServerClient : IDisposable
{
    private const string CsrfHeaderName = "X-McPack-Admin";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

    private readonly HttpClient _httpClient;
    private readonly bool _disposeHttpClient;
    private readonly Uri _baseUri;
    private readonly string _credentials;

    public ReleaseServerClient(
        string baseUrl,
        string username,
        string password,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("管理账号不能为空。", nameof(username));
        }

        if (string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("管理密码不能为空。", nameof(password));
        }

        _baseUri = NormalizeBaseUri(baseUrl);
        _credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username.Trim()}:{password}"));

        if (httpClient is null)
        {
            _httpClient = new HttpClient { Timeout = DefaultTimeout };
            _disposeHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _disposeHttpClient = false;
        }
    }

    public Uri BaseUrl => _baseUri;

    /// <summary>
    /// 规范化用户填写的服务器地址：支持省略协议（自动补 http://）、末尾斜杠、
    /// 直接粘贴 admin 地址或 manifest 地址。
    /// </summary>
    public static Uri NormalizeBaseUri(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ArgumentException("服务器地址不能为空。", nameof(baseUrl));
        }

        var value = baseUrl.Trim();
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "http://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException(
                $"服务器地址无效：{baseUrl}（需要 http:// 或 https:// 地址）",
                nameof(baseUrl));
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        foreach (var suffix in new[] { "/overrides/latest/manifest.json", "/admin" })
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^suffix.Length].TrimEnd('/');
                break;
            }
        }

        var builder = new UriBuilder(uri)
        {
            Path = path + "/",
            Query = string.Empty,
            Fragment = string.Empty,
        };
        return builder.Uri;
    }

    public async Task<ReleaseServerLatestState> GetLatestStateAsync(
        CancellationToken cancellationToken = default)
    {
        string statusBody;
        HttpStatusCode statusCode;
        using (var statusRequest = CreateRequest(HttpMethod.Get, "api/status"))
        using (var statusResponse = await _httpClient
                   .SendAsync(statusRequest, cancellationToken)
                   .ConfigureAwait(false))
        {
            statusCode = statusResponse.StatusCode;
            statusBody = await statusResponse.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!statusResponse.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(BuildErrorMessage(statusCode, statusBody));
            }
        }

        string currentVersion;
        string latestManifestUrl;
        long maxUploadBytes = 0;
        try
        {
            using var document = JsonDocument.Parse(statusBody);
            var root = document.RootElement;
            currentVersion = GetStringProperty(root, "currentVersion") ?? string.Empty;
            latestManifestUrl = GetStringProperty(root, "latestManifestUrl") ?? string.Empty;
            if (root.TryGetProperty("maxUploadBytes", out var maxElement) && maxElement.TryGetInt64(out var max))
            {
                maxUploadBytes = max;
            }
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("服务器状态响应无法解析：" + exception.Message);
        }

        if (string.IsNullOrWhiteSpace(currentVersion))
        {
            throw new InvalidOperationException(
                "服务器尚未发布任何版本，无法对比 latest manifest。请先在后台或通过完整 ZIP 发布初始版本。");
        }

        if (string.IsNullOrWhiteSpace(latestManifestUrl))
        {
            latestManifestUrl = "/overrides/latest/manifest.json";
        }

        var manifestUri = Uri.TryCreate(latestManifestUrl, UriKind.Absolute, out var absoluteManifestUri)
            ? absoluteManifestUri
            : new Uri(_baseUri, latestManifestUrl.TrimStart('/'));

        byte[] manifestBytes;
        using (var manifestRequest = CreateRequest(HttpMethod.Get, manifestUri))
        using (var manifestResponse = await _httpClient
                   .SendAsync(manifestRequest, cancellationToken)
                   .ConfigureAwait(false))
        {
            if (!manifestResponse.IsSuccessStatusCode)
            {
                var errorBody = await manifestResponse.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
                throw new InvalidOperationException(BuildErrorMessage(manifestResponse.StatusCode, errorBody));
            }

            manifestBytes = await manifestResponse.Content
                .ReadAsByteArrayAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        ManifestDocument manifest;
        try
        {
            manifest = ManifestJson.Deserialize(manifestBytes);
        }
        catch (Exception exception) when (exception is ManifestException or IOException)
        {
            throw new InvalidOperationException("服务器 latest manifest 无效：" + exception.Message);
        }

        var excludePatterns = await GetExcludePatternsAsync(cancellationToken).ConfigureAwait(false);
        return new ReleaseServerLatestState(currentVersion, manifest, excludePatterns, maxUploadBytes);
    }

    public async Task<ReleaseServerPublishResult> PublishDiffReleaseAsync(
        string version,
        string zipFilePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new ArgumentException("版本号不能为空。", nameof(version));
        }

        if (string.IsNullOrWhiteSpace(zipFilePath))
        {
            throw new ArgumentException("差异包路径不能为空。", nameof(zipFilePath));
        }

        var fileInfo = new FileInfo(zipFilePath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException("差异包不存在。", zipFilePath);
        }

        var requestUri = new Uri(
            _baseUri,
            "api/releases/diff?version=" + Uri.EscapeDataString(version.Trim()));
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _credentials);
        request.Headers.TryAddWithoutValidation(CsrfHeaderName, "1");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        await using var stream = new FileStream(
            zipFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        request.Content = new StreamContent(stream, 128 * 1024);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        request.Content.Headers.ContentLength = fileInfo.Length;

        using var response = await _httpClient
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content
            .ReadAsStringAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(BuildErrorMessage(response.StatusCode, body));
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var changes = root.TryGetProperty("changes", out var changesElement)
                ? changesElement
                : default;
            var import = root.TryGetProperty("import", out var importElement)
                ? importElement
                : default;

            return new ReleaseServerPublishResult(
                GetStringProperty(root, "version") ?? version.Trim(),
                GetStringProperty(root, "manifestUrl") ?? string.Empty,
                GetIntProperty(changes, "added"),
                GetIntProperty(changes, "updated"),
                GetIntProperty(changes, "removed"),
                GetIntProperty(changes, "unchanged"),
                GetIntProperty(import, "added"),
                GetIntProperty(import, "updated"),
                GetIntProperty(import, "deleted"),
                GetIntProperty(import, "missingDeletes"));
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("服务器发布响应无法解析：" + exception.Message);
        }
    }

    public void Dispose()
    {
        if (_disposeHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task<IReadOnlyList<string>> GetExcludePatternsAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, "api/excludes");
        using var response = await _httpClient
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content
            .ReadAsStringAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(BuildErrorMessage(response.StatusCode, body));
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("patterns", out var patternsElement) ||
                patternsElement.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            var patterns = new List<string>();
            foreach (var item in patternsElement.EnumerateArray())
            {
                var pattern = item.GetString();
                if (!string.IsNullOrWhiteSpace(pattern))
                {
                    patterns.Add(pattern);
                }
            }

            return patterns;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("服务器排除规则响应无法解析：" + exception.Message);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        return CreateRequest(method, new Uri(_baseUri, relativePath));
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _credentials);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        return request;
    }

    private static string BuildErrorMessage(HttpStatusCode statusCode, string body)
    {
        if (statusCode == HttpStatusCode.Unauthorized)
        {
            return "认证失败（HTTP 401）：请检查服务器管理账号和密码。";
        }

        if (statusCode == HttpStatusCode.Forbidden)
        {
            return "服务器拒绝访问（HTTP 403）。";
        }

        string? detail = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                detail = GetStringProperty(root, "error") ??
                         GetStringProperty(root, "detail") ??
                         GetStringProperty(root, "title");
            }
            catch (JsonException)
            {
            }
        }

        if (string.IsNullOrWhiteSpace(detail))
        {
            var trimmed = body.Trim();
            detail = trimmed.Length > 300 ? trimmed[..300] : trimmed;
        }

        return string.IsNullOrWhiteSpace(detail)
            ? $"服务器返回错误（HTTP {(int)statusCode}）。"
            : $"服务器返回错误（HTTP {(int)statusCode}）：{detail}";
    }

    private static string? GetStringProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int GetIntProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        return element.TryGetProperty(name, out var value) && value.TryGetInt32(out var result)
            ? result
            : 0;
    }
}
