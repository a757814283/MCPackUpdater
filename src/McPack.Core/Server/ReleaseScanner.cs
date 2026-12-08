using System.Collections.Concurrent;
using System.Diagnostics;

namespace McPack.Core.Server;

public enum ScanPhase
{
    Enumerating,
    Hashing,
    Writing,
    Completed,
}

public sealed record ScanProgress(ScanPhase Phase, string Message, int Completed = 0, int Total = 0);

public sealed class ReleaseScanException : Exception
{
    public ReleaseScanException(IReadOnlyList<string> errors)
        : base("扫描发布目录失败：" + string.Join("；", errors.Take(5)) + (errors.Count > 5 ? $"；……共 {errors.Count} 个错误" : string.Empty))
    {
        Errors = errors.ToArray();
    }

    public IReadOnlyList<string> Errors { get; }
}

public sealed record ScannedFile(string RelativePath, string FullPath, string? ExclusionReason)
{
    public bool IsExcluded => ExclusionReason is not null;
}

public sealed record ReleaseScanResult(
    string SourceDirectory,
    IReadOnlyDictionary<string, ManifestFileInfo> IncludedFiles,
    IReadOnlyList<ScannedFile> AllFiles,
    int ExcludedFileCount,
    long IncludedTotalBytes,
    TimeSpan Elapsed)
{
    public int IncludedFileCount => IncludedFiles.Count;
}

public sealed record ReleaseScanOptions
{
    public required string SourceDirectory { get; init; }

    public IReadOnlyList<string> ExcludePatterns { get; init; } = DefaultExcludes.Patterns;

    /// <summary>
    /// 输出 manifest 自身。即使未命中 exclude，也绝不能把它自己写进文件表。
    /// </summary>
    public string? OutputManifestPath { get; init; }

    public int MaxConcurrency { get; init; } = 4;
}

/// <summary>
/// 发布目录全量扫描器。默认纳入所有普通文件，exclude 只负责黑名单排除。
/// </summary>
public static class ReleaseScanner
{
    public static async Task<ReleaseScanResult> ScanAsync(
        ReleaseScanOptions options,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxConcurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrency 必须大于等于 1。");
        }

        var stopwatch = Stopwatch.StartNew();
        var sourceDirectory = ReleaseDirectoryValidator.Validate(options.SourceDirectory);
        var excluder = new ExcludeMatcher(options.ExcludePatterns);
        var outputManifestPath = string.IsNullOrWhiteSpace(options.OutputManifestPath)
            ? null
            : Path.GetFullPath(options.OutputManifestPath);

        progress?.Report(new ScanProgress(ScanPhase.Enumerating, "正在枚举发布目录……"));

        var allFiles = EnumerateFiles(sourceDirectory, excluder, outputManifestPath);
        var includedFiles = allFiles.Where(file => !file.IsExcluded).ToArray();
        var excludedCount = allFiles.Count - includedFiles.Length;

        var violations = ManifestPath.ValidateAll(includedFiles.Select(file => file.RelativePath));
        if (violations.Count > 0)
        {
            throw new UnsafeManifestPathException(violations);
        }

        var hashes = new ConcurrentDictionary<string, ManifestFileInfo>(StringComparer.Ordinal);
        var errors = new ConcurrentBag<string>();
        var completed = 0;

        progress?.Report(new ScanProgress(
            ScanPhase.Hashing,
            $"正在计算 {includedFiles.Length} 个文件的 SHA-1……",
            0,
            includedFiles.Length));

        await Parallel.ForEachAsync(
            includedFiles,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = options.MaxConcurrency,
                CancellationToken = cancellationToken,
            },
            async (file, token) =>
            {
                try
                {
                    var digest = await FileHasher.ComputeAsync(file.FullPath, token).ConfigureAwait(false);
                    hashes[file.RelativePath] = new ManifestFileInfo(digest.Sha1, digest.Size);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    errors.Add($"{file.RelativePath}: {exception.Message}");
                }
                finally
                {
                    var done = Interlocked.Increment(ref completed);
                    progress?.Report(new ScanProgress(
                        ScanPhase.Hashing,
                        file.RelativePath,
                        done,
                        includedFiles.Length));
                }
            }).ConfigureAwait(false);

        if (!errors.IsEmpty)
        {
            throw new ReleaseScanException(errors.OrderBy(error => error, StringComparer.Ordinal).ToArray());
        }

        var sortedHashes = new SortedDictionary<string, ManifestFileInfo>(hashes, StringComparer.Ordinal);
        var result = new ReleaseScanResult(
            sourceDirectory,
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, ManifestFileInfo>(sortedHashes),
            allFiles,
            excludedCount,
            sortedHashes.Values.Sum(file => file.Size),
            stopwatch.Elapsed);

        progress?.Report(new ScanProgress(
            ScanPhase.Completed,
            $"扫描完成：纳入 {result.IncludedFileCount} 个文件，排除 {excludedCount} 个。",
            includedFiles.Length,
            includedFiles.Length));

        return result;
    }

    private static List<ScannedFile> EnumerateFiles(
        string sourceDirectory,
        ExcludeMatcher excluder,
        string? outputManifestPath)
    {
        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

        var files = new List<ScannedFile>();
        foreach (var fullPath in Directory.EnumerateFiles(sourceDirectory, "*", enumerationOptions))
        {
            var relativePath = ManifestPath.ToPosixRelative(Path.GetRelativePath(sourceDirectory, fullPath));

            string? exclusionReason = null;
            if (outputManifestPath is not null &&
                PathUtilities.AreEqual(Path.GetFullPath(fullPath), outputManifestPath))
            {
                exclusionReason = "输出 manifest 自身（自动排除）";
            }
            else if (excluder.IsExcluded(relativePath, out var pattern))
            {
                exclusionReason = $"排除规则：{pattern}";
            }

            files.Add(new ScannedFile(relativePath, fullPath, exclusionReason));
        }

        files.Sort((left, right) => StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath));
        return files;
    }
}
