using System.IO;

namespace PackUp;

/// <summary>
/// 日志目录清理。PackUp 每次启动都会生成一个会话日志，
/// 这里只保留最近若干个 update/unhandled 日志，避免 .mcpack_logs 无限增长。
/// </summary>
internal static class PackUpLogRetention
{
    public const int RetainedLogFileCount = 10;

    public static string GetLogDirectory()
    {
        return Path.Combine(PackUpOptions.InstallDirectory, PackUpOptions.LogDirectoryName);
    }

    public static void PruneLogs(string? logDirectory = null)
    {
        try
        {
            var directory = logDirectory ?? GetLogDirectory();
            if (!Directory.Exists(directory))
            {
                return;
            }

            var files = new DirectoryInfo(directory)
                .EnumerateFiles("*.log", SearchOption.TopDirectoryOnly)
                .Where(file =>
                    file.Name.StartsWith("update-", StringComparison.OrdinalIgnoreCase) ||
                    file.Name.StartsWith("unhandled-", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.Name, StringComparer.Ordinal)
                .ToList();

            foreach (var file in files.Skip(RetainedLogFileCount))
            {
                try
                {
                    file.Delete();
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (ArgumentException)
        {
        }
    }
}
