using System.Text;
using McPack.Core;
using McPack.Core.Server;

namespace McPack.ReleaseServer;

/// <summary>
/// 首次启动时写入 excludes.txt 的默认排除规则。
///
/// 这些是整合包内随玩家环境变化、不应由 PackUp 覆盖的客户端配置。
/// 发布工具（PackMan）不会出现在这条链路上，所以云端默认清单单独维护。
/// </summary>
public static class DefaultReleaseExcludes
{
    public static IReadOnlyList<string> Patterns { get; } = new[]
    {
        "config/bhmenu/bhmenu-general.properties",
        "config/bhmenu/bhmenu-public_server_list.properties",
        "config/bhmenu/bhmenu-server_creator_banner.properties",
        "config/euphoria_patcher/.data.json",
        "config/fabric/indigo-renderer.properties",
        "config/indium-renderer.properties",
        "config/iris.properties",
        "config/ironchests/defaults.properties",
        "config/jade/usernamecache.json",
        "config/languagereload.json",
        "config/mcda/mcda_enable_armors.json5",
        "config/naturalist-client.properties",
        "config/naturalist-server.properties",
        "config/packetfixer.properties",
        "config/powah.json5",
        "config/progressivevelocity-network.signed.json",
        "config/sodium-fingerprint.json",
        "config/sodium-options.json",
        "config/uwrad.properties",
    };
}

/// <summary>
/// 发布排除规则的持久化存储，文件位于 manager state 目录（不经 Web 公开）。
///
/// 每行一个 fnmatch 模式，作用于相对 latest 的 POSIX 路径；空行和 # 注释行会被忽略。
/// 规则在发布和手动重建 manifest 时生效。
/// </summary>
public sealed class ExcludePatternStore
{
    public const int MaxPatternCount = 2000;
    public const int MaxPatternLength = 512;

    private const string Header =
        "# MCPackUpdater 发布排除规则：每行一个模式，作用于相对 latest 的 POSIX 路径；" +
        "* 可以跨目录，空行和 # 开头的行会被忽略。\n" +
        "# 修改后需要在管理后台点击“重新生成 latest manifest”才会应用到当前版本。";

    private readonly string _filePath;

    public ExcludePatternStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
    }

    public string FilePath => _filePath;

    public async Task<IReadOnlyList<string>> LoadOrCreateAsync(
        IReadOnlyList<string> defaultPatterns,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_filePath))
        {
            var seeded = Normalize(defaultPatterns);
            await SaveAsync(seeded, cancellationToken).ConfigureAwait(false);
            return seeded;
        }

        var lines = await File
            .ReadAllLinesAsync(_filePath, Encoding.UTF8, cancellationToken)
            .ConfigureAwait(false);
        return Normalize(lines);
    }

    public async Task SaveAsync(
        IReadOnlyList<string> patterns,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(patterns);
        var builder = new StringBuilder(Header.Length + normalized.Count * 48);
        builder.Append(Header).Append('\n');
        foreach (var pattern in normalized)
        {
            builder.Append(pattern).Append('\n');
        }

        var bytes = Encoding.UTF8.GetBytes(builder.ToString());
        await AtomicFile.WriteAllBytesAsync(_filePath, bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 清理并校验规则：去空白、把反斜杠转成 /、去掉空行和注释、忽略重复项、限制数量与长度。
    /// </summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string>? patterns)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (patterns is not null)
        {
            foreach (var raw in patterns)
            {
                if (raw is null)
                {
                    continue;
                }

                var pattern = raw.Trim().Replace('\\', '/');
                if (pattern.Length == 0 || pattern[0] == '#')
                {
                    continue;
                }

                if (pattern.Length > MaxPatternLength)
                {
                    throw new ReleaseValidationException(
                        $"排除模式过长（最多 {MaxPatternLength} 个字符）：{pattern[..64]}…");
                }

                if (!seen.Add(pattern))
                {
                    continue;
                }

                result.Add(pattern);
                if (result.Count > MaxPatternCount)
                {
                    throw new ReleaseValidationException(
                        $"排除模式数量超过上限 {MaxPatternCount} 条。");
                }
            }
        }

        try
        {
            _ = new ExcludeMatcher(result);
        }
        catch (ArgumentException exception)
        {
            throw new ReleaseValidationException("排除模式不合法：" + exception.Message);
        }

        return result;
    }
}
