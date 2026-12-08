using McPack.Core.Server;

namespace McPack.Core.Tests;

public sealed class ManifestVerifierTests
{
    [Fact]
    public async Task Verify_reports_missing_hash_mismatch_excluded_and_unexpected_files()
    {
        using var temp = new TempDirectory();
        var source = temp.GetPath("release");
        Directory.CreateDirectory(source);
        temp.WriteFile("release/mods/a.jar", "base");
        temp.WriteFile("release/config/foo.toml", "setting=1");
        temp.WriteFile("release/temp.tmp", "ignored");

        var manifestPath = Path.Combine(source, "manifest.json");
        var generateOptions = new GenerateOptions
        {
            SourceDirectory = source,
            PackVersion = "1.0.0",
            OutputManifestPath = manifestPath,
            ExcludePatterns = ["*.tmp"],
            MaxConcurrency = 2,
        };
        await ManifestGenerator.GenerateAsync(generateOptions);

        temp.WriteFile("release/config/foo.toml", "setting=2-longer");
        File.Delete(temp.GetPath("release/mods/a.jar"));
        temp.WriteFile("release/new/untracked.txt", "new file");
        temp.WriteFile("release/another.tmp", "ignored too");

        var report = await ManifestVerifier.VerifyAsync(new VerifyOptions
        {
            SourceDirectory = source,
            ManifestPath = manifestPath,
            ExcludePatterns = ["*.tmp"],
            MaxConcurrency = 2,
        });

        Assert.Equal(1, report.MissingCount);
        Assert.Equal(1, report.HashMismatchCount);
        Assert.Equal(1, report.DiskOnlyUnexpectedCount);
        Assert.Equal(2, report.DiskOnlyExcludedCount);
        Assert.True(report.HasProblems);

        Assert.Contains(report.Issues, issue =>
            issue.Kind == VerifyIssueKind.MissingOnDisk && issue.Path == "mods/a.jar");
        Assert.Contains(report.Issues, issue =>
            issue.Kind == VerifyIssueKind.HashMismatch && issue.Path == "config/foo.toml");
        Assert.Contains(report.Issues, issue =>
            issue.Kind == VerifyIssueKind.DiskOnlyUnexpected && issue.Path == "new/untracked.txt");
        Assert.Contains(report.Issues, issue =>
            issue.Kind == VerifyIssueKind.DiskOnlyExcluded && issue.Path == "another.tmp");
        Assert.DoesNotContain(report.Issues, issue => issue.Path == "manifest.json");
    }

    [Fact]
    public async Task Verify_warns_when_manifest_file_is_excluded_by_current_rules()
    {
        using var temp = new TempDirectory();
        var source = temp.GetPath("release");
        Directory.CreateDirectory(source);
        temp.WriteFile("release/config/foo.toml", "setting=1");
        temp.WriteFile("release/mods/a.jar", "jar");

        var manifestPath = Path.Combine(source, "manifest.json");
        await ManifestGenerator.GenerateAsync(new GenerateOptions
        {
            SourceDirectory = source,
            PackVersion = "1.0.0",
            OutputManifestPath = manifestPath,
            ExcludePatterns = [],
        });

        var report = await ManifestVerifier.VerifyAsync(new VerifyOptions
        {
            SourceDirectory = source,
            ManifestPath = manifestPath,
            ExcludePatterns = ["config/**"],
        });

        Assert.Equal(1, report.ManifestNowExcludedCount);
        Assert.True(report.HasProblems);
        Assert.Contains(report.Issues, issue =>
            issue.Kind == VerifyIssueKind.ManifestNowExcluded &&
            issue.Path == "config/foo.toml");
        Assert.Equal(0, report.MissingCount);
        Assert.Equal(0, report.HashMismatchCount);
    }

    [Fact]
    public async Task Verify_accepts_unchanged_manifest_and_skips_manifest_file_in_disk_only_list()
    {
        using var temp = new TempDirectory();
        var source = temp.GetPath("release");
        Directory.CreateDirectory(source);
        temp.WriteFile("release/a.txt", "a");

        var manifestPath = Path.Combine(source, "manifest.json");
        await ManifestGenerator.GenerateAsync(new GenerateOptions
        {
            SourceDirectory = source,
            PackVersion = "1.0.0",
            OutputManifestPath = manifestPath,
            ExcludePatterns = [],
        });

        var report = await ManifestVerifier.VerifyAsync(new VerifyOptions
        {
            SourceDirectory = source,
            ManifestPath = manifestPath,
            ExcludePatterns = [],
        });

        Assert.Empty(report.Issues);
        Assert.False(report.HasProblems);
        Assert.Equal("1.0.0", report.Manifest.PackVersion);
    }
}
