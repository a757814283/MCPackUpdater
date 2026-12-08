using McPack.Core.Server;

namespace McPack.Core.Tests;

public sealed class ReleaseScannerTests
{
    [Fact]
    public async Task Scan_hashes_included_files_and_reports_excluded_files()
    {
        using var temp = new TempDirectory();
        temp.WriteFile("mods/a.jar", "alpha");
        temp.WriteFile("config/deep/foo.toml", "beta");
        temp.WriteFile("debug.tmp", "temporary");
        temp.WriteFile(".git/config", "ignored");

        var output = temp.GetPath("manifest.json");
        var result = await ReleaseScanner.ScanAsync(new ReleaseScanOptions
        {
            SourceDirectory = temp.Root,
            ExcludePatterns = ["*.tmp", ".git/**"],
            OutputManifestPath = output,
            MaxConcurrency = 2,
        });

        Assert.Equal(new[] { "config/deep/foo.toml", "mods/a.jar" }, result.IncludedFiles.Keys.ToArray());
        Assert.Equal(2, result.ExcludedFileCount);
        Assert.Equal(9, result.IncludedTotalBytes);

        var digest = FileHasher.Compute(temp.GetPath("mods/a.jar"));
        Assert.Equal(digest.Sha1, result.IncludedFiles["mods/a.jar"].Sha1);
        Assert.Equal(5, result.IncludedFiles["mods/a.jar"].Size);

        Assert.Contains(result.AllFiles, file =>
            file.RelativePath == "debug.tmp" && file.ExclusionReason == "排除规则：*.tmp");
        Assert.Contains(result.AllFiles, file =>
            file.RelativePath == "mods/a.jar" && !file.IsExcluded);
    }

    [Fact]
    public async Task Scan_automatically_excludes_the_output_manifest()
    {
        using var temp = new TempDirectory();
        temp.WriteFile("mods/a.jar", "alpha");
        temp.WriteFile("manifest.json", "old manifest content");

        var result = await ReleaseScanner.ScanAsync(new ReleaseScanOptions
        {
            SourceDirectory = temp.Root,
            ExcludePatterns = Array.Empty<string>(),
            OutputManifestPath = temp.GetPath("manifest.json"),
        });

        Assert.DoesNotContain("manifest.json", result.IncludedFiles.Keys);
        Assert.Contains(result.AllFiles, file =>
            file.RelativePath == "manifest.json" &&
            file.ExclusionReason == "输出 manifest 自身（自动排除）");
    }

    [Fact]
    public async Task Scan_includes_hidden_files_unless_excluded()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile(".hidden-file", "visible to scanner");
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);

        var result = await ReleaseScanner.ScanAsync(new ReleaseScanOptions
        {
            SourceDirectory = temp.Root,
            ExcludePatterns = Array.Empty<string>(),
        });

        Assert.Contains(".hidden-file", result.IncludedFiles.Keys);
    }

    [Fact]
    public void Validator_rejects_disk_root()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;

        Assert.Throws<InvalidOperationException>(() => ReleaseDirectoryValidator.Validate(root));
    }

    [Fact]
    public void Validator_rejects_user_profile_directory()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Throws<InvalidOperationException>(() => ReleaseDirectoryValidator.Validate(profile));
    }

    [Fact]
    public void Validator_rejects_missing_directory()
    {
        using var temp = new TempDirectory();
        var missing = temp.GetPath("missing-release");

        Assert.Throws<DirectoryNotFoundException>(() => ReleaseDirectoryValidator.Validate(missing));
    }
}
