namespace McPack.Core.Client;

/// <summary>
/// 纯字符串判断，不依赖 Windows API；供 Windows 客户端读取进程命令行后使用。
/// </summary>
public static class MinecraftProcessMatcher
{
    public static bool IsMinecraftClientCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        // 只匹配客户端特有的主类/参数，避免 Minecraft 服务端或启动器造成误阻塞。
        return Contains(commandLine, "--gameDir") ||
               Contains(commandLine, "--assetsDir") ||
               Contains(commandLine, "net.minecraft.client.main.Main") ||
               Contains(commandLine, "net.fabricmc.loader.impl.launch.knot.KnotClient") ||
               Contains(commandLine, "org.quiltmc.loader.impl.launch.knot.KnotClient") ||
               Contains(commandLine, "cpw.mods.bootstraplauncher.BootstrapLauncher");
    }

    public static bool LooksLikeLauncherWindow(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        return Contains(title, "launcher") ||
               Contains(title, "HMCL") ||
               Contains(title, "MultiMC") ||
               Contains(title, "Prism") ||
               Contains(title, "BakaXL") ||
               Contains(title, "启动器");
    }

    private static bool Contains(string text, string value)
    {
        return text.Contains(value, StringComparison.OrdinalIgnoreCase);
    }
}
