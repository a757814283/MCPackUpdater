using System.Globalization;
using McPack.Core;
using McPack.ReleaseServer;
using Microsoft.AspNetCore.StaticFiles;

ReleaseServerOptions options;
try
{
    options = ReleaseServerOptions.FromEnvironment();
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Limits.MaxRequestBodySize = options.MaxUploadBytes;
    kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(2);
});

builder.Services.AddSingleton(options);
builder.Services.AddSingleton<ReleaseManager>();

var app = builder.Build();

app.UseMiddleware<AdminAuthMiddleware>();

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        context.Context.Response.Headers.CacheControl = "no-store";
    },
});

// 后台也能直接提供 /overrides 静态文件；生产 Compose 也可以由 nginx 提供。
// 不使用 StaticFileMiddleware：它默认不返回目录中以 "." 开头的合法文件
// （例如 config/euphoria_patcher/.data.json）。
var contentTypeProvider = new FileExtensionContentTypeProvider();
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments(options.PublicPrefix))
    {
        await next();
        return;
    }

    if (!HttpMethods.IsGet(context.Request.Method) &&
        !HttpMethods.IsHead(context.Request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        return;
    }

    var relativePath = (context.Request.Path.Value ?? string.Empty)
        .Substring(options.PublicPrefix.Length)
        .TrimStart('/');

    if (relativePath.Length == 0)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    // .mcpack-* 是后台保留目录（staging、草稿、上传临时文件），绝不能公开访问。
    var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (segments.Length == 0 ||
        segments[0].StartsWith(".mcpack-", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    string fullPath;
    try
    {
        fullPath = ManifestPath.ResolveUnderRoot(options.OverridesRoot, relativePath);
    }
    catch
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    if (!File.Exists(fullPath))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var fileInfo = new FileInfo(fullPath);
    context.Response.ContentLength = fileInfo.Length;
    context.Response.ContentType = contentTypeProvider.TryGetContentType(fullPath, out var contentType)
        ? contentType
        : "application/octet-stream";
    context.Response.Headers.CacheControl =
        string.Equals(segments[0], "latest", StringComparison.OrdinalIgnoreCase)
            ? "no-store, no-cache, must-revalidate"
            : "public, max-age=31536000, immutable";
    context.Response.Headers["Last-Modified"] =
        fileInfo.LastWriteTimeUtc.ToString("R", CultureInfo.InvariantCulture);

    if (HttpMethods.IsHead(context.Request.Method))
    {
        return;
    }

    await context.Response.SendFileAsync(fullPath, context.RequestAborted);
});

app.MapGet("/", () => Results.Redirect("/admin/"));
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/status", async (ReleaseManager manager, CancellationToken cancellationToken) =>
{
    var status = await manager.GetStatusAsync(cancellationToken);
    return Results.Ok(status);
});

app.MapGet(
    "/api/changes/{version}",
    async (string version, ReleaseManager manager, CancellationToken cancellationToken) =>
    {
        var change = await manager.GetChangeAsync(version, cancellationToken);
        return change is null
            ? Results.NotFound(new { error = "没有该版本的变更记录。" })
            : Results.Ok(change);
    });

app.MapGet(
    "/api/excludes",
    async (ReleaseManager manager, CancellationToken cancellationToken) =>
    {
        var patterns = await manager.GetExcludePatternsAsync(cancellationToken);
        return Results.Ok(new ExcludePatternsDto(patterns));
    });

app.MapPut(
    "/api/excludes",
    async (
        UpdateExcludePatternsRequest request,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var patterns = await manager.SetExcludePatternsAsync(request.Patterns, cancellationToken);
            return Results.Ok(new ExcludePatternsDto(patterns));
        }
        catch (ReleaseValidationException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to save exclude patterns");
            return Results.Problem(
                title: "保存排除规则失败",
                detail: exception.Message,
                statusCode: StatusCodes.Status500InternalServerError);
        }
    });

app.MapPost(
    "/api/latest/manifest",
    async (
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await manager.RegenerateLatestManifestAsync(cancellationToken);
            return Results.Ok(result);
        }
        catch (ReleaseValidationException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (ReleaseConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to regenerate latest manifest");
            return Results.Problem(
                title: "重新生成 manifest 失败",
                detail: exception.Message,
                statusCode: StatusCodes.Status500InternalServerError);
        }
    });

app.MapDelete(
    "/api/releases/{version}",
    async (
        string version,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var deleted = await manager.DeleteVersionAsync(version, cancellationToken);
            return deleted
                ? Results.NoContent()
                : Results.NotFound(new { error = "该版本不存在或已经被删除。" });
        }
        catch (ReleaseValidationException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (ReleaseConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to delete version {Version}", version);
            return Results.Problem(
                title: "删除失败",
                detail: exception.Message,
                statusCode: StatusCodes.Status500InternalServerError);
        }
    });

app.MapPost(
    "/api/releases",
    async (
        HttpRequest request,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        var version = request.Query["version"].ToString();

        try
        {
            var result = await manager.PublishAsync(
                version,
                request.Body,
                request.ContentLength,
                cancellationToken);

            return Results.Ok(result);
        }
        catch (ReleaseValidationException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (ReleaseConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (OperationCanceledException) when (request.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Release upload failed for version {Version}", version);
            return Results.Problem(
                title: "发布失败",
                detail: exception.Message,
                statusCode: StatusCodes.Status500InternalServerError);
        }
    });

app.MapPost(
    "/api/releases/diff",
    async (
        HttpRequest request,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        var version = request.Query["version"].ToString();

        try
        {
            var result = await manager.PublishDiffAsync(
                version,
                request.Body,
                request.ContentLength,
                cancellationToken);

            return Results.Ok(result);
        }
        catch (ReleaseValidationException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (ReleaseConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (OperationCanceledException) when (request.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Diff release upload failed for version {Version}", version);
            return Results.Problem(
                title: "发布失败",
                detail: exception.Message,
                statusCode: StatusCodes.Status500InternalServerError);
        }
    });

app.MapGet(
    "/api/draft",
    async (ReleaseManager manager, CancellationToken cancellationToken) =>
    {
        var status = await manager.GetDraftStatusAsync(cancellationToken);
        return Results.Ok(status);
    });

app.MapPost(
    "/api/draft",
    async (
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var status = await manager.CreateDraftAsync(cancellationToken);
            return Results.Ok(status);
        }
        catch (Exception exception)
        {
            return ApiError(logger, exception, "创建草稿失败");
        }
    });

app.MapDelete(
    "/api/draft",
    async (
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            await manager.DiscardDraftAsync(cancellationToken);
            return Results.NoContent();
        }
        catch (Exception exception)
        {
            return ApiError(logger, exception, "丢弃草稿失败");
        }
    });

app.MapGet(
    "/api/draft/files",
    async (
        string? path,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var directory = await manager.GetDraftDirectoryAsync(path, cancellationToken);
            return directory is null
                ? Results.NotFound(new { error = "草稿目录不存在。" })
                : Results.Ok(directory);
        }
        catch (Exception exception)
        {
            return ApiError(logger, exception, "读取草稿目录失败");
        }
    });

app.MapPut(
    "/api/draft/files",
    async (
        string? path,
        HttpRequest request,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var entry = await manager.UploadDraftFileAsync(
                path,
                request.Body,
                request.ContentLength,
                cancellationToken);
            return Results.Ok(entry);
        }
        catch (Exception exception)
        {
            return ApiError(logger, exception, "上传草稿文件失败");
        }
    });

app.MapDelete(
    "/api/draft/files",
    async (
        string? path,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var deleted = await manager.DeleteDraftEntryAsync(path, cancellationToken);
            return deleted
                ? Results.NoContent()
                : Results.NotFound(new { error = "文件或文件夹不存在。" });
        }
        catch (Exception exception)
        {
            return ApiError(logger, exception, "删除草稿文件失败");
        }
    });

app.MapPost(
    "/api/draft/folders",
    async (
        string? path,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            await manager.CreateDraftDirectoryAsync(path, cancellationToken);
            return Results.NoContent();
        }
        catch (Exception exception)
        {
            return ApiError(logger, exception, "新建草稿文件夹失败");
        }
    });

app.MapGet(
    "/api/draft/raw",
    async (
        string? path,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var fullPath = await manager.GetDraftFilePathAsync(path, cancellationToken);
            if (fullPath is null)
            {
                return Results.NotFound(new { error = "文件不存在。" });
            }

            var contentType = contentTypeProvider.TryGetContentType(fullPath, out var type)
                ? type
                : "application/octet-stream";
            return Results.File(fullPath, contentType, Path.GetFileName(fullPath));
        }
        catch (Exception exception)
        {
            return ApiError(logger, exception, "读取草稿文件失败");
        }
    });

app.MapPost(
    "/api/draft/import",
    async (
        HttpRequest request,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await manager.ImportDraftPackageAsync(
                request.Body,
                request.ContentLength,
                cancellationToken);
            return Results.Ok(result);
        }
        catch (Exception exception)
        {
            return ApiError(logger, exception, "导入差异包失败");
        }
    });

app.MapPost(
    "/api/draft/publish",
    async (
        string? version,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await manager.PublishDraftAsync(version ?? string.Empty, cancellationToken);
            return Results.Ok(result);
        }
        catch (Exception exception)
        {
            return ApiError(logger, exception, "发布草稿失败");
        }
    });

app.MapPost(
    "/api/releases/{version}/rollback",
    async (
        string version,
        ReleaseManager manager,
        ILogger<ReleaseManager> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await manager.RollbackAsync(version, cancellationToken);
            return Results.Ok(result);
        }
        catch (Exception exception)
        {
            return ApiError(logger, exception, "回滚失败");
        }
    });

try
{
    var manager = app.Services.GetRequiredService<ReleaseManager>();
    await manager.InitializeAsync();
}
catch (Exception exception)
{
    app.Logger.LogCritical(exception, "Release manager initialization failed.");
    return 1;
}

await app.RunAsync();
return 0;

static IResult ApiError(ILogger logger, Exception exception, string title)
{
    if (exception is OperationCanceledException)
    {
        return Results.StatusCode(499);
    }

    if (exception is ReleaseValidationException validation)
    {
        return Results.BadRequest(new { error = validation.Message });
    }

    if (exception is ReleaseConflictException conflict)
    {
        return Results.Conflict(new { error = conflict.Message });
    }

    logger.LogError(exception, "{Title}", title);
    return Results.Problem(
        title: title,
        detail: exception.Message,
        statusCode: StatusCodes.Status500InternalServerError);
}
