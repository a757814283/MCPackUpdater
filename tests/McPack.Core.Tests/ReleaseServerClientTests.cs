using System.Net;
using System.Net.Sockets;
using System.Text;
using McPack.Core.Server;

namespace McPack.Core.Tests;

public sealed class ReleaseServerClientTests
{
    [Fact]
    public void NormalizeBaseUri_accepts_host_port_manifest_and_admin_urls()
    {
        Assert.Equal(
            "http://192.168.5.177:8080/",
            ReleaseServerClient.NormalizeBaseUri("192.168.5.177:8080").ToString());
        Assert.Equal(
            "http://example.com:8080/",
            ReleaseServerClient.NormalizeBaseUri(" http://example.com:8080/ ").ToString());
        Assert.Equal(
            "https://example.com/",
            ReleaseServerClient.NormalizeBaseUri("https://example.com/overrides/latest/manifest.json").ToString());
        Assert.Equal(
            "https://example.com/",
            ReleaseServerClient.NormalizeBaseUri("https://example.com/admin").ToString());
        Assert.Equal(
            "https://example.com/sub/",
            ReleaseServerClient.NormalizeBaseUri("https://example.com/sub/").ToString());

        Assert.Throws<ArgumentException>(() => ReleaseServerClient.NormalizeBaseUri(""));
        Assert.Throws<ArgumentException>(() => ReleaseServerClient.NormalizeBaseUri("ftp://example.com"));
    }

    [Fact]
    public async Task Client_fetches_latest_state_and_publishes_diff_with_auth_headers()
    {
        var manifest = new ManifestDocument(
            "1.0.0",
            "2026-12-16T00:00:00Z",
            new Dictionary<string, ManifestFileInfo>(StringComparer.Ordinal)
            {
                ["mods/a.jar"] = new ManifestFileInfo(new string('a', 40), 10),
            });
        var manifestBytes = ManifestJson.Serialize(manifest);

        await using var server = new ScriptedHttpServer(request =>
        {
            if (request.Method == "GET" && request.Path == "/api/status")
            {
                return ScriptedResponse.Json(
                    200,
                    "{\"currentVersion\":\"1.0.0\",\"latestManifestUrl\":\"/overrides/latest/manifest.json\"," +
                    "\"publicPrefix\":\"/overrides\",\"maxUploadBytes\":1048576,\"versions\":[]}");
            }

            if (request.Method == "GET" && request.Path == "/overrides/latest/manifest.json")
            {
                return ScriptedResponse.Raw(200, manifestBytes, "application/json");
            }

            if (request.Method == "GET" && request.Path == "/api/excludes")
            {
                return ScriptedResponse.Json(
                    200,
                    "{\"patterns\":[\"config/sodium-options.json\",\"config/iris.properties\"]}");
            }

            if (request.Method == "POST" &&
                request.Path == "/api/releases/diff" &&
                request.Query == "version=1.0.1")
            {
                return ScriptedResponse.Json(
                    200,
                    "{\"version\":\"1.0.1\",\"manifestUrl\":\"/overrides/latest/manifest.json\"," +
                    "\"changes\":{\"added\":2,\"updated\":3,\"removed\":1,\"unchanged\":4}," +
                    "\"import\":{\"added\":5,\"updated\":6,\"deleted\":7,\"missingDeletes\":8}}");
            }

            return ScriptedResponse.Json(404, "{\"error\":\"not found\"}");
        });

        using var temp = new TempDirectory();
        var zipPath = temp.WriteFile("diff.zip", new byte[] { 1, 2, 3, 4, 5 });

        using var client = new ReleaseServerClient(server.BaseUri.ToString(), "admin", "secret");
        var state = await client.GetLatestStateAsync();

        Assert.Equal("1.0.0", state.CurrentVersion);
        Assert.Equal(1048576, state.MaxUploadBytes);
        Assert.Equal("1.0.0", state.Manifest.PackVersion);
        Assert.Equal(10, state.Manifest.Files["mods/a.jar"].Size);
        Assert.Equal(
            new[] { "config/sodium-options.json", "config/iris.properties" },
            state.ExcludePatterns.ToArray());

        var result = await client.PublishDiffReleaseAsync("1.0.1", zipPath);

        Assert.Equal("1.0.1", result.Version);
        Assert.Equal("/overrides/latest/manifest.json", result.ManifestUrl);
        Assert.Equal(2, result.Added);
        Assert.Equal(3, result.Updated);
        Assert.Equal(1, result.Removed);
        Assert.Equal(4, result.Unchanged);
        Assert.Equal(5, result.ImportAdded);
        Assert.Equal(6, result.ImportUpdated);
        Assert.Equal(7, result.ImportDeleted);
        Assert.Equal(8, result.ImportMissingDeletes);

        var requests = server.Requests;
        var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:secret"));
        Assert.NotEmpty(requests);
        Assert.All(requests, request => Assert.Equal(expectedAuth, request.Headers["authorization"]));

        var publishRequest = Assert.Single(requests, request => request.Method == "POST");
        Assert.Equal("1", publishRequest.Headers["x-mcpack-admin"]);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, publishRequest.Body);
    }

    [Fact]
    public async Task Client_reports_server_error_message()
    {
        await using var server = new ScriptedHttpServer(_ =>
            ScriptedResponse.Json(409, "{\"error\":\"存在未发布或未丢弃的草稿\"}"));

        using var temp = new TempDirectory();
        var zipPath = temp.WriteFile("diff.zip", new byte[] { 1 });

        using var client = new ReleaseServerClient(server.BaseUri.ToString(), "admin", "secret");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.PublishDiffReleaseAsync("1.0.1", zipPath));

        Assert.Contains("存在未发布或未丢弃的草稿", exception.Message);
        Assert.Contains("409", exception.Message);
    }

    [Fact]
    public async Task Client_reports_authentication_failure_clearly()
    {
        await using var server = new ScriptedHttpServer(_ =>
            ScriptedResponse.Json(401, "Authentication required."));

        using var client = new ReleaseServerClient(server.BaseUri.ToString(), "admin", "wrong");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetLatestStateAsync());

        Assert.Contains("认证失败", exception.Message);
        Assert.Contains("401", exception.Message);
    }

    private sealed record ScriptedRequest(
        string Method,
        string Path,
        string Query,
        Dictionary<string, string> Headers,
        byte[] Body);

    private sealed record ScriptedResponse(int StatusCode, byte[] Body, string ContentType)
    {
        public static ScriptedResponse Json(int statusCode, string json)
        {
            return new ScriptedResponse(statusCode, Encoding.UTF8.GetBytes(json), "application/json");
        }

        public static ScriptedResponse Raw(int statusCode, byte[] bytes, string contentType)
        {
            return new ScriptedResponse(statusCode, bytes, contentType);
        }
    }

    private sealed class ScriptedHttpServer : IAsyncDisposable
    {
        private readonly Func<ScriptedRequest, ScriptedResponse> _handler;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task _acceptTask;
        private readonly object _sync = new();
        private readonly List<ScriptedRequest> _requests = new();

        public ScriptedHttpServer(Func<ScriptedRequest, ScriptedResponse> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var endpoint = (IPEndPoint)_listener.LocalEndpoint;
            BaseUri = new Uri($"http://127.0.0.1:{endpoint.Port}/");
            _acceptTask = AcceptLoopAsync();
        }

        public Uri BaseUri { get; }

        public IReadOnlyList<ScriptedRequest> Requests
        {
            get
            {
                lock (_sync)
                {
                    return _requests.ToArray();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cancellation.Cancel();
            _listener.Stop();
            try
            {
                await _acceptTask.ConfigureAwait(false);
            }
            catch
            {
            }

            _cancellation.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cancellation.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (_cancellation.IsCancellationRequested)
                {
                    break;
                }

                _ = HandleClientAsync(client);
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var request = await ReadRequestAsync(stream, _cancellation.Token).ConfigureAwait(false);
                    if (request is null)
                    {
                        return;
                    }

                    lock (_sync)
                    {
                        _requests.Add(request);
                    }

                    var response = _handler(request);
                    var header =
                        $"HTTP/1.1 {response.StatusCode} {ReasonFor(response.StatusCode)}\r\n" +
                        $"Content-Type: {response.ContentType}\r\n" +
                        $"Content-Length: {response.Body.Length}\r\n" +
                        "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _cancellation.Token)
                        .ConfigureAwait(false);
                    await stream.WriteAsync(response.Body, _cancellation.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cancellation.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private static async Task<ScriptedRequest?> ReadRequestAsync(
            NetworkStream stream,
            CancellationToken cancellationToken)
        {
            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            var headerEnd = -1;
            var all = Array.Empty<byte>();

            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
                all = buffer.ToArray();
                headerEnd = FindHeaderEnd(all);
            }

            var headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
            var lines = headerText.Split("\r\n");
            var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (requestLine.Length < 2)
            {
                return null;
            }

            var method = requestLine[0];
            var target = requestLine[1];
            var queryIndex = target.IndexOf('?');
            var path = queryIndex >= 0 ? target[..queryIndex] : target;
            var query = queryIndex >= 0 ? target[(queryIndex + 1)..] : string.Empty;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 1; index < lines.Length; index++)
            {
                var separator = lines[index].IndexOf(':');
                if (separator > 0)
                {
                    headers[lines[index][..separator].Trim()] = lines[index][(separator + 1)..].Trim();
                }
            }

            var contentLength = 0;
            if (headers.TryGetValue("Content-Length", out var contentLengthText))
            {
                int.TryParse(contentLengthText, out contentLength);
            }

            var bodyStart = headerEnd + 4;
            while (all.Length < bodyStart + contentLength)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                buffer.Write(chunk, 0, read);
                all = buffer.ToArray();
            }

            var bodyLength = Math.Min(contentLength, Math.Max(0, all.Length - bodyStart));
            var body = bodyLength > 0
                ? all[bodyStart..(bodyStart + bodyLength)]
                : Array.Empty<byte>();
            return new ScriptedRequest(method, path, query, headers, body);
        }

        private static int FindHeaderEnd(byte[] bytes)
        {
            for (var index = 0; index + 3 < bytes.Length; index++)
            {
                if (bytes[index] == '\r' &&
                    bytes[index + 1] == '\n' &&
                    bytes[index + 2] == '\r' &&
                    bytes[index + 3] == '\n')
                {
                    return index;
                }
            }

            return -1;
        }

        private static string ReasonFor(int statusCode)
        {
            return statusCode switch
            {
                200 => "OK",
                401 => "Unauthorized",
                404 => "Not Found",
                409 => "Conflict",
                _ => "Status",
            };
        }
    }
}
