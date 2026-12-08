using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

var root = Environment.GetEnvironmentVariable("MCPACK_STATIC_ROOT");
var urls = Environment.GetEnvironmentVariable("MCPACK_STATIC_URLS") ?? "http://127.0.0.1:48765";

if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
{
    Console.Error.WriteLine("MCPACK_STATIC_ROOT must point to an existing directory.");
    return 2;
}

var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
var rootWithSeparator = fullRoot + Path.DirectorySeparatorChar;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(urls);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var app = builder.Build();

// 自定义文件响应，保证 .index/ 等以点开头的目录、中文路径和未知扩展名都能下载。
app.Run(async context =>
{
    var request = context.Request;
    if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        return;
    }

    var relativePath = (request.Path.Value ?? "/").TrimStart('/');
    if (relativePath.Length == 0)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var candidate = Path.GetFullPath(
        Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    if (!candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) ||
        !File.Exists(candidate))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsync("not found");
        return;
    }

    var file = new FileInfo(candidate);
    context.Response.ContentLength = file.Length;
    context.Response.ContentType = string.Equals(
        Path.GetExtension(candidate),
        ".json",
        StringComparison.OrdinalIgnoreCase)
        ? "application/json"
        : "application/octet-stream";
    context.Response.Headers.CacheControl = "no-store";

    if (HttpMethods.IsHead(request.Method))
    {
        return;
    }

    await context.Response.SendFileAsync(candidate, context.RequestAborted);
});

Console.WriteLine($"Serving {fullRoot}");
Console.WriteLine($"Listening on {urls}");
await app.RunAsync();
return 0;
