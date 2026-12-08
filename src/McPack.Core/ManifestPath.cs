namespace McPack.Core;

/// <summary>
/// 一个不合法的 manifest 路径及原因。
/// </summary>
public sealed record ManifestPathViolation(string Path, string Reason);

/// <summary>
/// manifest 中存在不合法路径。客户端应整体中止更新，并展示所有违规路径。
/// </summary>
public sealed class UnsafeManifestPathException : ManifestException
{
    public UnsafeManifestPathException(IReadOnlyList<ManifestPathViolation> violations)
        : base(BuildMessage(violations))
    {
        ArgumentNullException.ThrowIfNull(violations);
        if (violations.Count == 0)
        {
            throw new ArgumentException("至少需要一个路径违规项。", nameof(violations));
        }

        Violations = violations.ToArray();
    }

    public UnsafeManifestPathException(string path, string reason)
        : this(new[] { new ManifestPathViolation(path, reason) })
    {
    }

    public IReadOnlyList<ManifestPathViolation> Violations { get; }

    private static string BuildMessage(IReadOnlyList<ManifestPathViolation>? violations)
    {
        if (violations is null || violations.Count == 0)
        {
            return "manifest 中存在不合法路径。";
        }

        var detail = string.Join(
            "；",
            violations.Select(v => $"\"{v.Path}\"（{v.Reason}）"));
        return $"manifest 中存在不合法路径：{detail}";
    }
}

/// <summary>
/// manifest 路径的合法性检查。
///
/// 这里只检查“路径形式是否可能把写入带到目标目录之外、或映射到非预期文件”，
/// 不是目录白名单/黑名单：客户端不会限制 mods、config 等任何具体业务目录。
/// </summary>
public static class ManifestPath
{
    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// 校验 manifest 中的相对 POSIX 路径。
    ///
    /// 规则：
    /// - 必须非空、使用 /、不能以 / 开头或结尾；
    /// - 不允许空路径段、.、..；
    /// - 不允许反斜杠、控制字符和 Windows 非法文件名字符；
    /// - 拒绝 Windows 会把不同名字归一成同一文件的形式（尾随点/空格、保留设备名）。
    /// 最后一条不是业务限制，而是避免恶意或失误的清单覆盖另一个已受管文件。
    /// </summary>
    public static bool TryValidate(string? path, out string? reason)
    {
        reason = null;

        if (string.IsNullOrEmpty(path))
        {
            reason = "路径为空";
            return false;
        }

        if (path.Any(char.IsControl))
        {
            reason = "包含控制字符";
            return false;
        }

        if (path.Contains('\\'))
        {
            reason = "必须使用 / 作为分隔符，不能包含反斜杠";
            return false;
        }

        if (path[0] == '/')
        {
            reason = "必须是相对路径，不能以 / 开头";
            return false;
        }

        if (path[^1] == '/')
        {
            reason = "不能以 / 结尾";
            return false;
        }

        foreach (var character in path)
        {
            if (character == '/')
            {
                continue;
            }

            if (character is '<' or '>' or ':' or '"' or '|' or '?' or '*')
            {
                reason = $"包含 Windows 非法文件名字符 '{character}'";
                return false;
            }
        }

        var segments = path.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                reason = "包含空路径段";
                return false;
            }

            if (segment is "." or "..")
            {
                reason = "不能包含 . 或 .. 路径段";
                return false;
            }

            // Windows 会静默去掉文件名末尾的点和空格，导致两个不同的清单路径映射到同一个文件。
            if (segment[^1] is ' ' or '.')
            {
                reason = "路径段不能以空格或点结尾";
                return false;
            }

            // CON、NUL、COM1 等即使带扩展名也会被 Windows 当作设备名。
            var dotIndex = segment.IndexOf('.');
            var deviceStem = dotIndex >= 0 ? segment[..dotIndex] : segment;
            if (ReservedWindowsDeviceNames.Contains(deviceStem))
            {
                reason = $"使用了 Windows 保留设备名 '{deviceStem}'";
                return false;
            }
        }

        return true;
    }

    public static void Validate(string? path)
    {
        if (!TryValidate(path, out var reason))
        {
            throw new UnsafeManifestPathException(path ?? string.Empty, reason ?? "路径不合法");
        }
    }

    /// <summary>
    /// 批量校验，返回所有违规项而不是遇到第一个就停止，便于客户端一次性报告。
    /// </summary>
    public static IReadOnlyList<ManifestPathViolation> ValidateAll(IEnumerable<string?> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var violations = new List<ManifestPathViolation>();
        foreach (var path in paths)
        {
            if (!TryValidate(path, out var reason))
            {
                violations.Add(new ManifestPathViolation(path ?? string.Empty, reason ?? "路径不合法"));
            }
        }

        return violations;
    }

    /// <summary>
    /// 把合法的 manifest 路径落到指定的根目录下。
    ///
    /// 校验之外再做一次词法包含检查，是防路径遍历的纵深防御；这里不解析符号链接/目录联接。
    /// </summary>
    public static string ResolveUnderRoot(string rootDirectory, string manifestPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        Validate(manifestPath);

        var fullRoot = Path.GetFullPath(rootDirectory);
        var nativeRelativePath = manifestPath.Replace('/', Path.DirectorySeparatorChar);
        var fullTarget = Path.GetFullPath(Path.Combine(fullRoot, nativeRelativePath));

        var relativeToRoot = Path.GetRelativePath(fullRoot, fullTarget);
        var escapesRoot =
            Path.IsPathRooted(relativeToRoot) ||
            string.Equals(relativeToRoot, "..", StringComparison.Ordinal) ||
            relativeToRoot.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);

        if (escapesRoot)
        {
            throw new UnsafeManifestPathException(manifestPath, "解析后位于目标目录之外");
        }

        return fullTarget;
    }

    /// <summary>
    /// 把 Windows 文件系统上的相对路径转换成 manifest 使用的 / 分隔形式。
    /// 此方法只做分隔符转换，调用方必须随后调用 <see cref="Validate"/>。
    /// </summary>
    public static string ToPosixRelative(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException("manifest 路径必须是相对路径。", nameof(relativePath));
        }

        return relativePath.Replace('\\', '/');
    }
}
