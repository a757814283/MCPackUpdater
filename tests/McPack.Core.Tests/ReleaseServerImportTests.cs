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
        var oldDirectory = temp.GetPath("old");
        var newDirectory = temp.GetPath("new");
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

        // 先以完整 ZIP 发布基准版本 1.0.0。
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

        await using (var baseZip = File.OpenRead(baseZipPath))
        {
            await manager.PublishAsync("1.0.0", baseZip, baseZip.Length);
        }

        // 与 PackMan “对比并生成差异包” 相同的核心流程。
        var comparison = await DirectoryDiff.CompareAsync(new DiffCompareOptions
        {
            OldDirectory = oldDirectory,
            NewDirectory = newDirectory,
            ExcludePatterns = DefaultExcludes.Patterns,
        });

        Assert.Equal(2, comparison.AddedCount);
        Assert.Equal(3, comparison.ModifiedCount);
        Assert.Equal(2, comparison.DeletedCount);
        Assert.Equal(1, comparison.UnchangedCount);

        var diffZipPath = temp.GetPath("diff.zip");
        var package = await DiffPackageWriter.CreateAsync(comparison, diffZipPath);
        Assert.Equal(comparison.PackagedFileCount, package.PackagedFileCount);

        // 导入差异包：应自动基于 1.0.0 创建草稿并覆盖/删除。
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

        // 发布草稿为新版本。
        await manager.PublishDraftAsync("1.0.1");

        // 1. Docker 端 latest 目录内容与目标目录逐文件一致（除根目录 manifest.json 外）。
        var latestRoot = temp.GetPath("overrides/latest");
        var expectedFiles = EnumerateFilesWithHashes(newDirectory);
        var actualFiles = EnumerateFilesWithHashes(latestRoot)
            .Where(pair => !string.Equals(pair.Key, "manifest.json", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        Assert.Equal(expectedFiles.Keys.OrderBy(p => p, StringComparer.Ordinal), actualFiles.Keys.OrderBy(p => p, StringComparer.Ordinal));
        foreach (var (relativePath, expectedDigest) in expectedFiles)
        {
            Assert.Equal(expectedDigest, actualFiles[relativePath]);
        }

        // 2. 服务器 manifest 与目标目录中应受管理的文件完全一致。
        var manifest = ManifestJson.Deserialize(
            await File.ReadAllBytesAsync(Path.Combine(latestRoot, "manifest.json")));
        Assert.Equal("1.0.1", manifest.PackVersion);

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

        // 3. 差异包元数据文件不应出现在草稿或 latest 中。
        Assert.False(File.Exists(Path.Combine(latestRoot, DiffPackage.MetadataFileName)));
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
