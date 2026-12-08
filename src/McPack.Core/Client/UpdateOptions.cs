namespace McPack.Core.Client;

/// <summary>
/// 客户端固定运行参数。玩家侧不暴露设置界面，由程序集中写死。
/// </summary>
public sealed record UpdateOptions
{
    public required Uri ManifestUri { get; init; }

    /// <summary>
    /// 更新目标根目录，例如 .minecraft\versions\Prominence。
    /// </summary>
    public required string RootDirectory { get; init; }

    /// <summary>
    /// 状态、临时文件、备份所在的工作目录；为空时回退到 RootDirectory。
    /// 玩家客户端固定使用 PackUp.exe 所在目录。
    /// </summary>
    public string WorkingDirectory { get; init; } = string.Empty;

    public string StateFileName { get; init; } = ".mcpack_state.json";

    public string TempDirectoryName { get; init; } = ".mcpack_tmp";

    public string BackupDirectoryName { get; init; } = ".mcpack_backup";

    public int MaxConcurrency { get; init; } = 4;

    public int RetryCount { get; init; } = 3;

    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan ManifestRequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan FileRequestTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public bool BackupRemovedFiles { get; init; } = true;

    public string UserAgent { get; init; } = "PackUp/1.0";
}
