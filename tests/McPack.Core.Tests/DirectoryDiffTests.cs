using System.IO.Compression;
using System.Text;
using McPack.Core.Server;

namespace McPack.Core.Tests;

public sealed class DirectoryDiffTests
{
    [Fact]
    public async Task Compare_reports_added_modified_deleted_and_unchanged_files()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.GetPath("old"));
        Directory.CreateDirectory(temp.GetPath("new"));
        temp.WriteFile("old/mods/keep.jar", "same");
        temp.WriteFile("new/mods/keep.jar", "same");
        temp.WriteFile("old/mods/change.jar", "old");
        temp.WriteFile("new/mods/change.jar", "new");
        temp.WriteFile("old/config/remove.toml", "bye");
        temp.WriteFile("new/mods/add.jar", "added");

        var result = await DirectoryDiff.CompareAsync(new DiffCompareOptions
        {
            OldDirectory = temp.GetPath("old"),
            NewDirectory = temp.GetPath("new"),
            ExcludePatterns = [],
            MaxConcurrency = 2,
        });

        Assert.True(result.HasChanges);
        Assert.Equal(1, result.AddedCount);
        Assert.Equal(1, result.ModifiedCount);
        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(1, result.UnchangedCount);
        Assert.Equal(2, result.PackagedFileCount);
        Assert.Equal(5 + 3, result.ChangedBytes);

        Assert.Collection(
            result.Changes,
            entry =>
            {
                Assert.Equal("config/remove.toml", entry.RelativePath);
                Assert.Equal(DiffChangeKind.Deleted, entry.Kind);
                Assert.Equal(3, entry.OldSize);
                Assert.Equal(0, entry.NewSize);
                Assert.Equal(3, entry.Size);
            },
            entry =>
            {
                Assert.Equal("mods/add.jar", entry.RelativePath);
                Assert.Equal(DiffChangeKind.Added, entry.Kind);
                Assert.Equal(0, entry.OldSize);
                Assert.Equal(5, entry.NewSize);
                Assert.Equal(5, entry.Size);
            },
            entry =>
            {
                Assert.Equal("mods/change.jar", entry.RelativePath);
                Assert.Equal(DiffChangeKind.Modified, entry.Kind);
                Assert.Equal(3, entry.OldSize);
                Assert.Equal(3, entry.NewSize);
            });
    }

    [Fact]
    public async Task Compare_applies_exclude_patterns_and_ignores_root_manifest()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.GetPath("old"));
        Directory.CreateDirectory(temp.GetPath("new"));
        temp.WriteFile("old/manifest.json", "{\"packVersion\":\"1\"}");
        temp.WriteFile("new/manifest.json", "{\"packVersion\":\"2\"}");
        temp.WriteFile("old/mods/a.jar", "a");
        temp.WriteFile("new/mods/a.jar", "a");
        temp.WriteFile("old/debug.tmp", "one");
        temp.WriteFile("new/debug.tmp", "two");

        var result = await DirectoryDiff.CompareAsync(new DiffCompareOptions
        {
            OldDirectory = temp.GetPath("old"),
            NewDirectory = temp.GetPath("new"),
            ExcludePatterns = ["*.tmp"],
        });

        Assert.False(result.HasChanges);
        Assert.Equal(1, result.UnchangedCount);
        Assert.Empty(result.Changes);
    }

    [Fact]
    public async Task Package_contains_changed_files_and_deletion_metadata()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.GetPath("old"));
        Directory.CreateDirectory(temp.GetPath("new"));
        temp.WriteFile("old/mods/keep.jar", "keep");
        temp.WriteFile("new/mods/keep.jar", "keep");
        temp.WriteFile("old/mods/change.jar", "old");
        temp.WriteFile("new/mods/change.jar", "new-content");
        temp.WriteFile("old/mods/removed.jar", "removed");
        temp.WriteFile("new/mods/added.jar", "added");
        temp.WriteFile("old/manifest.json", "old");
        temp.WriteFile("new/manifest.json", "new");

        var comparison = await DirectoryDiff.CompareAsync(new DiffCompareOptions
        {
            OldDirectory = temp.GetPath("old"),
            NewDirectory = temp.GetPath("new"),
            ExcludePatterns = [],
        });

        var output = temp.GetPath("out/changes.zip");
        var package = await DiffPackageWriter.CreateAsync(comparison, output);

        Assert.True(File.Exists(output));
        Assert.Equal(2, package.PackagedFileCount);
        Assert.Equal(11 + 5, package.PackagedBytes);
        Assert.Equal(new FileInfo(output).Length, package.ZipBytes);
        Assert.Empty(Directory.GetFiles(temp.GetPath("out"), "*.tmp"));

        using var archive = ZipFile.OpenRead(output);
        var names = archive.Entries
            .Select(entry => entry.FullName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var expected = new[]
            {
                DiffPackage.MetadataFileName,
                "mods/added.jar",
                "mods/change.jar",
            }
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected, names);

        var changeEntry = archive.GetEntry("mods/change.jar");
        Assert.NotNull(changeEntry);
        using (var reader = new StreamReader(changeEntry!.Open(), Encoding.UTF8))
        {
            Assert.Equal("new-content", await reader.ReadToEndAsync());
        }

        var metadataEntry = archive.GetEntry(DiffPackage.MetadataFileName);
        Assert.NotNull(metadataEntry);
        await using (var metadataStream = metadataEntry!.Open())
        {
            using var memory = new MemoryStream();
            await metadataStream.CopyToAsync(memory);
            var metadata = DiffPackageMetadata.Deserialize(memory.ToArray());
            Assert.Equal(new[] { "mods/removed.jar" }, metadata.Deleted.ToArray());
        }
    }

    [Fact]
    public async Task Package_with_only_deletions_records_metadata_and_no_file_entries()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.GetPath("old"));
        Directory.CreateDirectory(temp.GetPath("new"));
        temp.WriteFile("old/mods/keep.jar", "keep");
        temp.WriteFile("new/mods/keep.jar", "keep");
        temp.WriteFile("old/mods/removed.jar", "removed");

        var comparison = await DirectoryDiff.CompareAsync(new DiffCompareOptions
        {
            OldDirectory = temp.GetPath("old"),
            NewDirectory = temp.GetPath("new"),
            ExcludePatterns = [],
        });

        Assert.Equal(1, comparison.DeletedCount);
        Assert.Equal(0, comparison.PackagedFileCount);

        var output = temp.GetPath("changes.zip");
        var package = await DiffPackageWriter.CreateAsync(comparison, output);

        Assert.Equal(0, package.PackagedFileCount);
        Assert.Equal(0, package.PackagedBytes);

        using var archive = ZipFile.OpenRead(output);
        Assert.Equal(new[] { DiffPackage.MetadataFileName }, archive.Entries.Select(entry => entry.FullName).ToArray());

        await using var metadataStream = archive.GetEntry(DiffPackage.MetadataFileName)!.Open();
        using var memory = new MemoryStream();
        await metadataStream.CopyToAsync(memory);
        var metadata = DiffPackageMetadata.Deserialize(memory.ToArray());
        Assert.Equal(new[] { "mods/removed.jar" }, metadata.Deleted.ToArray());
    }

    [Fact]
    public async Task Writer_rejects_comparison_without_changes()
    {
        var result = new DiffCompareResult(
            "old",
            "new",
            Array.Empty<DiffEntry>(),
            UnchangedCount: 2,
            ChangedBytes: 0,
            TimeSpan.Zero);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => DiffPackageWriter.CreateAsync(result, Path.Combine(Path.GetTempPath(), "unused.zip")));
    }

    [Fact]
    public async Task CompareWithManifest_reports_changes_against_remote_manifest()
    {
        using var temp = new TempDirectory();
        var local = temp.GetPath("local");
        Directory.CreateDirectory(local);

        temp.WriteFile("local/mods/keep.jar", "same");
        temp.WriteFile("local/mods/change.jar", "new");
        temp.WriteFile("local/mods/resize.jar", "much-longer");
        temp.WriteFile("local/mods/added.jar", "newfile");
        temp.WriteFile("local/config/ignored.tmp", "ignored");
        temp.WriteFile("local/manifest.json", "{}");

        temp.WriteFile("remote-src/keep.jar", "same");
        temp.WriteFile("remote-src/change.jar", "old");
        temp.WriteFile("remote-src/resize.jar", "short");
        temp.WriteFile("remote-src/deleted.jar", "gone");
        temp.WriteFile("remote-src/ignored.tmp", "remote-tmp");

        ManifestFileInfo RemoteInfo(string name)
        {
            var path = temp.GetPath("remote-src/" + name);
            return new ManifestFileInfo(FileHasher.Compute(path).Sha1, new FileInfo(path).Length);
        }

        var remote = new Dictionary<string, ManifestFileInfo>(StringComparer.Ordinal)
        {
            ["mods/keep.jar"] = RemoteInfo("keep.jar"),
            ["mods/change.jar"] = RemoteInfo("change.jar"),
            ["mods/resize.jar"] = RemoteInfo("resize.jar"),
            ["mods/deleted.jar"] = RemoteInfo("deleted.jar"),
            ["config/ignored.tmp"] = RemoteInfo("ignored.tmp"),
        };

        var result = await DirectoryDiff.CompareWithManifestAsync(new ManifestDiffOptions
        {
            NewDirectory = local,
            RemoteFiles = remote,
            ExcludePatterns = ["*.tmp"],
            MaxConcurrency = 2,
        });

        var byPath = result.Changes.ToDictionary(entry => entry.RelativePath, StringComparer.Ordinal);
        Assert.Equal(4, result.Changes.Count);

        Assert.Equal(DiffChangeKind.Added, byPath["mods/added.jar"].Kind);
        Assert.Equal(0, byPath["mods/added.jar"].OldSize);
        Assert.Equal(7, byPath["mods/added.jar"].NewSize);

        Assert.Equal(DiffChangeKind.Modified, byPath["mods/change.jar"].Kind);
        Assert.Equal(3, byPath["mods/change.jar"].OldSize);
        Assert.Equal(3, byPath["mods/change.jar"].NewSize);

        Assert.Equal(DiffChangeKind.Modified, byPath["mods/resize.jar"].Kind);
        Assert.Equal(5, byPath["mods/resize.jar"].OldSize);
        Assert.Equal(11, byPath["mods/resize.jar"].NewSize);

        Assert.Equal(DiffChangeKind.Deleted, byPath["mods/deleted.jar"].Kind);
        Assert.Equal(4, byPath["mods/deleted.jar"].OldSize);
        Assert.Equal(0, byPath["mods/deleted.jar"].NewSize);

        Assert.DoesNotContain("config/ignored.tmp", byPath.Keys);
        Assert.DoesNotContain("manifest.json", byPath.Keys);

        Assert.Equal(1, result.UnchangedCount);
        Assert.Equal(7 + 3 + 11, result.ChangedBytes);
        Assert.Equal(3, result.PackagedFileCount);
        Assert.True(result.HasChanges);
    }

    [Fact]
    public async Task Compare_rejects_same_directory()
    {
        using var temp = new TempDirectory();
        var directory = temp.GetPath("same");
        Directory.CreateDirectory(directory);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DirectoryDiff.CompareAsync(new DiffCompareOptions
        {
            OldDirectory = directory,
            NewDirectory = directory,
            ExcludePatterns = [],
        }));
    }

    [Fact]
    public void Metadata_rejects_unsupported_format_version()
    {
        var json = Encoding.UTF8.GetBytes("{\"formatVersion\":99,\"deleted\":[]}");

        Assert.Throws<InvalidDataException>(() => DiffPackageMetadata.Deserialize(json));
    }
}
