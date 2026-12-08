using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace PackUp;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            Environment.CurrentDirectory = AppContext.BaseDirectory;
        }
        catch
        {
        }

        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            // 只阻止同一个游戏目录被并发更新；不同实例目录可以同时使用 PackUp。
            var installKey = Convert.ToHexString(
                SHA256.HashData(
                    Encoding.UTF8.GetBytes(
                        Path.GetFullPath(PackUpOptions.InstallDirectory).ToUpperInvariant())))[..16];

            _singleInstanceMutex = new Mutex(
                initiallyOwned: true,
                name: @"Local\McPackPackUp-" + installKey,
                createdNew: out _ownsSingleInstanceMutex);
        }
        catch
        {
            // 单实例检查失败不应阻止更新。
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            _ownsSingleInstanceMutex = false;
        }

        if (_singleInstanceMutex is not null && !_ownsSingleInstanceMutex)
        {
            MessageBox.Show(
                "另一个 PackUp 正在运行，请等待它结束。",
                "PackUp",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstanceMutex)
        {
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch
            {
            }
        }

        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs e)
    {
        var logPath = TryWriteErrorLog(e.Exception);

        var message = "PackUp 遇到未处理错误，更新已中止：\n\n" + e.Exception.Message;
        if (logPath is not null)
        {
            message += "\n\n日志：" + logPath;
        }

        MessageBox.Show(message, "PackUp", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is not Exception exception)
        {
            return;
        }

        var logPath = TryWriteErrorLog(exception);
        try
        {
            MessageBox.Show(
                "PackUp 遇到不可恢复的错误，更新已中止：\n\n" + exception.Message +
                (logPath is null ? string.Empty : "\n\n日志：" + logPath),
                "PackUp",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        TryWriteErrorLog(e.Exception);
        e.SetObserved();
    }

    private static string? TryWriteErrorLog(Exception exception)
    {
        try
        {
            var logDirectory = PackUpLogRetention.GetLogDirectory();
            Directory.CreateDirectory(logDirectory);
            var path = Path.Combine(
                logDirectory,
                $"unhandled-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");

            File.AppendAllText(
                path,
                exception + Environment.NewLine + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            PackUpLogRetention.PruneLogs(logDirectory);
            return path;
        }
        catch
        {
            return null;
        }
    }
}
