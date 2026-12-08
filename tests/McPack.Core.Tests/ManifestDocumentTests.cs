namespace McPack.Core.Tests;

public sealed class ManifestDocumentTests
{
    private static ManifestFileInfo Info(char sha1Character = 'a', long size = 1)
    {
        return new ManifestFileInfo(new string(sha1Character, 40), size);
    }

    [Fact]
    public void Files_are_exposed_in_ordinal_sorted_order()
    {
        var files = new Dictionary<string, ManifestFileInfo>(StringComparer.Ordinal)
        {
            ["mods/z.jar"] = Info('a'),
            ["config/a.toml"] = Info('b'),
            ["mods/m.jar"] = Info('c'),
        };

        var manifest = new ManifestDocument("4.1.12", "2026-12-05T10:00:00Z", files);

        Assert.Equal(
            new[] { "config/a.toml", "mods/m.jar", "mods/z.jar" },
            manifest.Files.Keys.ToArray());
        Assert.Equal(1, manifest.ManifestVersion);
    }

    [Fact]
    public void Constructor_rejects_unsupported_manifest_version()
    {
        var files = new Dictionary<string, ManifestFileInfo>();

        Assert.Throws<ManifestFormatException>(
            () => new ManifestDocument(2, "4.1.12", "2026-12-05T10:00:00Z", files));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_rejects_empty_pack_version(string packVersion)
    {
        var files = new Dictionary<string, ManifestFileInfo>();

        Assert.Throws<ManifestFormatException>(
            () => new ManifestDocument(packVersion, "2026-12-05T10:00:00Z", files));
    }

    [Fact]
    public void Constructor_rejects_empty_generated_at()
    {
        var files = new Dictionary<string, ManifestFileInfo>();

        Assert.Throws<ManifestFormatException>(
            () => new ManifestDocument("4.1.12", "", files));
    }

    [Fact]
    public void Constructor_rejects_null_file_table()
    {
        Assert.Throws<ArgumentNullException>(
            () => new ManifestDocument("4.1.12", "2026-12-05T10:00:00Z", null!));
    }

    [Fact]
    public void Constructor_collects_all_invalid_paths()
    {
        var files = new Dictionary<string, ManifestFileInfo>(StringComparer.Ordinal)
        {
            ["../evil.txt"] = Info(),
            ["/etc/passwd"] = Info(),
            [@"C:\evil.txt"] = Info(),
            ["mods/ok.jar"] = Info(),
        };

        var exception = Assert.Throws<UnsafeManifestPathException>(
            () => new ManifestDocument("4.1.12", "2026-12-05T10:00:00Z", files));

        Assert.Equal(3, exception.Violations.Count);
        Assert.Contains(exception.Violations, v => v.Path == "../evil.txt");
        Assert.Contains(exception.Violations, v => v.Path == "/etc/passwd");
        Assert.Contains(exception.Violations, v => v.Path == @"C:\evil.txt");
    }

    [Fact]
    public void Constructor_rejects_paths_that_collide_on_windows_file_systems()
    {
        var files = new Dictionary<string, ManifestFileInfo>(StringComparer.Ordinal)
        {
            ["mods/Example.jar"] = Info('a'),
            ["mods/example.jar"] = Info('b'),
        };

        var exception = Assert.Throws<UnsafeManifestPathException>(
            () => new ManifestDocument("4.1.12", "2026-12-05T10:00:00Z", files));

        Assert.Single(exception.Violations);
    }

    [Fact]
    public void ManifestFileInfo_rejects_invalid_sha1_and_negative_size()
    {
        Assert.Throws<ManifestFormatException>(() => new ManifestFileInfo("abc", 1));
        Assert.Throws<ManifestFormatException>(
            () => new ManifestFileInfo("0123456789ABCDEF0123456789ABCDEF01234567", 1));
        Assert.Throws<ManifestFormatException>(() => new ManifestFileInfo(new string('a', 40), -1));
    }

    [Fact]
    public void FormatGeneratedAt_uses_utc_with_second_precision()
    {
        Assert.Equal(
            "2026-12-05T10:00:00Z",
            ManifestDocument.FormatGeneratedAt(
                new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.FromHours(8))));
    }

    [Fact]
    public void HasSameContentAs_ignores_generated_at_but_compares_pack_version_and_files()
    {
        var files = new Dictionary<string, ManifestFileInfo>(StringComparer.Ordinal)
        {
            ["mods/a.jar"] = Info('a'),
        };
        var left = new ManifestDocument("1.0.0", "2026-12-05T10:00:00Z", files);
        var right = new ManifestDocument("1.0.0", "2026-12-06T10:00:00Z", files);

        Assert.True(left.HasSameContentAs(right));

        var changedVersion = new ManifestDocument("1.0.1", right.GeneratedAt, files);
        Assert.False(left.HasSameContentAs(changedVersion));

        var changedFiles = new Dictionary<string, ManifestFileInfo>(StringComparer.Ordinal)
        {
            ["mods/a.jar"] = Info('b'),
        };
        var changedContent = new ManifestDocument("1.0.0", right.GeneratedAt, changedFiles);
        Assert.False(left.HasSameContentAs(changedContent));
    }
}
