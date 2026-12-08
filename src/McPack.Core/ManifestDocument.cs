using System.Collections.ObjectModel;
using System.Globalization;

namespace McPack.Core;

/// <summary>
/// 一份已经过结构校验的 manifest。
/// </summary>
public sealed class ManifestDocument
{
    public const int SupportedVersion = 1;

    public ManifestDocument(
        string packVersion,
        string generatedAt,
        IReadOnlyDictionary<string, ManifestFileInfo> files)
        : this(SupportedVersion, packVersion, generatedAt, files)
    {
    }

    public ManifestDocument(
        int manifestVersion,
        string packVersion,
        string generatedAt,
        IReadOnlyDictionary<string, ManifestFileInfo> files)
    {
        if (manifestVersion != SupportedVersion)
        {
            throw new ManifestFormatException(
                $"不支持的 manifestVersion：{manifestVersion}（仅支持 {SupportedVersion}）");
        }

        if (string.IsNullOrWhiteSpace(packVersion))
        {
            throw new ManifestFormatException("packVersion 不能为空");
        }

        if (string.IsNullOrWhiteSpace(generatedAt))
        {
            throw new ManifestFormatException("generatedAt 不能为空");
        }

        ArgumentNullException.ThrowIfNull(files);

        var violations = new List<ManifestPathViolation>();
        var sortedFiles = new SortedDictionary<string, ManifestFileInfo>(StringComparer.Ordinal);
        var seenPaths = new Dictionary<string, string>(PathUtilities.Comparer);

        foreach (var (path, file) in files)
        {
            if (file is null)
            {
                throw new ManifestFormatException($"文件 \"{path}\" 缺少 sha1/size 信息");
            }

            if (!ManifestPath.TryValidate(path, out var reason))
            {
                violations.Add(new ManifestPathViolation(path, reason ?? "路径不合法"));
                continue;
            }

            if (seenPaths.TryGetValue(path, out var existingPath))
            {
                // Windows 文件系统不区分大小写，两个仅大小写不同的清单路径会落到同一个文件。
                violations.Add(new ManifestPathViolation(
                    path,
                    $"与 \"{existingPath}\" 在 Windows 路径规则下冲突"));
                continue;
            }

            seenPaths[path] = path;
            sortedFiles.Add(path, file);
        }

        if (violations.Count > 0)
        {
            throw new UnsafeManifestPathException(violations);
        }

        ManifestVersion = manifestVersion;
        PackVersion = packVersion;
        GeneratedAt = generatedAt;
        Files = new ReadOnlyDictionary<string, ManifestFileInfo>(sortedFiles);
    }

    public int ManifestVersion { get; }

    public string PackVersion { get; }

    public string GeneratedAt { get; }

    /// <summary>
    /// 按路径 ordinal 排序的只读文件表，保证重复生成同一内容时序列化顺序稳定。
    /// </summary>
    public IReadOnlyDictionary<string, ManifestFileInfo> Files { get; }

    public static string FormatGeneratedAt(DateTimeOffset timestamp)
    {
        return timestamp
            .ToUniversalTime()
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    public static string UtcNowGeneratedAt()
    {
        return FormatGeneratedAt(DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// 比较发布内容本身，忽略 generatedAt。用于在内容未变化时复用旧时间戳。
    /// </summary>
    public bool HasSameContentAs(ManifestDocument other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (ManifestVersion != other.ManifestVersion ||
            !string.Equals(PackVersion, other.PackVersion, StringComparison.Ordinal) ||
            Files.Count != other.Files.Count)
        {
            return false;
        }

        foreach (var (path, file) in Files)
        {
            if (!other.Files.TryGetValue(path, out var otherFile) || file != otherFile)
            {
                return false;
            }
        }

        return true;
    }
}
