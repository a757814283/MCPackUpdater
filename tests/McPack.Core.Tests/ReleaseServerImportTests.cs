using System.IO.Compression;
using McPack.Core.Server;
using McPack.ReleaseServer;
using Microsoft.Extensions.Logging.Abstractions;

namespace McPack.Core.Tests;

public sealed class ReleaseServerImportTests
{
    [Fact]
    public async Task Diff_package_imported_into_draft_matches_target_directory_after_publish()
    {
        using var temp = new TempDirectory();
        PrepareSampleTrees(temp, out var oldDirectory, out var newDirectory);
        var manager = await CreateManagerWithBaseReleaseAsync(temp, oldDirectory);

        var comparison = await CompareDirectoriesAsync(oldDirectory, newDirectory);
        Assert.Equal(2, comparison.AddedCount);
        Assert.Equal(3, comparison.ModifiedCount);
        Assert.Equal(2, comparison.DeletedCount);
        Assert.Equal(1, comparison.UnchangedCount);

        var diffZipPath = temp.GetPath("diff.zip");
        var package = await DiffPackageWriter.CreateAsync(comparison, diffZipPath);
        Assert.Equal(comparison.PackagedFileCount, package.PackagedFileCount);

        DraftImportResponse importResult;
        await using (var diffZip = File.OpenRead(diffZipPath))
        {
            importResult = await manager.ImportDraftPackageAsync(diffZip, diffZip.Length);
        }

        Assert.True(importResult.DraftCreated);
        Assert.Equal(comparison.AddedCount, importResult.Summary.Added);
        Assert.Equal(comparison.ModifiedCount, importResult.Summary.Updated);
        Assert.Equal(comparison.DeletedCount, importResult.Summary.Deleted);
        Assert.Equal(0, importResult.Summary.MissingDeletes);

        await manager.PublishDraftAsync("1.0.1");

        AssertLatestMatchesTargetDirectory(temp.GetPath("overrides/latest"), newDirectory, "1.0.1");
        Assert.False(File.Exists(Path.Combine(temp.GetPath("overrides/latest"), DiffPackage.MetadataFileName)));
    }

    [Fact]
    public async Task Diff_publish_applies_package_publishes_and_matches_target_directory()
    {
        using var temp = new TempDirectory();
        PrepareSampleTrees(temp, out var oldDirectory, out var newDirectory);
        var manager = await CreateManagerWithBaseReleaseAsync(temp, oldDirectory);

        var comparison = await CompareDirectoriesAsync(oldDirectory, newDirectory);
        var diffZipPath = temp.GetPath("diff.zip");
        await DiffPackageWriter.CreateAsync(comparison, diffZipPath);

        PublishDiffReleaseResponse result;
        await using (var diffZip = File.OpenRead(diffZipPath))
        {
            result = await manager.PublishDiffAsync("1.0.1", diffZip, diffZip.Length);
        }

        Assert.Equal("1.0.1", result.Version);
        Assert.Equal(2, result.Changes.Added);
        Assert.Equal(2, result.Changes.Updated);
        Assert.Equal(2, result.Changes.Removed);
        Assert.Equal(1, result.Changes.Unchanged);
        Assert.Equal(comparison.AddedCount, result.Import.Added);
        Assert.Equal(comparison.ModifiedCount, result.Import.Updated);
        Assert.Equal(comparison.DeletedCount, result.Import.Deleted);
        Assert.Equal(0, result.Import.MissingDeletes);

        AssertLatestMatchesTargetDirectory(temp.GetPath("overrides/latest"), newDirectory, "1.0.1");
        Assert.True(Directory.Exists(temp.GetPath("overrides/1.0.0")));
        Assert.False(File.Exists(Path.Combine(temp.GetPath("overrides/latest"), DiffPackage.MetadataFileName)));
        Assert.Empty(Directory.GetDirectories(temp.GetPath("overrides"), ".mcpack-*"));
        Assert.Empty(Directory.GetFiles(temp.GetPath("state/uploads")));

        var status = await manager.GetStatusAsync();
        Assert.Equal("1.0.1", status.CurrentVersion);

        var change = await manager.GetChangeAsync("1.0.1");
        Assert.NotNull(change);
        Assert.Equal(2, change!.Added);
        Assert.Equal(2, change.Updated);
        Assert.Equal(2, change.Removed);
    }

    [Fact]
    public async Task Diff_publish_is_rejected_while_a_draft_exists()
    {
        using var temp = new TempDirectory();
        PrepareSampleTrees(temp, out var oldDirectory, out _);
        var manager = await CreateManagerWithBaseReleaseAsync(temp, oldDirectory);
        await manager.CreateDraftAsync();

        await using var payload = new MemoryStream(new byte[] { 1, 2, 3 });
        var exception = await Assert.ThrowsAsync<ReleaseConflictException>(
            () => manager.PublishDiffAsync("1.0.1", payload, payload.Length));
        Assert.Contains("草稿", exception.Message);
    }

    private static async Task<ReleaseManager> CreateManagerWithBaseReleaseAsync(
        TempDirectory temp,
        string oldDirectory)
    {
        var baseZipPath = temp.GetPath("v1.zip");
        ZipFile.CreateFromDirectory(oldDirectory, baseZipPath);

        var options = new ReleaseServerOptions
        {
            OverridesRoot = temp.GetPath("overrides"),
            StateRoot = temp.GetPath("state"),
            PublicPrefix = "/overrides",
            AdminUsername = "admin",
            AdminPassword = "test-password",
        };
        var manager = new ReleaseManager(options, NullLogger<ReleaseManager>.Instance);
        await manager.InitializeAsync();

        await using var baseZip = File.OpenRead(baseZipPath);
        await manager.PublishAsync("1.0.0", baseZip, baseZip.Length);
        return manager;
    }

    private static Task<DiffCompareResult> CompareDirectoriesAsync(string oldDirectory, string newDirectory)
    {
        return DirectoryDiff.CompareAsync(new DiffCompareOptions
        {
            OldDirectory = oldDirectory,
            NewDirectory = newDirectory,
            ExcludePatterns = DefaultExcludes.Patterns,
        });
    }

    private static void PrepareSampleTrees(
        TempDirectory temp,
        out string oldDirectory,
        out string newDirectory)
    {
        oldDirectory = temp.GetPath("old");
        newDirectory = temp.GetPath("new");
        Directory.CreateDirectory(oldDirectory);
        Directory.CreateDirectory(newDirectory);

        // 基准版本（已发布到服务器）：包含保持不变、内容变化、同大小变化、被删除的文件。
        temp.WriteFile("old/mods/keep.jar", "unchanged-mod");
        temp.WriteFile("old/mods/update.jar", "v1-content");
        temp.WriteFile("old/config/deep/settings.toml", "key = 1");
        temp.WriteFile("old/config/sodium-options.json", "{\"old\":true}");
        temp.WriteFile("old/mods/delete-me.jar", "old-only-mod");
        temp.WriteFile("old/shaders/old.txt", "removed");

        // 目标版本：新增、修改、同大小修改、被服务端 exclude 排除的配置也同步变化。
        temp.WriteFile("new/mods/keep.jar", "unchanged-mod");
        temp.WriteFile("new/mods/update.jar", "v2-content-longer");
        temp.WriteFile("new/config/deep/settings.toml", "key = 2");
        temp.WriteFile("new/config/sodium-options.json", "{\"new\":true}");
        temp.WriteFile("new/mods/added.jar", "brand-new-mod");
        temp.WriteFile("new/config/added.toml", "new = true");
    }

    private static void AssertLatestMatchesTargetDirectory(
        string latestRoot,
        string targetDirectory,
        string expectedVersion)
    {
        // 1. Docker 端 latest 目录内容与目标目录逐文件一致（除根目录 manifest.json 外）。
        var expectedFiles = EnumerateFilesWithHashes(targetDirectory);
        var actualFiles = EnumerateFilesWithHashes(latestRoot)
            .Where(pair => !string.Equals(pair.Key, "manifest.json", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        Assert.Equal(
            expectedFiles.Keys.OrderBy(path => path, StringComparer.Ordinal),
            actualFiles.Keys.OrderBy(path => path, StringComparer.Ordinal));
        foreach (var (relativePath, expectedDigest) in expectedFiles)
        {
            Assert.Equal(expectedDigest, actualFiles[relativePath]);
        }

        // 2. 服务器 manifest 与目标目录中应受管理的文件完全一致。
        var manifest = ManifestJson.Deserialize(
            File.ReadAllBytes(Path.Combine(latestRoot, "manifest.json")));
        Assert.Equal(expectedVersion, manifest.PackVersion);

        var releaseExcluder = new ExcludeMatcher(DefaultReleaseExcludes.Patterns);
        var expectedManagedPaths = expectedFiles.Keys
            .Where(path => !releaseExcluder.IsExcluded(path, out _))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expectedManagedPaths, manifest.Files.Keys.ToArray());
        Assert.DoesNotContain("config/sodium-options.json", manifest.Files.Keys);

        foreach (var path in expectedManagedPaths)
        {
            var digest = expectedFiles[path];
            var manifestFile = manifest.Files[path];
            Assert.Equal(digest.Sha1, manifestFile.Sha1);
            Assert.Equal(digest.Size, manifestFile.Size);
        }
    }

    private static Dictionary<string, FileDigest> EnumerateFilesWithHashes(string root)
    {
        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

        var result = new Dictionary<string, FileDigest>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*", enumerationOptions))
        {
            var relativePath = ManifestPath.ToPosixRelative(Path.GetRelativePath(root, file));
            result[relativePath] = FileHasher.Compute(file);
        }

        return result;
    }
}
