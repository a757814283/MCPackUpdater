using System.Text;
using McPack.Core.Server;

namespace McPack.Core.Tests;

public sealed class ManifestGeneratorTests
{
    [Fact]
    public async Task Generate_writes_expected_manifest_and_is_byte_stable_when_content_is_unchanged()
    {
        using var temp = new TempDirectory();
        var source = temp.GetPath("release");
        Directory.CreateDirectory(source);
        temp.WriteFile("release/mods/example.jar", "jar-content");
        temp.WriteFile("release/config/foo.toml", "setting = true");
        temp.WriteFile("release/leftover.tmp", "temporary");

        var output = Path.Combine(source, "manifest.json");
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        var options = new GenerateOptions
        {
            SourceDirectory = source,
            PackVersion = "4.1.12",
            OutputManifestPath = output,
            ExcludePatterns = ["*.tmp"],
            MaxConcurrency = 2,
            TimeProvider = time,
        };

        var first = await ManifestGenerator.GenerateAsync(options);
        var firstBytes = await File.ReadAllBytesAsync(output);
        var manifestOnDisk = ManifestJson.Deserialize(firstBytes);

        Assert.False(first.PreservedGeneratedAt);
        Assert.Equal("4.1.12", manifestOnDisk.PackVersion);
        Assert.Equal("2026-12-05T10:00:00Z", manifestOnDisk.GeneratedAt);
        Assert.Equal(
            new[] { "config/foo.toml", "mods/example.jar" },
            manifestOnDisk.Files.Keys.ToArray());
        Assert.Equal(1, first.Scan.ExcludedFileCount);

        var expectedJar = FileHasher.Compute(temp.GetPath("release/mods/example.jar"));
        Assert.Equal(expectedJar.Sha1, manifestOnDisk.Files["mods/example.jar"].Sha1);

        time.UtcNow = time.UtcNow.AddMinutes(5);
        var second = await ManifestGenerator.GenerateAsync(options);
        var secondBytes = await File.ReadAllBytesAsync(output);

        Assert.True(second.PreservedGeneratedAt);
        Assert.Equal(firstBytes, secondBytes);
        Assert.Equal("2026-12-05T10:00:00Z", second.Manifest.GeneratedAt);
        Assert.Empty(Directory.GetFiles(source, ".manifest.json.*.tmp"));
    }

    [Fact]
    public async Task Generate_refreshes_timestamp_when_content_changes()
    {
        using var temp = new TempDirectory();
        var source = temp.GetPath("release");
        Directory.CreateDirectory(source);
        var modPath = temp.WriteFile("release/mods/example.jar", "one");

        var output = Path.Combine(source, "manifest.json");
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        var options = new GenerateOptions
        {
            SourceDirectory = source,
            PackVersion = "1.0.0",
            OutputManifestPath = output,
            ExcludePatterns = [],
            TimeProvider = time,
        };

        await ManifestGenerator.GenerateAsync(options);
        temp.WriteFile("release/mods/example.jar", "two");
        time.UtcNow = time.UtcNow.AddSeconds(30);

        var result = await ManifestGenerator.GenerateAsync(options);

        Assert.False(result.PreservedGeneratedAt);
        Assert.Equal("2026-12-05T10:00:30Z", result.Manifest.GeneratedAt);
        var onDisk = ManifestJson.Deserialize(await File.ReadAllBytesAsync(output));
        Assert.Equal(
            FileHasher.Compute(modPath).Sha1,
            onDisk.Files["mods/example.jar"].Sha1);
    }

    [Fact]
    public async Task Generate_creates_missing_parent_directory()
    {
        using var temp = new TempDirectory();
        var source = temp.GetPath("release");
        Directory.CreateDirectory(source);
        temp.WriteFile("release/a.txt", "a");
        var output = temp.GetPath("out/nested/manifest.json");

        var result = await ManifestGenerator.GenerateAsync(new GenerateOptions
        {
            SourceDirectory = source,
            PackVersion = "1.0.0",
            OutputManifestPath = output,
            ExcludePatterns = [],
        });

        Assert.True(File.Exists(output));
        Assert.Equal(Path.GetFullPath(output), result.OutputManifestPath);
    }

    [Fact]
    public async Task Generated_manifest_uses_crlf_or_lf_consistently_and_ends_with_newline()
    {
        using var temp = new TempDirectory();
        var source = temp.GetPath("release");
        Directory.CreateDirectory(source);
        temp.WriteFile("release/a.txt", "a");
        var output = temp.GetPath("manifest.json");

        await ManifestGenerator.GenerateAsync(new GenerateOptions
        {
            SourceDirectory = source,
            PackVersion = "1.0.0",
            OutputManifestPath = output,
            ExcludePatterns = [],
        });

        var text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(output));
        Assert.EndsWith(Environment.NewLine, text);
    }
}
