using System.Diagnostics;
using System.Management;
using McPack.Core.Client;

namespace PackUp;

public sealed record JavaProcessInfo(int Id, string ProcessName, string? MainWindowTitle);

/// <summary>
/// Windows 侧的游戏进程检测：WMI 读取 java/javaw 命令行，交给核心库的纯字符串规则判断。
/// </summary>
public static class GameProcessDetector
{
    public static IReadOnlyList<JavaProcessInfo> FindRunningJavaProcesses()
    {
        var commandLines = TryGetJavaCommandLines();
        var matches = new Dictionary<int, JavaProcessInfo>();

        foreach (var processName in new[] { "java", "javaw" })
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch
            {
                continue;
            }

            foreach (var process in processes)
            {
                using (process)
                {
                    try
                    {
                        var title = process.MainWindowTitle;
                        var hasWindow = process.MainWindowHandle != IntPtr.Zero ||
                                        !string.IsNullOrWhiteSpace(title);

                        if (commandLines is not null &&
                            commandLines.TryGetValue(process.Id, out var commandLine) &&
                            !string.IsNullOrWhiteSpace(commandLine))
                        {
                            if (!MinecraftProcessMatcher.IsMinecraftClientCommandLine(commandLine))
                            {
                                continue;
                            }
                        }
                        else if (!hasWindow || MinecraftProcessMatcher.LooksLikeLauncherWindow(title))
                        {
                            // WMI 不可用时尽量不把 HMCL 等启动器当成游戏。
                            continue;
                        }

                        matches[process.Id] = new JavaProcessInfo(
                            process.Id,
                            process.ProcessName,
                            string.IsNullOrWhiteSpace(title) ? null : title);
                    }
                    catch
                    {
                        // 进程可能刚好退出；忽略。
                    }
                }
            }
        }

        return matches.Values.OrderBy(process => process.Id).ToArray();
    }

    private static Dictionary<int, string>? TryGetJavaCommandLines()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'java.exe' OR Name = 'javaw.exe'");
            using var results = searcher.Get();

            var commandLines = new Dictionary<int, string>();
            foreach (ManagementBaseObject item in results)
            {
                using (item)
                {
                    try
                    {
                        var processId = Convert.ToInt32(item["ProcessId"]);
                        var commandLine = item["CommandLine"] as string;
                        if (processId > 0 && !string.IsNullOrWhiteSpace(commandLine))
                        {
                            commandLines[processId] = commandLine;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            return commandLines;
        }
        catch
        {
            return null;
        }
    }
}
