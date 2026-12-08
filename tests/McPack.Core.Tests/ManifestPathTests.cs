namespace McPack.Core.Tests;

public sealed class ManifestPathTests
{
    [Theory]
    [InlineData("mods/example.jar")]
    [InlineData("config/foo.toml")]
    [InlineData("a/b/c/d.txt")]
    [InlineData("中文/模组.jar")]
    [InlineData(".hidden/file")]
    [InlineData("a..b/c")]
    [InlineData("foo bar/baz.qux")]
    [InlineData("dir/consolex.txt")]
    [InlineData("dir/com10.txt")]
    [InlineData("resourcepacks/my pack.zip")]
    public void Valid_paths_are_accepted(string path)
    {
        Assert.True(ManifestPath.TryValidate(path, out var reason), reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/etc/passwd")]
    [InlineData("/")]
    [InlineData("C:/evil.txt")]
    [InlineData(@"C:\evil.txt")]
    [InlineData("C:evil.txt")]
    [InlineData(@"\\server\share\evil.txt")]
    [InlineData(@"mods\foo.jar")]
    [InlineData("mods//foo.jar")]
    [InlineData("mods/")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../evil.txt")]
    [InlineData("a/../b")]
    [InlineData("a/..")]
    [InlineData("a/./b")]
    [InlineData("./a")]
    [InlineData("mods/foo.")]
    [InlineData("mods/foo ")]
    [InlineData("mods/foo?.jar")]
    [InlineData("mods/foo|bar.jar")]
    [InlineData("mods/CON.jar")]
    [InlineData("mods/nul")]
    [InlineData("mods/COM1")]
    [InlineData("mods/aux.txt")]
    [InlineData("mods/a\u0000b")]
    [InlineData("mods/a\nb")]
    public void Invalid_paths_are_rejected_with_a_reason(string path)
    {
        Assert.False(ManifestPath.TryValidate(path, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));

        var exception = Assert.Throws<UnsafeManifestPathException>(() => ManifestPath.Validate(path));
        var violation = Assert.Single(exception.Violations);
        Assert.Equal(path, violation.Path);
    }

    [Fact]
    public void Null_path_is_rejected()
    {
        Assert.False(ManifestPath.TryValidate(null, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void ValidateAll_reports_every_invalid_path()
    {
        string?[] paths = ["../evil.txt", "mods/ok.jar", "/etc/passwd", null];

        var violations = ManifestPath.ValidateAll(paths);

        Assert.Equal(3, violations.Count);
        Assert.Contains(violations, v => v.Path == "../evil.txt");
        Assert.Contains(violations, v => v.Path == "/etc/passwd");
        Assert.Contains(violations, v => v.Path == string.Empty);
    }

    [Fact]
    public void ToPosixRelative_converts_windows_separators()
    {
        Assert.Equal("mods/sub/example.jar", ManifestPath.ToPosixRelative(@"mods\sub\example.jar"));
    }

    [Fact]
    public void ToPosixRelative_rejects_rooted_or_blank_paths()
    {
        Assert.Throws<ArgumentException>(() => ManifestPath.ToPosixRelative(@"C:\evil.txt"));
        Assert.Throws<ArgumentException>(() => ManifestPath.ToPosixRelative(" "));
    }

    [Fact]
    public void ResolveUnderRoot_returns_target_inside_root()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcpack-root-" + Guid.NewGuid().ToString("N"));

        var resolved = ManifestPath.ResolveUnderRoot(root, "mods/example.jar");

        Assert.Equal(
            Path.Combine(Path.GetFullPath(root), "mods", "example.jar"),
            resolved);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/evil.txt")]
    public void ResolveUnderRoot_rejects_unsafe_paths(string path)
    {
        Assert.Throws<UnsafeManifestPathException>(
            () => ManifestPath.ResolveUnderRoot(Path.GetTempPath(), path));
    }
}
