using System.Diagnostics;

namespace McPack.Core.Server;

public enum VerifyIssueKind
{
    MissingOnDisk,
    HashMismatch,
    DiskOnlyUnexpected,
    ManifestNowExcluded,
    DiskOnlyExcluded,
}

public sealed record VerifyIssue(VerifyIssueKind Kind, string Path, string Detail);

public sealed record VerifyOptions
{
    public required string SourceDirectory { get; init; }

    public required string ManifestPath { get; init; }

    public IReadOnlyList<string> ExcludePatterns { get; init; } = DefaultExcludes.Patterns;

    public int MaxConcurrency { get; init; } = 4;
}

public sealed class VerifyReport
{
    public required ManifestDocument Manifest { get; init; }

    public required ReleaseScanResult Scan { get; init; }

    public required IReadOnlyList<VerifyIssue> Issues { get; init; }

    public required TimeSpan Elapsed { get; init; }

    public int MissingCount => Count(VerifyIssueKind.MissingOnDisk);

    public int HashMismatchCount => Count(VerifyIssueKind.HashMismatch);

    public int DiskOnlyUnexpectedCount => Count(VerifyIssueKind.DiskOnlyUnexpected);

    public int ManifestNowExcludedCount => Count(VerifyIssueKind.ManifestNowExcluded);

    public int DiskOnlyExcludedCount => Count(VerifyIssueKind.DiskOnlyExcluded);

    public bool HasProblems =>
        MissingCount > 0 ||
        HashMismatchCount > 0 ||
        DiskOnlyUnexpectedCount > 0 ||
        ManifestNowExcludedCount > 0;

    private int Count(VerifyIssueKind kind)
    {
        return Issues.Count(issue => issue.Kind == kind);
    }
}

/// <summary>
/// 重新扫描发布目录并报告三类差异：
/// 1. manifest 有、磁盘无；2. 哈希不一致；3. 磁盘有、manifest 无。
///
/// 第三类再细分为“当前规则会排除”和“未排除的新文件”，避免把正常的临时文件
/// 和有可能是漏发包的内容混在一起。
/// </summary>
public static class ManifestVerifier
{
    public static async Task<VerifyReport> VerifyAsync(
        VerifyOptions options,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ManifestPath))
        {
            throw new ArgumentException("manifest 路径不能为空。", nameof(options));
        }

        var stopwatch = Stopwatch.StartNew();
        var manifestPath = Path.GetFullPath(options.ManifestPath);
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"manifest 文件不存在：{manifestPath}", manifestPath);
        }

        var manifestBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        var manifest = ManifestJson.Deserialize(manifestBytes);

        var scan = await ReleaseScanner.ScanAsync(
            new ReleaseScanOptions
            {
                SourceDirectory = options.SourceDirectory,
                ExcludePatterns = options.ExcludePatterns,
                OutputManifestPath = manifestPath,
                MaxConcurrency = options.MaxConcurrency,
            },
            progress,
            cancellationToken).ConfigureAwait(false);

        progress?.Report(new ScanProgress(ScanPhase.Completed, "正在比对 manifest 与磁盘……"));

        var scannedByPath = new Dictionary<string, ScannedFile>(PathUtilities.Comparer);
        foreach (var scannedFile in scan.AllFiles)
        {
            if (!scannedByPath.TryAdd(scannedFile.RelativePath, scannedFile))
            {
                throw new ReleaseScanException(new[]
                {
                    $"发布目录存在仅大小写不同的重复路径：{scannedFile.RelativePath}",
                });
            }
        }

        var issues = new List<VerifyIssue>();

        foreach (var (path, expectedFile) in manifest.Files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!scannedByPath.TryGetValue(path, out var scannedFile))
            {
                issues.Add(new VerifyIssue(
                    VerifyIssueKind.MissingOnDisk,
                    path,
                    "manifest 中有该文件，但磁盘上不存在。"));
                continue;
            }

            if (scannedFile.IsExcluded)
            {
                issues.Add(new VerifyIssue(
                    VerifyIssueKind.ManifestNowExcluded,
                    path,
                    $"该文件仍在 manifest 中，但当前规则会排除它：{scannedFile.ExclusionReason}"));
            }

            ManifestFileInfo actualFile;
            if (scan.IncludedFiles.TryGetValue(scannedFile.RelativePath, out var includedInfo))
            {
                actualFile = includedInfo;
            }
            else
            {
                try
                {
                    var digest = await FileHasher.ComputeAsync(scannedFile.FullPath, cancellationToken)
                        .ConfigureAwait(false);
                    actualFile = new ManifestFileInfo(digest.Sha1, digest.Size);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    issues.Add(new VerifyIssue(
                        VerifyIssueKind.HashMismatch,
                        path,
                        $"无法读取磁盘文件：{exception.Message}"));
                    continue;
                }
            }

            if (actualFile.Size != expectedFile.Size ||
                !string.Equals(actualFile.Sha1, expectedFile.Sha1, StringComparison.Ordinal))
            {
                issues.Add(new VerifyIssue(
                    VerifyIssueKind.HashMismatch,
                    path,
                    $"manifest: sha1={expectedFile.Sha1}, size={expectedFile.Size}；" +
                    $"磁盘: sha1={actualFile.Sha1}, size={actualFile.Size}"));
            }
        }

        var manifestPaths = new HashSet<string>(manifest.Files.Keys, PathUtilities.Comparer);
        foreach (var scannedFile in scan.AllFiles)
        {
            // manifest 自己永远是“磁盘有、清单无”，但它不是待分发内容，不进入第三类噪音。
            if (PathUtilities.AreEqual(Path.GetFullPath(scannedFile.FullPath), manifestPath))
            {
                continue;
            }

            if (manifestPaths.Contains(scannedFile.RelativePath))
            {
                continue;
            }

            issues.Add(scannedFile.IsExcluded
                ? new VerifyIssue(
                    VerifyIssueKind.DiskOnlyExcluded,
                    scannedFile.RelativePath,
                    scannedFile.ExclusionReason ?? "已被 exclude 排除")
                : new VerifyIssue(
                    VerifyIssueKind.DiskOnlyUnexpected,
                    scannedFile.RelativePath,
                    "磁盘上有该文件，但 manifest 没有，且它没有被当前 exclude 排除。"));
        }

        var sortedIssues = issues
            .OrderBy(issue => issue.Kind)
            .ThenBy(issue => issue.Path, StringComparer.Ordinal)
            .ToArray();

        stopwatch.Stop();
        progress?.Report(new ScanProgress(ScanPhase.Completed, "复查完成。"));

        return new VerifyReport
        {
            Manifest = manifest,
            Scan = scan,
            Issues = sortedIssues,
            Elapsed = stopwatch.Elapsed,
        };
    }
}
