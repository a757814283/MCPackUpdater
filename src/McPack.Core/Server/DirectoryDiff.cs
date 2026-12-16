using System.Collections.Concurrent;
using System.Diagnostics;

namespace McPack.Core.Server;

public enum DiffChangeKind
{
    Added,
    Modified,
    Deleted,
}

public sealed record DiffEntry(
    string RelativePath,
    DiffChangeKind Kind,
    long OldSize,
    long NewSize)
{
    /// <summary>新增/修改取新目录中的大小，删除取旧目录中的大小。</summary>
    public long Size => Kind == DiffChangeKind.Deleted ? OldSize : NewSize;
}

public sealed record DiffCompareOptions
{
    public required string OldDirectory { get; init; }

    public required string NewDirectory { get; init; }

    public IReadOnlyList<string> ExcludePatterns { get; init; } = DefaultExcludes.Patterns;

    public int MaxConcurrency { get; init; } = 4;
}

public sealed record ManifestDiffOptions
{
    public required string NewDirectory { get; init; }

    /// <summary>服务器 latest manifest 的文件表。</summary>
    public required IReadOnlyDictionary<string, ManifestFileInfo> RemoteFiles { get; init; }

    public IReadOnlyList<string> ExcludePatterns { get; init; } = DefaultExcludes.Patterns;

    public int MaxConcurrency { get; init; } = 4;
}

public sealed record DiffCompareResult(
    string OldDirectory,
    string NewDirectory,
    IReadOnlyList<DiffEntry> Changes,
    int UnchangedCount,
    long ChangedBytes,
    TimeSpan Elapsed)
{
    public int AddedCount => Changes.Count(entry => entry.Kind == DiffChangeKind.Added);

    public int ModifiedCount => Changes.Count(entry => entry.Kind == DiffChangeKind.Modified);

    public int DeletedCount => Changes.Count(entry => entry.Kind == DiffChangeKind.Deleted);

    /// <summary>会写入差异包的文件数（新增 + 修改）；删除项只记录在元数据中。</summary>
    public int PackagedFileCount => AddedCount + ModifiedCount;

    public bool HasChanges => Changes.Count > 0;
}

public sealed class DirectoryDiffException : Exception
{
    public DirectoryDiffException(IReadOnlyList<string> errors)
        : base(BuildMessage(errors))
    {
        Errors = errors.ToArray();
    }

    public IReadOnlyList<string> Errors { get; }

    private static string BuildMessage(IReadOnlyList<string> errors)
    {
        var detail = string.Join("；", errors.Take(5));
        return "对比目录失败：" + detail + (errors.Count > 5 ? $"；……共 {errors.Count} 个错误" : string.Empty);
    }
}

/// <summary>
/// 对比两个发布目录：按相同的 exclude 规则枚举文件，对同名同大小的文件比较 SHA-1，
/// 输出新增、修改、删除的变更列表。根目录 manifest.json 始终自动忽略。
/// </summary>
public static class DirectoryDiff
{
    private const string RootManifestFileName = "manifest.json";

    public static async Task<DiffCompareResult> CompareAsync(
        DiffCompareOptions options,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxConcurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrency 必须大于等于 1。");
        }

        var stopwatch = Stopwatch.StartNew();
        var oldDirectory = ReleaseDirectoryValidator.Validate(options.OldDirectory);
        var newDirectory = ReleaseDirectoryValidator.Validate(options.NewDirectory);
        if (PathUtilities.AreEqual(oldDirectory, newDirectory))
        {
            throw new InvalidOperationException("基准目录和发布目录不能是同一个文件夹。");
        }

        var excluder = new ExcludeMatcher(options.ExcludePatterns);

        progress?.Report(new ScanProgress(ScanPhase.Enumerating, "正在枚举并初步对比两个目录……"));

        var oldFiles = EnumerateFiles(oldDirectory, excluder);
        var newFiles = EnumerateFiles(newDirectory, excluder);

        var violations = ManifestPath.ValidateAll(oldFiles.Keys.Concat(newFiles.Keys));
        if (violations.Count > 0)
        {
            throw new UnsafeManifestPathException(violations);
        }

        var allPaths = oldFiles.Keys
            .Union(newFiles.Keys, StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        var sameSizePairs = new List<(string RelativePath, FileEntry Old, FileEntry New)>();
        foreach (var path in allPaths)
        {
            if (oldFiles.TryGetValue(path, out var oldFile) &&
                newFiles.TryGetValue(path, out var newFile) &&
                oldFile.Size == newFile.Size)
            {
                sameSizePairs.Add((path, oldFile, newFile));
            }
        }

        var modifiedByHash = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        if (sameSizePairs.Count > 0)
        {
            var errors = new ConcurrentBag<string>();
            var completed = 0;

            progress?.Report(new ScanProgress(
                ScanPhase.Hashing,
                $"正在计算 {sameSizePairs.Count} 个文件的 SHA-1……",
                0,
                sameSizePairs.Count));

            await Parallel.ForEachAsync(
                sameSizePairs,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = options.MaxConcurrency,
                    CancellationToken = cancellationToken,
                },
                async (pair, token) =>
                {
                    try
                    {
                        var oldDigest = await FileHasher.ComputeAsync(pair.Old.FullPath, token).ConfigureAwait(false);
                        var newDigest = await FileHasher.ComputeAsync(pair.New.FullPath, token).ConfigureAwait(false);
                        modifiedByHash[pair.RelativePath] =
                            !string.Equals(oldDigest.Sha1, newDigest.Sha1, StringComparison.Ordinal);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        errors.Add($"{pair.RelativePath}: {exception.Message}");
                    }
                    finally
                    {
                        var done = Interlocked.Increment(ref completed);
                        progress?.Report(new ScanProgress(
                            ScanPhase.Hashing,
                            pair.RelativePath,
                            done,
                            sameSizePairs.Count));
                    }
                }).ConfigureAwait(false);

            if (!errors.IsEmpty)
            {
                throw new DirectoryDiffException(errors.OrderBy(error => error, StringComparer.Ordinal).ToArray());
            }
        }

        var changes = new List<DiffEntry>();
        var unchangedCount = 0;

        foreach (var path in allPaths)
        {
            var hasOld = oldFiles.TryGetValue(path, out var oldFile);
            var hasNew = newFiles.TryGetValue(path, out var newFile);

            if (hasOld && hasNew)
            {
                if (oldFile!.Size != newFile!.Size ||
                    (modifiedByHash.TryGetValue(path, out var modified) && modified))
                {
                    changes.Add(new DiffEntry(path, DiffChangeKind.Modified, oldFile.Size, newFile.Size));
                }
                else
                {
                    unchangedCount++;
                }
            }
            else if (hasNew)
            {
                changes.Add(new DiffEntry(path, DiffChangeKind.Added, 0, newFile!.Size));
            }
            else
            {
                changes.Add(new DiffEntry(path, DiffChangeKind.Deleted, oldFile!.Size, 0));
            }
        }

        var changedBytes = changes
            .Where(entry => entry.Kind != DiffChangeKind.Deleted)
            .Sum(entry => entry.NewSize);

        stopwatch.Stop();
        var result = new DiffCompareResult(
            oldDirectory,
            newDirectory,
            changes,
            unchangedCount,
            changedBytes,
            stopwatch.Elapsed);

        progress?.Report(new ScanProgress(
            ScanPhase.Completed,
            $"对比完成：新增 {result.AddedCount}，修改 {result.ModifiedCount}，" +
            $"删除 {result.DeletedCount}，未变 {result.UnchangedCount}。"));

        return result;
    }

    /// <summary>
    /// 把本地发布目录与服务器 latest manifest 对比，结果与 <see cref="CompareAsync"/> 相同；
    /// 返回结果中的 <see cref="DiffCompareResult.OldDirectory"/> 为空字符串（没有本地基准目录）。
    /// </summary>
    public static async Task<DiffCompareResult> CompareWithManifestAsync(
        ManifestDiffOptions options,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.RemoteFiles);
        if (options.MaxConcurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrency 必须大于等于 1。");
        }

        var stopwatch = Stopwatch.StartNew();
        var newDirectory = ReleaseDirectoryValidator.Validate(options.NewDirectory);
        var excluder = new ExcludeMatcher(options.ExcludePatterns);

        progress?.Report(new ScanProgress(ScanPhase.Enumerating, "正在枚举本地目录并对比服务器 manifest……"));

        var localFiles = EnumerateFiles(newDirectory, excluder);
        var remoteFiles = new Dictionary<string, ManifestFileInfo>(StringComparer.Ordinal);
        foreach (var (path, file) in options.RemoteFiles)
        {
            if (file is null ||
                string.Equals(path, RootManifestFileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, DiffPackage.MetadataFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (excluder.IsExcluded(path, out _))
            {
                continue;
            }

            remoteFiles[path] = file;
        }

        var violations = ManifestPath.ValidateAll(localFiles.Keys.Concat(remoteFiles.Keys));
        if (violations.Count > 0)
        {
            throw new UnsafeManifestPathException(violations);
        }

        var allPaths = localFiles.Keys
            .Union(remoteFiles.Keys, StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        var sameSizePairs = new List<(string RelativePath, FileEntry Local, ManifestFileInfo Remote)>();
        foreach (var path in allPaths)
        {
            if (localFiles.TryGetValue(path, out var localFile) &&
                remoteFiles.TryGetValue(path, out var remoteFile) &&
                localFile.Size == remoteFile.Size)
            {
                sameSizePairs.Add((path, localFile, remoteFile));
            }
        }

        var modifiedByHash = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        if (sameSizePairs.Count > 0)
        {
            var errors = new ConcurrentBag<string>();
            var completed = 0;

            progress?.Report(new ScanProgress(
                ScanPhase.Hashing,
                $"正在计算 {sameSizePairs.Count} 个本地文件的 SHA-1……",
                0,
                sameSizePairs.Count));

            await Parallel.ForEachAsync(
                sameSizePairs,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = options.MaxConcurrency,
                    CancellationToken = cancellationToken,
                },
                async (pair, token) =>
                {
                    try
                    {
                        var localDigest = await FileHasher.ComputeAsync(pair.Local.FullPath, token).ConfigureAwait(false);
                        modifiedByHash[pair.RelativePath] =
                            !string.Equals(localDigest.Sha1, pair.Remote.Sha1, StringComparison.Ordinal);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        errors.Add($"{pair.RelativePath}: {exception.Message}");
                    }
                    finally
                    {
                        var done = Interlocked.Increment(ref completed);
                        progress?.Report(new ScanProgress(
                            ScanPhase.Hashing,
                            pair.RelativePath,
                            done,
                            sameSizePairs.Count));
                    }
                }).ConfigureAwait(false);

            if (!errors.IsEmpty)
            {
                throw new DirectoryDiffException(errors.OrderBy(error => error, StringComparer.Ordinal).ToArray());
            }
        }

        var changes = new List<DiffEntry>();
        var unchangedCount = 0;

        foreach (var path in allPaths)
        {
            var hasLocal = localFiles.TryGetValue(path, out var localFile);
            var hasRemote = remoteFiles.TryGetValue(path, out var remoteFile);

            if (hasLocal && hasRemote)
            {
                if (localFile!.Size != remoteFile!.Size ||
                    (modifiedByHash.TryGetValue(path, out var modified) && modified))
                {
                    changes.Add(new DiffEntry(path, DiffChangeKind.Modified, remoteFile.Size, localFile.Size));
                }
                else
                {
                    unchangedCount++;
                }
            }
            else if (hasLocal)
            {
                changes.Add(new DiffEntry(path, DiffChangeKind.Added, 0, localFile!.Size));
            }
            else
            {
                changes.Add(new DiffEntry(path, DiffChangeKind.Deleted, remoteFile!.Size, 0));
            }
        }

        var changedBytes = changes
            .Where(entry => entry.Kind != DiffChangeKind.Deleted)
            .Sum(entry => entry.NewSize);

        stopwatch.Stop();
        var result = new DiffCompareResult(
            string.Empty,
            newDirectory,
            changes,
            unchangedCount,
            changedBytes,
            stopwatch.Elapsed);

        progress?.Report(new ScanProgress(
            ScanPhase.Completed,
            $"对比完成：新增 {result.AddedCount}，修改 {result.ModifiedCount}，" +
            $"删除 {result.DeletedCount}，未变 {result.UnchangedCount}。"));

        return result;
    }

    private static Dictionary<string, FileEntry> EnumerateFiles(
        string directory,
        ExcludeMatcher excluder)
    {
        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

        var files = new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        foreach (var fullPath in Directory.EnumerateFiles(directory, "*", enumerationOptions))
        {
            var relativePath = ManifestPath.ToPosixRelative(Path.GetRelativePath(directory, fullPath));

            // 根目录 manifest.json 属于发布元数据，不参与目录对比；差异包元数据同名文件也跳过。
            if (string.Equals(relativePath, RootManifestFileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(relativePath, DiffPackage.MetadataFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (excluder.IsExcluded(relativePath, out _))
            {
                continue;
            }

            files[relativePath] = new FileEntry(fullPath, new FileInfo(fullPath).Length);
        }

        return files;
    }

    private sealed record FileEntry(string FullPath, long Size);
}
