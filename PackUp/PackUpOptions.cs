using System.IO;
using McPack.Core.Client;

namespace PackUp;

/// <summary>
/// PackUp 的固定运行参数。
///
/// manifest 地址和目标游戏目录由玩家通过界面配置，保存在 exe 同目录的
/// <see cref="SettingsFileName"/> 中。目标目录为空时默认使用 exe 所在目录。
/// 状态、临时文件、备份和日志使用 exe 所在的工作目录。
/// </summary>
internal static class PackUpOptions
{
    public const string SettingsFileName = "packup.settings.json";

    public const string StateFileName = ".mcpack_state.json";

    public const string TempDirectoryName = ".mcpack_tmp";

    public const string BackupDirectoryName = ".mcpack_backup";

    public const string LogDirectoryName = ".mcpack_logs";

    public const int MaxConcurrency = 4;

    public const int RetryCount = 3;

    public static string InstallDirectory =>
        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    public static string SettingsFilePath =>
        Path.Combine(InstallDirectory, SettingsFileName);

    public static UpdateOptions CreateUpdateOptions(Uri manifestUri, string targetDirectory)
    {
        ArgumentNullException.ThrowIfNull(manifestUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);

        return new UpdateOptions
        {
            ManifestUri = manifestUri,
            RootDirectory = targetDirectory,
            WorkingDirectory = InstallDirectory,
            StateFileName = StateFileName,
            TempDirectoryName = TempDirectoryName,
            BackupDirectoryName = BackupDirectoryName,
            MaxConcurrency = MaxConcurrency,
            RetryCount = RetryCount,
            BackupRemovedFiles = true,
            UserAgent = "PackUp/1.0",
        };
    }
}
