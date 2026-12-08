using System.IO;
using System.Text;

namespace PackUp;

internal sealed class UpdateSessionLogger : IDisposable
{
    /// <summary>单个日志文件的大小上限；超过后停止追加并写入一条截断说明。</summary>
    private const long MaxLogFileBytes = 1024 * 1024;

    private readonly object _sync = new();
    private readonly StreamWriter? _writer;
    private long _bytesWritten;
    private bool _limitReached;

    public UpdateSessionLogger(string targetDirectory)
    {
        try
        {
            var logDirectory = Path.Combine(targetDirectory, PackUpOptions.LogDirectoryName);
            Directory.CreateDirectory(logDirectory);

            var fileName = $"update-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log";
            LogFilePath = Path.Combine(logDirectory, fileName);

            var stream = new FileStream(
                LogFilePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                useAsync: false);
            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true))
            {
                AutoFlush = true,
            };

            // StreamWriter 会在首次写入时写 UTF-8 BOM，计入大小上限。
            _bytesWritten = Encoding.UTF8.GetPreamble().Length;

            // 创建新日志之后再清理，确保当前会话日志不会被删掉，并让目录稳定在保留数量。
            PackUpLogRetention.PruneLogs(logDirectory);
        }
        catch
        {
            LogFilePath = null;
        }
    }

    public string? LogFilePath { get; }

    public void Write(string message)
    {
        lock (_sync)
        {
            if (_writer is null || _limitReached)
            {
                return;
            }

            try
            {
                var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
                var line = $"[{timestamp}] {message}";
                var lineBytes = Encoding.UTF8.GetByteCount(line) + Encoding.UTF8.GetByteCount(Environment.NewLine);

                if (_bytesWritten + lineBytes > MaxLogFileBytes)
                {
                    _limitReached = true;
                    _writer.WriteLine(
                        $"[{timestamp}] 日志已达到 {MaxLogFileBytes / (1024 * 1024)} MB 上限，后续内容已省略。");
                    return;
                }

                _writer.WriteLine(line);
                _bytesWritten += lineBytes;
            }
            catch
            {
                // 日志失败不能阻断更新。
            }
        }
    }

    public void WriteException(Exception exception, string context)
    {
        Write(context);
        Write(exception.ToString());
    }

    public void Dispose()
    {
        lock (_sync)
        {
            try
            {
                _writer?.Dispose();
            }
            catch
            {
            }
        }
    }
}
