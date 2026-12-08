using System.Security.Cryptography;
using System.Text;

namespace McPack.ReleaseServer;

public sealed class AdminAuthMiddleware
{
    public const string CsrfHeaderName = "X-McPack-Admin";

    private readonly RequestDelegate _next;
    private readonly ReleaseServerOptions _options;

    public AdminAuthMiddleware(RequestDelegate next, ReleaseServerOptions options)
    {
        _next = next;
        _options = options;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        if (!path.StartsWithSegments("/admin") && !path.StartsWithSegments("/api"))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (!IsAuthenticated(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate =
                "Basic realm=\"MCPackUpdater Admin\", charset=\"UTF-8\"";
            await context.Response.WriteAsync("Authentication required.").ConfigureAwait(false);
            return;
        }

        if (!IsReadOnlyMethod(context.Request.Method))
        {
            var csrfHeader = context.Request.Headers[CsrfHeaderName].ToString();
            if (!string.Equals(csrfHeader, "1", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response
                    .WriteAsJsonAsync(new { error = $"缺少 {CsrfHeaderName}: 1 请求头。" })
                    .ConfigureAwait(false);
                return;
            }
        }

        await _next(context).ConfigureAwait(false);
    }

    private bool IsAuthenticated(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string decoded;
        try
        {
            var encoded = authorization[6..].Trim();
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }
        catch (Exception exception) when (exception is FormatException or DecoderFallbackException)
        {
            return false;
        }

        var separator = decoded.IndexOf(':');
        if (separator < 0)
        {
            return false;
        }

        var username = decoded[..separator];
        var password = decoded[(separator + 1)..];

        return FixedTimeEquals(username, _options.AdminUsername) &
               FixedTimeEquals(password, _options.AdminPassword);
    }

    private static bool FixedTimeEquals(string actual, string expected)
    {
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    private static bool IsReadOnlyMethod(string method)
    {
        return HttpMethods.IsGet(method) ||
               HttpMethods.IsHead(method) ||
               HttpMethods.IsOptions(method);
    }
}
