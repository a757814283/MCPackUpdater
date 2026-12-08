using System.Text;

namespace McPack.Core.Tests;

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Root = Path.Combine(Path.GetTempPath(), "mcpack-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string GetPath(string relativePath)
    {
        return Path.Combine(Root, relativePath);
    }

    public string WriteFile(string relativePath, string content)
    {
        return WriteFile(relativePath, Encoding.UTF8.GetBytes(content));
    }

    public string WriteFile(string relativePath, byte[] content)
    {
        var fullPath = Path.Combine(Root, relativePath);
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllBytes(fullPath, content);
        return fullPath;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
