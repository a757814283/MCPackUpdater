using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace PackMan;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    private static void OnDispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs e)
    {
        TryWriteErrorLog(e.Exception);

        MessageBox.Show(
            "MCPackUpdater 发布工具遇到未处理错误：\n\n" + e.Exception.Message,
            "MCPackUpdater 发布工具",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is not Exception exception)
        {
            return;
        }

        TryWriteErrorLog(exception);
        try
        {
            MessageBox.Show(
                "MCPackUpdater 发布工具遇到不可恢复的错误：\n\n" + exception.Message,
                "MCPackUpdater 发布工具",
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

    private static void TryWriteErrorLog(Exception exception)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MCPackUpdater");
            Directory.CreateDirectory(directory);

            var path = Path.Combine(directory, "errors.log");
            File.AppendAllText(
                path,
                $"[{DateTimeOffset.Now:O}]{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
        }
    }
}
