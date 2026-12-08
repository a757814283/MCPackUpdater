using System.Globalization;
using System.IO;

namespace McPack.ReleaseServer;

public sealed class ReleaseServerOptions
{
    public required string OverridesRoot { get; init; }

    public required string StateRoot { get; init; }

    public required string PublicPrefix { get; init; }

    public required string AdminUsername { get; init; }

    public required string AdminPassword { get; init; }

    public long MaxUploadBytes { get; init; } = 8L * 1024 * 1024 * 1024;

    public long MaxExtractedBytes { get; init; } = 16L * 1024 * 1024 * 1024;

    public int MaxFileCount { get; init; } = 100_000;

    public int HashConcurrency { get; init; } = 4;

    public string InitialVersion { get; init; } = "initial";

    public static ReleaseServerOptions FromEnvironment()
    {
        var overridesRoot = Get("MCPACK_OVERRIDES_ROOT", "/data/overrides");
        var stateRoot = Get("MCPACK_STATE_ROOT", "/data/state");
        var publicPrefix = NormalizePrefix(Get("MCPACK_PUBLIC_PREFIX", "/overrides"));

        var adminUsername = Get("MCPACK_ADMIN_USERNAME", "admin");
        var adminPassword = Get("MCPACK_ADMIN_PASSWORD", string.Empty);
        if (string.IsNullOrWhiteSpace(adminPassword))
        {
            throw new InvalidOperationException(
                "MCPACK_ADMIN_PASSWORD 未配置。请通过 .env 或环境变量设置管理后台密码。");
        }

        if (adminUsername.Contains(':', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("MCPACK_ADMIN_USERNAME 不能包含冒号。");
        }

        var maxUpload = ParsePositiveLong("MCPACK_MAX_UPLOAD_BYTES", 8L * 1024 * 1024 * 1024);
        var maxExtracted = ParsePositiveLong("MCPACK_MAX_EXTRACTED_BYTES", 16L * 1024 * 1024 * 1024);
        var maxFiles = ParsePositiveInt("MCPACK_MAX_FILES", 100_000);
        var hashConcurrency = ParsePositiveInt("MCPACK_HASH_CONCURRENCY", 4);
        if (hashConcurrency > 32)
        {
            hashConcurrency = 32;
        }

        var options = new ReleaseServerOptions
        {
            OverridesRoot = Path.GetFullPath(overridesRoot),
            StateRoot = Path.GetFullPath(stateRoot),
            PublicPrefix = publicPrefix,
            AdminUsername = adminUsername,
            AdminPassword = adminPassword,
            MaxUploadBytes = maxUpload,
            MaxExtractedBytes = maxExtracted,
            MaxFileCount = maxFiles,
            HashConcurrency = hashConcurrency,
            InitialVersion = Get("MCPACK_INITIAL_VERSION", "initial"),
        };

        EnsureStateIsNotInsideOverrides(options.OverridesRoot, options.StateRoot);
        return options;
    }

    private static string Get(string name, string defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();
    }

    private static string NormalizePrefix(string prefix)
    {
        if (!prefix.StartsWith('/'))
        {
            prefix = "/" + prefix;
        }

        prefix = prefix.TrimEnd('/');
        if (prefix.Length == 0 || prefix.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("MCPACK_PUBLIC_PREFIX 不合法。");
        }

        return prefix;
    }

    private static long ParsePositiveLong(string name, long defaultValue)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
            value <= 0)
        {
            throw new InvalidOperationException($"{name} 必须是正整数。");
        }

        return value;
    }

    private static int ParsePositiveInt(string name, int defaultValue)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
            value <= 0)
        {
            throw new InvalidOperationException($"{name} 必须是正整数。");
        }

        return value;
    }

    private static void EnsureStateIsNotInsideOverrides(string overridesRoot, string stateRoot)
    {
        var overrides = Path.TrimEndingDirectorySeparator(overridesRoot);
        var state = Path.TrimEndingDirectorySeparator(stateRoot);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(overrides, state, comparison) ||
            state.StartsWith(overrides + Path.DirectorySeparatorChar, comparison))
        {
            throw new InvalidOperationException(
                "MCPACK_STATE_ROOT 不能位于 MCPACK_OVERRIDES_ROOT 内，否则状态/变更记录会被公开访问。");
        }
    }
}
