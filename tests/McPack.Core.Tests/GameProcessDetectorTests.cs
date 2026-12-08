using McPack.Core.Client;

namespace McPack.Core.Tests;

public sealed class GameProcessDetectorTests
{
    [Theory]
    [InlineData("javaw.exe --gameDir C:\\Games\\.minecraft --assetsDir C:\\Games\\.minecraft\\assets --version 1.20.1")]
    [InlineData("java.exe -cp libraries/* net.fabricmc.loader.impl.launch.knot.KnotClient")]
    [InlineData("javaw.exe -jar forge.jar cpw.mods.bootstraplauncher.BootstrapLauncher")]
    [InlineData("java.exe net.minecraft.client.main.Main --username Steve")]
    public void Minecraft_client_command_lines_are_recognized(string commandLine)
    {
        Assert.True(MinecraftProcessMatcher.IsMinecraftClientCommandLine(commandLine));
    }

    [Theory]
    [InlineData("javaw.exe -Xmx1G -jar HMCL-3.17.3.exe")]
    [InlineData("javaw.exe -jar PrismLauncher.jar")]
    [InlineData("java.exe -jar minecraft_server.jar nogui")]
    [InlineData("")]
    [InlineData(null)]
    public void Launchers_and_non_minecraft_processes_are_ignored(string? commandLine)
    {
        Assert.False(MinecraftProcessMatcher.IsMinecraftClientCommandLine(commandLine));
    }
}
