using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace McPack.Core.Client;

public sealed class PackUpSettings
{
    [JsonPropertyName("manifestUrl")]
    public string ManifestUrl { get; set; } = string.Empty;

    /// <summary>
    /// 目标游戏目录。空值表示使用 PackUp.exe 所在目录。
    /// 相对路径会相对于 PackUp.exe 所在目录解析。
    /// </summary>
    [JsonPropertyName("targetDirectory")]
    public string TargetDirectory { get; set; } = string.Empty;
}

public sealed class PackUpSettingsException : Exception
{
    public PackUpSettingsException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// PackUp 的本地设置文件读写。文件放在 PackUp.exe 同目录，只有 manifest 地址。
/// </summary>
public sealed class PackUpSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public PackUpSettingsStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = Path.GetFullPath(filePath);
    }

    public string FilePath { get; }

    /// <summary>
    /// 文件不存在时返回 null；文件存在但损坏/为空时抛出可读异常。
    /// </summary>
    public PackUpSettings? Load()
    {
        if (!File.Exists(FilePath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(FilePath, Encoding.UTF8);
            var settings = JsonSerializer.Deserialize<PackUpSettings>(json, SerializerOptions);
            if (settings is null)
            {
                throw new PackUpSettingsException("配置文件内容为空或格式不正确。");
            }

            return settings;
        }
        catch (PackUpSettingsException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            throw new PackUpSettingsException(
                $"无法读取配置文件：{exception.Message}",
                exception);
        }
    }

    public void Save(PackUpSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!TryParseManifestUrl(settings.ManifestUrl, out _, out var error))
        {
            throw new PackUpSettingsException(error ?? "manifest 地址不合法。");
        }

        var normalized = new PackUpSettings
        {
            ManifestUrl = settings.ManifestUrl.Trim(),
            TargetDirectory = settings.TargetDirectory?.Trim() ?? string.Empty,
        };

        try
        {
            var json = JsonSerializer.Serialize(normalized, SerializerOptions) + Environment.NewLine;
            AtomicFile.WriteAllBytes(FilePath, Encoding.UTF8.GetBytes(json));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new PackUpSettingsException(
                $"无法保存配置文件：{exception.Message}",
                exception);
        }
    }

    public static bool TryParseManifestUrl(
        string? input,
        out Uri? manifestUri,
        out string? error)
    {
        manifestUri = null;
        error = null;

        var text = input?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "请填写 manifest 地址。";
            return false;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "manifest 地址必须是 http 或 https 绝对地址。";
            return false;
        }

        manifestUri = uri;
        return true;
    }

    /// <summary>
    /// 校验目标目录，并给出适合写入配置文件的稳定写法：
    /// 与 exe 目录相同 -> 空字符串；位于 exe 目录下 -> 相对路径；
    /// 其他位置 -> 绝对路径。显式使用环境变量的输入保持原样。
    /// 这样把 PackUp.exe 和游戏目录一起移动后，配置仍然有效。
    /// </summary>
    public static bool TryNormalizeTargetDirectory(
        string? configuredDirectory,
        string installDirectory,
        out string? storedDirectory,
        out string? resolvedDirectory,
        out string? error)
    {
        storedDirectory = null;

        if (!TryResolveTargetDirectory(
                configuredDirectory,
                installDirectory,
                out resolvedDirectory,
                out error))
        {
            return false;
        }

        var raw = configuredDirectory?.Trim() ?? string.Empty;
        if (raw.Contains('%'))
        {
            storedDirectory = raw;
            return true;
        }

        string installFullPath;
        try
        {
            installFullPath = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(installDirectory));
        }
        catch (Exception exception)
        {
            error = "程序所在目录无效：" + exception.Message;
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(resolvedDirectory, installFullPath, comparison))
        {
            storedDirectory = string.Empty;
            return true;
        }

        var relative = Path.GetRelativePath(installFullPath, resolvedDirectory!);
        var firstSegment = relative.Split(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar)[0];

        if (!Path.IsPathRooted(relative) &&
            !string.Equals(firstSegment, "..", StringComparison.Ordinal))
        {
            storedDirectory = relative;
            return true;
        }

        storedDirectory = resolvedDirectory;
        return true;
    }

    /// <summary>
    /// 解析并校验目标目录。空值表示使用 installDirectory（通常是 exe 所在目录）。
    /// 支持环境变量和相对路径；相对路径基于 exe 所在目录。
    /// </summary>
    public static bool TryResolveTargetDirectory(
        string? configuredDirectory,
        string installDirectory,
        out string? targetDirectory,
        out string? error)
    {
        targetDirectory = null;
        error = null;

        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            error = "程序所在目录无效。";
            return false;
        }

        string installFullPath;
        try
        {
            installFullPath = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(installDirectory));
        }
        catch (Exception exception)
        {
            error = "程序所在目录无效：" + exception.Message;
            return false;
        }

        var configured = configuredDirectory?.Trim();
        string candidate;

        if (string.IsNullOrEmpty(configured))
        {
            candidate = installFullPath;
        }
        else
        {
            try
            {
                var expanded = Environment.ExpandEnvironmentVariables(configured);
                candidate = Path.IsPathRooted(expanded)
                    ? expanded
                    : Path.Combine(installFullPath, expanded);
                candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            }
            catch (Exception exception)
            {
                error = "目标目录路径无效：" + exception.Message;
                return false;
            }
        }

        if (!Directory.Exists(candidate))
        {
            error = $"目标目录不存在：{candidate}";
            return false;
        }

        var pathRoot = Path.GetPathRoot(candidate);
        if (!string.IsNullOrEmpty(pathRoot) &&
            string.Equals(
                candidate,
                Path.TrimEndingDirectorySeparator(pathRoot),
                StringComparison.OrdinalIgnoreCase))
        {
            error = "目标目录不能是磁盘根目录。";
            return false;
        }

        targetDirectory = candidate;
        return true;
    }
}
