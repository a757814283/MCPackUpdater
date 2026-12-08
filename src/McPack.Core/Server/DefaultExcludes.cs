namespace McPack.Core.Server;

/// <summary>
/// 面向 Minecraft 客户端的默认黑名单。
///
/// 这只是初始值，服务端 UI 中可编辑。发布目录本身仍应是专门准备的干净目录；
/// 这些规则用于防止临时文件、工具产物和玩家本地状态被误发。
/// </summary>
public static class DefaultExcludes
{
    public static IReadOnlyList<string> Patterns { get; } = new[]
    {
        // 临时、备份与编辑器产物
        "*.bak",
        "*.tmp",
        "*.orig",
        "*.rej",
        "*.swp",
        "*~",
        ".DS_Store",
        "Thumbs.db",
        "desktop.ini",
        "*.lang.bak",

        // 版本控制与生成物
        ".git/**",
        ".gitignore",
        ".gitattributes",
        "manifest.json",

        // 本工具自己的状态、缓存和发布残留
        ".mcpack_state.json",
        ".mcpack_state.json.target",
        ".mcpack_tmp/**",
        ".mcpack_logs/**",
        ".mcpack_backup/**",
        "packup.settings.json",

        // 明显属于玩家本地状态或运行缓存的内容
        "logs/**",
        "crash-reports/**",
        "screenshots/**",
        "saves/**",
        "server-resource-packs/**",
        "options.txt",
        "optionsof.txt",
        "optionsviveprofiles.txt",
        "servers.dat",
        "servers.dat_old",
        "servers.essential.dat",
        "usercache.json",
        "usernamecache.json",
        "realms_persistence.json",
        "launcher_profiles.json",
        "launcher_accounts.json",
        "launcher_accounts_microsoft_store.json",
        "launcher_log.txt",
        "launcher_msa_credentials.bin",
        "hs_err_pid*.log",
        "replay_pid*.log",
        ".mixin.out/**",
        ".cache/**",
        ".bobby/**",
        ".fabric/**",
    };
}
