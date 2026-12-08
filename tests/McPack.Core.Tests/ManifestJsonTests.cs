using System.Text;
using System.Text.Json;

namespace McPack.Core.Tests;

public sealed class ManifestJsonTests
{
    private const string Sha1A = "0123456789abcdef0123456789abcdef01234567";
    private const string Sha1B = "0123456789abcdef0123456789abcdef01234568";

    private static ManifestDocument CreateSample()
    {
        var files = new Dictionary<string, ManifestFileInfo>(StringComparer.Ordinal)
        {
            ["mods/example.jar"] = new(Sha1A, 12345),
            ["config/foo.toml"] = new(Sha1B, 678),
            ["资源包/中文.zip"] = new(new string('c', 40), 0),
        };

        return new ManifestDocument("4.1.12", "2026-12-05T10:00:00Z", files);
    }

    [Fact]
    public void Serialize_writes_stable_sorted_json_and_roundtrips()
    {
        var first = CreateSample();
        var reversedFiles = first.Files
            .OrderByDescending(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var second = new ManifestDocument(first.PackVersion, first.GeneratedAt, reversedFiles);

        var firstBytes = ManifestJson.Serialize(first);
        var secondBytes = ManifestJson.Serialize(second);
        Assert.Equal(firstBytes, secondBytes);

        var text = Encoding.UTF8.GetString(firstBytes);
        Assert.EndsWith(Environment.NewLine, text);
        Assert.Contains("资源包/中文.zip", text);

        using var json = JsonDocument.Parse(firstBytes);
        var root = json.RootElement;

        Assert.Equal(
            new[] { "manifestVersion", "packVersion", "generatedAt", "files" },
            root.EnumerateObject().Select(property => property.Name).ToArray());

        var fileProperties = root.GetProperty("files").EnumerateObject().ToArray();
        Assert.Equal(
            new[] { "config/foo.toml", "mods/example.jar", "资源包/中文.zip" },
            fileProperties.Select(property => property.Name).ToArray());
        Assert.Equal(
            new[] { "sha1", "size" },
            fileProperties[0].Value.EnumerateObject().Select(property => property.Name).ToArray());

        var roundTrip = ManifestJson.Deserialize(firstBytes);
        Assert.Equal(first.ManifestVersion, roundTrip.ManifestVersion);
        Assert.Equal(first.PackVersion, roundTrip.PackVersion);
        Assert.Equal(first.GeneratedAt, roundTrip.GeneratedAt);
        Assert.Equal(first.Files.Keys.ToArray(), roundTrip.Files.Keys.ToArray());
        foreach (var (path, file) in first.Files)
        {
            Assert.Equal(file, roundTrip.Files[path]);
        }
    }

    [Fact]
    public void Deserialize_accepts_valid_manifest_and_unknown_fields()
    {
        const string json = """
            {
              "manifestVersion": 1,
              "packVersion": "4.1.12",
              "generatedAt": "2026-12-05T10:00:00Z",
              "files": {
                "mods/demo.jar": {
                  "sha1": "0123456789abcdef0123456789abcdef01234567",
                  "size": 42,
                  "futureField": true
                }
              },
              "unknownTopLevel": 1
            }
            """;

        var manifest = ManifestJson.Deserialize(json);

        Assert.Equal("4.1.12", manifest.PackVersion);
        Assert.Equal(42, manifest.Files["mods/demo.jar"].Size);
    }

    [Fact]
    public void Deserialize_accepts_utf8_bom()
    {
        const string json = """
            {
              "manifestVersion": 1,
              "packVersion": "4.1.12",
              "generatedAt": "2026-12-05T10:00:00Z",
              "files": {}
            }
            """;

        var bytes = Encoding.UTF8.GetPreamble()
            .Concat(Encoding.UTF8.GetBytes(json))
            .ToArray();

        var manifest = ManifestJson.Deserialize(bytes);

        Assert.Equal("4.1.12", manifest.PackVersion);
        Assert.Empty(manifest.Files);
    }

    [Fact]
    public void Deserialize_rejects_all_unsafe_paths_in_one_report()
    {
        var json = $$"""
            {
              "manifestVersion": 1,
              "packVersion": "4.1.12",
              "generatedAt": "2026-12-05T10:00:00Z",
              "files": {
                "../evil.txt": { "sha1": "{{Sha1A}}", "size": 1 },
                "/etc/passwd": { "sha1": "{{Sha1A}}", "size": 1 },
                "C:\\evil.txt": { "sha1": "{{Sha1A}}", "size": 1 }
              }
            }
            """;

        var exception = Assert.Throws<UnsafeManifestPathException>(
            () => ManifestJson.Deserialize(json));

        Assert.Equal(3, exception.Violations.Count);
        Assert.Contains(exception.Violations, violation => violation.Path == "../evil.txt");
        Assert.Contains(exception.Violations, violation => violation.Path == "/etc/passwd");
        Assert.Contains(exception.Violations, violation => violation.Path == @"C:\evil.txt");
    }

    [Theory]
    [InlineData("""{"manifestVersion":1,"packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z"}""")]
    [InlineData("""{"manifestVersion":1,"generatedAt":"2026-12-05T10:00:00Z","files":{}}""")]
    [InlineData("""{"manifestVersion":1,"packVersion":"4.1.12","files":{}}""")]
    [InlineData("""{"packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z","files":{}}""")]
    public void Deserialize_rejects_missing_required_fields(string json)
    {
        Assert.Throws<ManifestFormatException>(() => ManifestJson.Deserialize(json));
    }

    [Theory]
    [InlineData("""{"manifestVersion":2,"packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z","files":{}}""")]
    [InlineData("""{"manifestVersion":"1","packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z","files":{}}""")]
    [InlineData("""{"manifestVersion":1,"packVersion":1,"generatedAt":"2026-12-05T10:00:00Z","files":{}}""")]
    [InlineData("""{"manifestVersion":1,"packVersion":"4.1.12","generatedAt":1,"files":{}}""")]
    [InlineData("""{"manifestVersion":1,"packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z","files":[]}""")]
    [InlineData("""{"manifestVersion":1,"packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z","files":{"mods/a.jar":1}}""")]
    [InlineData("""{"manifestVersion":1,"packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z","files":{"mods/a.jar":{"sha1":"0123456789ABCDEF0123456789ABCDEF01234567","size":1}}}""")]
    [InlineData("""{"manifestVersion":1,"packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z","files":{"mods/a.jar":{"sha1":"0123456789abcdef0123456789abcdef01234567","size":-1}}}""")]
    [InlineData("""{"manifestVersion":1,"packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z","files":{"mods/a.jar":{"sha1":"0123456789abcdef0123456789abcdef01234567","size":1.5}}}""")]
    [InlineData("""{"manifestVersion":1,"packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z","files":{"mods/a.jar":{"sha1":"0123456789abcdef0123456789abcdef01234567"}}}""")]
    [InlineData("""{"manifestVersion":1,"packVersion":"4.1.12","generatedAt":"2026-12-05T10:00:00Z","files":{"mods/a.jar":{"size":1}}}""")]
    [InlineData("{ not valid json")]
    public void Deserialize_rejects_invalid_structure_or_values(string json)
    {
        Assert.Throws<ManifestFormatException>(() => ManifestJson.Deserialize(json));
    }

    [Fact]
    public void Deserialize_rejects_duplicate_file_paths()
    {
        var json = $$"""
            {
              "manifestVersion": 1,
              "packVersion": "4.1.12",
              "generatedAt": "2026-12-05T10:00:00Z",
              "files": {
                "mods/a.jar": { "sha1": "{{Sha1A}}", "size": 1 },
                "mods/a.jar": { "sha1": "{{Sha1B}}", "size": 2 }
              }
            }
            """;

        Assert.Throws<ManifestFormatException>(() => ManifestJson.Deserialize(json));
    }
}
