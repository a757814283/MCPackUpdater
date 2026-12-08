using McPack.Core.Client;

namespace McPack.Core.Tests;

public sealed class PackUpSettingsStoreTests
{
    [Fact]
    public void Load_returns_null_when_file_does_not_exist()
    {
        using var temp = new TempDirectory();
        var store = new PackUpSettingsStore(temp.GetPath("packup.settings.json"));

        Assert.Null(store.Load());
    }

    [Fact]
    public void Save_then_Load_roundtrips_manifest_url()
    {
        using var temp = new TempDirectory();
        var path = temp.GetPath("packup.settings.json");
        var store = new PackUpSettingsStore(path);

        store.Save(new PackUpSettings
        {
            ManifestUrl = "  https://cdn.example.com/mcpack/manifest.json  ",
        });

        var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.Equal("https://cdn.example.com/mcpack/manifest.json", loaded!.ManifestUrl);
        Assert.Contains("\"manifestUrl\"", File.ReadAllText(path));
    }

    [Fact]
    public void Load_wraps_corrupt_json_in_readable_exception()
    {
        using var temp = new TempDirectory();
        var path = temp.WriteFile("packup.settings.json", "{ not json");
        var store = new PackUpSettingsStore(path);

        var exception = Assert.Throws<PackUpSettingsException>(() => store.Load());
        Assert.Contains("无法读取配置文件", exception.Message);
    }

    [Fact]
    public void Save_rejects_invalid_manifest_url()
    {
        using var temp = new TempDirectory();
        var store = new PackUpSettingsStore(temp.GetPath("packup.settings.json"));

        var exception = Assert.Throws<PackUpSettingsException>(() => store.Save(new PackUpSettings
        {
            ManifestUrl = "/relative/manifest.json",
        }));

        Assert.Contains("http 或 https", exception.Message);
        Assert.False(File.Exists(store.FilePath));
    }

    [Theory]
    [InlineData("https://cdn.example.com/mcpack/manifest.json")]
    [InlineData("http://127.0.0.1:48765/manifest.json")]
    public void TryParseManifestUrl_accepts_http_and_https(string url)
    {
        Assert.True(PackUpSettingsStore.TryParseManifestUrl(url, out var uri, out var error), error);
        Assert.NotNull(uri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("manifest.json")]
    [InlineData("/relative/manifest.json")]
    [InlineData("ftp://example.com/manifest.json")]
    [InlineData("file:///C:/manifest.json")]
    public void TryParseManifestUrl_rejects_blank_relative_and_non_http(string url)
    {
        Assert.False(PackUpSettingsStore.TryParseManifestUrl(url, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Save_preserves_relative_target_directory()
    {
        using var temp = new TempDirectory();
        var store = new PackUpSettingsStore(temp.GetPath("packup.settings.json"));
        var relativeTarget = Path.Combine(".minecraft", "versions", "Prominence");

        store.Save(new PackUpSettings
        {
            ManifestUrl = "https://cdn.example.com/mcpack/manifest.json",
            TargetDirectory = relativeTarget,
        });

        var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.Equal(relativeTarget, loaded!.TargetDirectory);
    }

    [Fact]
    public void TryResolveTargetDirectory_resolves_relative_path_against_install_directory()
    {
        using var temp = new TempDirectory();
        var relativeTarget = Path.Combine(".minecraft", "versions", "Prominence");
        var expected = Path.Combine(temp.Root, relativeTarget);
        Directory.CreateDirectory(expected);

        Assert.True(
            PackUpSettingsStore.TryResolveTargetDirectory(
                relativeTarget,
                temp.Root,
                out var resolved,
                out var error),
            error);

        Assert.Equal(Path.TrimEndingDirectorySeparator(expected), resolved);
    }

    [Fact]
    public void TryNormalizeTargetDirectory_stores_path_under_install_as_relative()
    {
        using var temp = new TempDirectory();
        var relativeTarget = Path.Combine(".minecraft", "versions", "Prominence");
        var fullTarget = Path.Combine(temp.Root, relativeTarget);
        Directory.CreateDirectory(fullTarget);

        Assert.True(
            PackUpSettingsStore.TryNormalizeTargetDirectory(
                fullTarget,
                temp.Root,
                out var stored,
                out var resolved,
                out var error),
            error);

        Assert.Equal(relativeTarget, stored);
        Assert.Equal(Path.TrimEndingDirectorySeparator(fullTarget), resolved);
    }

    [Fact]
    public void TryNormalizeTargetDirectory_stores_empty_for_install_directory()
    {
        using var temp = new TempDirectory();

        Assert.True(
            PackUpSettingsStore.TryNormalizeTargetDirectory(
                temp.Root,
                temp.Root,
                out var stored,
                out var resolved,
                out var error),
            error);

        Assert.Equal(string.Empty, stored);
        Assert.Equal(Path.TrimEndingDirectorySeparator(temp.Root), resolved);
    }

    [Fact]
    public void TryNormalizeTargetDirectory_keeps_absolute_path_outside_install_directory()
    {
        using var install = new TempDirectory();
        using var other = new TempDirectory();

        Assert.True(
            PackUpSettingsStore.TryNormalizeTargetDirectory(
                other.Root,
                install.Root,
                out var stored,
                out _,
                out var error),
            error);

        Assert.Equal(Path.TrimEndingDirectorySeparator(other.Root), stored);
    }

    [Fact]
    public void TryNormalizeTargetDirectory_turns_escaping_relative_path_into_absolute()
    {
        using var parent = new TempDirectory();
        var install = Path.Combine(parent.Root, "game");
        var shared = Path.Combine(parent.Root, "shared");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(shared);

        Assert.True(
            PackUpSettingsStore.TryNormalizeTargetDirectory(
                Path.Combine("..", "shared"),
                install,
                out var stored,
                out _,
                out var error),
            error);

        Assert.Equal(Path.TrimEndingDirectorySeparator(shared), stored);
    }

    [Fact]
    public void TryNormalizeTargetDirectory_preserves_environment_variable_input()
    {
        using var install = new TempDirectory();

        Assert.True(
            PackUpSettingsStore.TryNormalizeTargetDirectory(
                "%TEMP%",
                install.Root,
                out var stored,
                out _,
                out var error),
            error);

        Assert.Equal("%TEMP%", stored);
    }

    [Fact]
    public void TryNormalizeTargetDirectory_rejects_missing_directory()
    {
        using var install = new TempDirectory();

        Assert.False(
            PackUpSettingsStore.TryNormalizeTargetDirectory(
                Path.Combine("missing", "Prominence"),
                install.Root,
                out _,
                out _,
                out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
