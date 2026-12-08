using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace McPack.Core.Tests;

/// <summary>
/// 仅用于端到端测试的极简静态 HTTP 服务。使用 TcpListener，避免 HttpListener 的 URL ACL 权限问题。
/// </summary>
internal sealed class TestHttpServer : IAsyncDisposable
{
    private const string NotModifiedBody = "not found";
    private const string ServiceUnavailableBody = "temporarily unavailable";

    private readonly string _rootDirectory;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _acceptTask;
    private readonly ConcurrentDictionary<int, Task> _handlers = new();
    private readonly ConcurrentDictionary<string, int> _requestCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _forcedFailures = new(StringComparer.OrdinalIgnoreCase);
    private int _nextHandlerId;

    public TestHttpServer(string rootDirectory)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();

        var endpoint = (IPEndPoint)_listener.LocalEndpoint;
        BaseUri = new Uri($"http://127.0.0.1:{endpoint.Port}/");
        _acceptTask = AcceptLoopAsync();
    }

    public Uri BaseUri { get; }

    public Uri ManifestUri => new(BaseUri, "manifest.json");

    public int GetRequestCount(string relativePosixPath)
    {
        return _requestCounts.TryGetValue(relativePosixPath, out var count) ? count : 0;
    }

    public void FailNextRequests(string relativePosixPath, int count)
    {
        _forcedFailures[relativePosixPath] = count;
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

        var handlers = _handlers.Values.ToArray();
        if (handlers.Length > 0)
        {
            try
            {
                await Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
            }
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

            var handlerId = Interlocked.Increment(ref _nextHandlerId);
            var handler = HandleClientAsync(client);
            _handlers[handlerId] = handler;
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(
                    stream,
                    Encoding.ASCII,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: 1024,
                    leaveOpen: true);

                var requestLine = await reader.ReadLineAsync(_cancellation.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    return;
                }

                string? line;
                while ((line = await reader.ReadLineAsync(_cancellation.Token).ConfigureAwait(false)) is not null &&
                       line.Length > 0)
                {
                }

                var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(
                            stream,
                            405,
                            "Method Not Allowed",
                            "method not allowed",
                            "text/plain",
                            _cancellation.Token)
                        .ConfigureAwait(false);
                    return;
                }

                var target = parts[1];
                var queryIndex = target.IndexOf('?');
                if (queryIndex >= 0)
                {
                    target = target[..queryIndex];
                }

                string decodedPath;
                try
                {
                    decodedPath = Uri.UnescapeDataString(target);
                }
                catch (UriFormatException)
                {
                    await WriteResponseAsync(
                            stream,
                            400,
                            "Bad Request",
                            "bad request",
                            "text/plain",
                            _cancellation.Token)
                        .ConfigureAwait(false);
                    return;
                }

                var relativePath = decodedPath.TrimStart('/').Replace('\\', '/');
                _requestCounts.AddOrUpdate(relativePath, 1, static (_, count) => count + 1);

                if (_forcedFailures.TryGetValue(relativePath, out var remainingFailures) &&
                    remainingFailures > 0)
                {
                    _forcedFailures[relativePath] = remainingFailures - 1;
                    await WriteResponseAsync(
                            stream,
                            503,
                            "Service Unavailable",
                            ServiceUnavailableBody,
                            "text/plain",
                            _cancellation.Token)
                        .ConfigureAwait(false);
                    return;
                }

                var fullPath = Path.GetFullPath(
                    Path.Combine(
                        _rootDirectory,
                        relativePath.Replace('/', Path.DirectorySeparatorChar)));

                var rootWithSeparator = Path.TrimEndingDirectorySeparator(_rootDirectory) +
                                        Path.DirectorySeparatorChar;
                if (!fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(
                            stream,
                            404,
                            "Not Found",
                            NotModifiedBody,
                            "text/plain",
                            _cancellation.Token)
                        .ConfigureAwait(false);
                    return;
                }

                if (!File.Exists(fullPath))
                {
                    await WriteResponseAsync(
                            stream,
                            404,
                            "Not Found",
                            NotModifiedBody,
                            "text/plain",
                            _cancellation.Token)
                        .ConfigureAwait(false);
                    return;
                }

                var bytes = await File.ReadAllBytesAsync(fullPath, _cancellation.Token).ConfigureAwait(false);
                var contentType = string.Equals(Path.GetExtension(fullPath), ".json", StringComparison.OrdinalIgnoreCase)
                    ? "application/json"
                    : "application/octet-stream";

                await WriteResponseAsync(stream, 200, "OK", bytes, contentType, _cancellation.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // 测试服务器的请求处理失败不应伪装成客户端测试失败；实际错误会由客户端请求得到。
            }
        }
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string body,
        string contentType,
        CancellationToken cancellationToken)
    {
        await WriteResponseAsync(
                stream,
                statusCode,
                reason,
                Encoding.UTF8.GetBytes(body),
                contentType,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        byte[] body,
        string contentType,
        CancellationToken cancellationToken)
    {
        var header = $"HTTP/1.1 {statusCode} {reason}\r\n" +
                     $"Content-Type: {contentType}\r\n" +
                     $"Content-Length: {body.Length}\r\n" +
                     "Cache-Control: no-store\r\n" +
                     "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);

        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
