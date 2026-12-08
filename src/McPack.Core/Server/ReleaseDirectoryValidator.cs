namespace McPack.Core.Server;

/// <summary>
/// 发布目录本身的防误配检查。它不决定哪些文件要分发，只拦住最危险的“整盘/整个用户目录”配置。
/// </summary>
public static class ReleaseDirectoryValidator
{
    public static string Validate(string sourceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);

        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"发布目录路径无效：{sourceDirectory}", nameof(sourceDirectory), exception);
        }

        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"发布目录不存在：{fullPath}");
        }

        var pathRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(pathRoot) || PathUtilities.AreEqual(fullPath, Path.TrimEndingDirectorySeparator(pathRoot)))
        {
            throw new InvalidOperationException("发布目录不能是磁盘根目录。");
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var profileFullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(userProfile));
            if (PathUtilities.AreEqual(fullPath, profileFullPath))
            {
                throw new InvalidOperationException("发布目录不能直接是当前用户的主目录。");
            }
        }

        return fullPath;
    }

    /// <summary>
    /// 只用于 UI 的明显误配提示。真正的约束仍然是“source_dir 必须是专门准备的发布目录”。
    /// </summary>
    public static bool LooksLikeGameDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        catch
        {
            return false;
        }

        if (!Directory.Exists(fullPath))
        {
            return false;
        }

        if (string.Equals(Path.GetFileName(fullPath), ".minecraft", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var markerCount = 0;
        foreach (var marker in new[] { "versions", "libraries", "assets", "runtime" })
        {
            if (Directory.Exists(Path.Combine(fullPath, marker)))
            {
                markerCount++;
            }
        }

        return markerCount >= 2;
    }
}
