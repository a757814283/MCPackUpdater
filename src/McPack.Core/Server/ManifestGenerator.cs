using System.Diagnostics;

namespace McPack.Core.Server;

public sealed record GenerateOptions
{
    public required string SourceDirectory { get; init; }

    public required string PackVersion { get; init; }

    public required string OutputManifestPath { get; init; }

    public IReadOnlyList<string> ExcludePatterns { get; init; } = DefaultExcludes.Patterns;

    public int MaxConcurrency { get; init; } = 4;

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

public sealed record GenerateResult(
    ManifestDocument Manifest,
    ReleaseScanResult Scan,
    string OutputManifestPath,
    bool PreservedGeneratedAt,
    IReadOnlyList<string> Warnings,
    TimeSpan Elapsed);

/// <summary>
/// 服务端 manifest 生成入口。所有写入都通过同目录临时文件原子替换。
/// </summary>
public static class ManifestGenerator
{
    public static async Task<GenerateResult> GenerateAsync(
        GenerateOptions options,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.PackVersion))
        {
            throw new ArgumentException("版本号不能为空。", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.OutputManifestPath))
        {
            throw new ArgumentException("输出 manifest 路径不能为空。", nameof(options));
        }

        var stopwatch = Stopwatch.StartNew();
        var outputManifestPath = Path.GetFullPath(options.OutputManifestPath);
        var warnings = new List<string>();

        var scan = await ReleaseScanner.ScanAsync(
            new ReleaseScanOptions
            {
                SourceDirectory = options.SourceDirectory,
                ExcludePatterns = options.ExcludePatterns,
                OutputManifestPath = outputManifestPath,
                MaxConcurrency = options.MaxConcurrency,
            },
            progress,
            cancellationToken).ConfigureAwait(false);

        var generatedAt = ManifestDocument.FormatGeneratedAt(options.TimeProvider.GetUtcNow());
        var freshManifest = new ManifestDocument(options.PackVersion, generatedAt, scan.IncludedFiles);

        var preserved = false;
        ManifestDocument? existing = null;

        if (File.Exists(outputManifestPath))
        {
            try
            {
                var existingBytes = await File.ReadAllBytesAsync(outputManifestPath, cancellationToken)
                    .ConfigureAwait(false);
                existing = ManifestJson.Deserialize(existingBytes);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is ManifestException or IOException or UnauthorizedAccessException)
            {
                warnings.Add($"现有 manifest 无法读取，未复用 generatedAt：{exception.Message}");
            }
        }

        var finalManifest = freshManifest;
        if (existing is not null && existing.HasSameContentAs(freshManifest))
        {
            finalManifest = new ManifestDocument(options.PackVersion, existing.GeneratedAt, scan.IncludedFiles);
            preserved = true;
        }

        var bytes = ManifestJson.Serialize(finalManifest);
        progress?.Report(new ScanProgress(ScanPhase.Writing, $"正在写入 {outputManifestPath}……"));
        await AtomicFile.WriteAllBytesAsync(outputManifestPath, bytes, cancellationToken).ConfigureAwait(false);
        progress?.Report(new ScanProgress(ScanPhase.Completed, "manifest 写入完成。"));

        stopwatch.Stop();
        return new GenerateResult(
            finalManifest,
            scan,
            outputManifestPath,
            preserved,
            warnings,
            stopwatch.Elapsed);
    }
}
