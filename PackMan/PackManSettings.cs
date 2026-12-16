using System.IO;
using System.Text;
using System.Text.Json;
using McPack.Core;
using McPack.Core.Server;

namespace PackMan;

internal sealed class PackManSettings
{
    private static readonly string SettingsDirectory =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MCPackUpdater");

    public string SourceDirectory { get; set; } = string.Empty;

    public string PackVersion { get; set; } = "1.0.0";

    public string OutputManifestPath { get; set; } = string.Empty;

    public string OldDirectory { get; set; } = string.Empty;

    public string DiffOutputPath { get; set; } = string.Empty;

    public string ServerUrl { get; set; } = string.Empty;

    public string AdminUsername { get; set; } = string.Empty;

    public bool ServerMode { get; set; }

    public string ExcludePatterns { get; set; } = DefaultExcludeText;

    public static string DefaultExcludeText =>
        string.Join(Environment.NewLine, DefaultExcludes.Patterns);

    public static PackManSettings Load()
    {
        var path = Path.Combine(SettingsDirectory, "settings.json");
        try
        {
            if (!File.Exists(path))
            {
                return new PackManSettings();
            }

            var loaded = JsonSerializer.Deserialize<PackManSettings>(File.ReadAllText(path, Encoding.UTF8));
            if (loaded is null)
            {
                return new PackManSettings();
            }

            if (string.IsNullOrWhiteSpace(loaded.ExcludePatterns))
            {
                loaded.ExcludePatterns = DefaultExcludeText;
            }

            return loaded;
        }
        catch
        {
            return new PackManSettings();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(SettingsDirectory);
        var json = JsonSerializer.Serialize(
            this,
            new JsonSerializerOptions { WriteIndented = true });
        AtomicFile.WriteAllBytes(
            Path.Combine(SettingsDirectory, "settings.json"),
            Encoding.UTF8.GetBytes(json));
    }
}
