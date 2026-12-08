using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using McPack.Core.Client;

namespace PackUp;

public partial class MainWindow : Window
{
    private const int MaxLoggedDetailLines = 200;

    private static readonly Brush NormalStatusBrush = CreateBrush(0x11, 0x18, 0x27);
    private static readonly Brush ErrorStatusBrush = CreateBrush(0xB9, 0x1C, 0x1C);

    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly PackUpSettingsStore _settingsStore = new(PackUpOptions.SettingsFilePath);
    private UpdateSessionLogger? _sessionLogger;
    private bool _started;
    private bool _isRunning;
    private bool _closing;
    private bool _ignoreProgress;

    public MainWindow()
    {
        InitializeComponent();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_started)
        {
            return;
        }

        _started = true;

        if (IsSettingsOnlyLaunch())
        {
            RunSettingsOnlyMode();
            return;
        }

        await BeginUpdateAsync();
    }

    private async Task BeginUpdateAsync()
    {
        if (_isRunning || _closing)
        {
            return;
        }

        _isRunning = true;
        _ignoreProgress = false;
        ShowWorkingState();

        try
        {
            if (!TryResolveSettings(out var manifestUri, out var targetDirectory) ||
                manifestUri is null ||
                targetDirectory is null)
            {
                if (ErrorPanel.Visibility != Visibility.Visible)
                {
                    Close();
                }

                return;
            }

            _sessionLogger?.Dispose();
            _sessionLogger = new UpdateSessionLogger(PackUpOptions.InstallDirectory);
            _sessionLogger.Write("=== 开始更新会话 ===");
            _sessionLogger.Write($"程序工作目录：{PackUpOptions.InstallDirectory}");
            _sessionLogger.Write($"目标目录：{targetDirectory}");
            _sessionLogger.Write("已加载服务器地址和目标目录配置。");

            StatusText.Text = "正在检查运行中的游戏……";
            DetailText.Text = "如果 Minecraft 正在运行，请先完全关闭游戏。";

            if (!await EnsureGameClosedAsync())
            {
                Close();
                return;
            }

            var options = PackUpOptions.CreateUpdateOptions(manifestUri, targetDirectory);

            StatusText.Text = "正在检查更新……";
            DetailText.Text = "正在连接更新服务器。";
            WorkProgress.IsIndeterminate = true;
            ProgressText.Text = string.Empty;

            var logger = _sessionLogger;
            var logFilter = new ProgressLogFilter();
            var reporter = new ProgressReporter(
                Dispatcher,
                progress =>
                {
                    var line = logFilter.Select(progress);
                    if (line is not null)
                    {
                        logger?.Write(line);
                    }
                },
                OnUpdateProgress);

            UpdateResult result;
            try
            {
                result = await Task.Run(
                    async () =>
                    {
                        using var runner = new UpdateRunner(options);
                        return await runner.RunAsync(
                            progress: reporter,
                            cancellationToken: _lifetimeCancellation.Token);
                    },
                    _lifetimeCancellation.Token);
            }
            catch (OperationCanceledException) when (_closing || _lifetimeCancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _sessionLogger.WriteException(exception, "更新引擎异常。");
                ShowFailure("更新引擎异常", exception.Message);
                return;
            }

            LogResult(result);

            if (result.Success)
            {
                _ignoreProgress = true;
                StatusText.Foreground = NormalStatusBrush;
                StatusText.Text = "更新完成，正在退出……";
                DetailText.Text =
                    $"本次更新 {result.Added + result.Updated} 个文件，共 {FormatBytes(result.UpdatedBytes)}。" +
                    $" 新增 {result.Added} / 更新 {result.Updated} / 删除 {result.Removed} / 跳过 {result.Skipped}";
                WorkProgress.IsIndeterminate = false;
                WorkProgress.Maximum = 1;
                WorkProgress.Value = 1;
                ProgressText.Text = string.Empty;
                HintText.Text = "更新成功，程序即将退出。";

                Application.Current.Shutdown(0);
                return;
            }

            _ignoreProgress = true;
            ShowFailure(
                $"更新未完成（失败 {result.Failed} 项）",
                BuildResultDetails(result));
        }
        catch (Exception exception)
        {
            if (!_closing)
            {
                _sessionLogger?.WriteException(exception, "未捕获的界面层异常。");
                ShowFailure("发生未处理异常", exception.Message);
            }
        }
        finally
        {
            _isRunning = false;
        }
    }

    private async Task<bool> EnsureGameClosedAsync()
    {
        while (true)
        {
            var processes = GameProcessDetector.FindRunningJavaProcesses();
            if (processes.Count == 0)
            {
                return true;
            }

            var processText = string.Join(
                Environment.NewLine,
                processes.Take(8).Select(process =>
                    $"- {process.ProcessName} (PID {process.Id})" +
                    (string.IsNullOrWhiteSpace(process.MainWindowTitle)
                        ? string.Empty
                        : $"：{process.MainWindowTitle}")));

            if (processes.Count > 8)
            {
                processText += Environment.NewLine + $"- 以及其他 {processes.Count - 8} 个进程";
            }

            _sessionLogger?.Write("检测到可能正在运行游戏的进程：" + processText.Replace(Environment.NewLine, " | "));

            var answer = MessageBox.Show(
                this,
                "检测到可能正在运行 Minecraft 的 Java 进程：\n\n" +
                processText +
                "\n\n请完全关闭 Minecraft（只关闭启动器不够），然后点击“确定”重试。",
                "请先关闭游戏",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning);

            if (answer != MessageBoxResult.OK)
            {
                return false;
            }

            DetailText.Text = "正在重新检查游戏进程……";
            await Task.Delay(300);
            if (_closing)
            {
                return false;
            }
        }
    }

    private bool TryResolveSettings(out Uri? manifestUri, out string? targetDirectory)
    {
        manifestUri = null;
        targetDirectory = null;

        PackUpSettings? settings = null;
        var problems = new List<string>();

        try
        {
            settings = _settingsStore.Load();
        }
        catch (Exception exception)
        {
            problems.Add("配置文件读取失败：" + exception.Message);
            _sessionLogger?.Write("设置读取失败：" + exception.Message);
        }

        if (settings is not null)
        {
            if (!PackUpSettingsStore.TryParseManifestUrl(
                    settings.ManifestUrl,
                    out _,
                    out var urlError))
            {
                problems.Add("当前配置的 manifest 地址无效：" + urlError);
            }

            if (!PackUpSettingsStore.TryResolveTargetDirectory(
                    settings.TargetDirectory,
                    PackUpOptions.InstallDirectory,
                    out _,
                    out var targetError))
            {
                problems.Add("当前配置的目标目录无效：" + targetError);
            }
        }

        if (settings is null && problems.Count == 0)
        {
            problems.Add("首次使用，请填写服务器 manifest 地址并选择目标游戏目录。");
        }

        if (settings is not null && problems.Count == 0)
        {
            NormalizeLegacyTargetDirectory(settings);
        }

        if (settings is null || problems.Count > 0)
        {
            _sessionLogger?.Write("需要完成 PackUp 设置。");

            var dialog = new SettingsWindow(
                _settingsStore.FilePath,
                PackUpOptions.InstallDirectory,
                settings?.ManifestUrl,
                settings?.TargetDirectory,
                string.Join(Environment.NewLine, problems))
            {
                Owner = this,
            };

            if (dialog.ShowDialog() != true)
            {
                _sessionLogger?.Write("用户取消了 PackUp 设置。");
                return false;
            }

            try
            {
                settings = _settingsStore.Load();
            }
            catch (Exception exception)
            {
                ShowFailure("配置文件读取失败", exception.Message);
                return false;
            }

            if (settings is null)
            {
                ShowFailure("配置文件缺失", "无法读取刚刚保存的配置文件。");
                return false;
            }

            if (!PackUpSettingsStore.TryParseManifestUrl(
                    settings.ManifestUrl,
                    out manifestUri,
                    out var savedUrlError))
            {
                ShowFailure("manifest 地址无效", savedUrlError ?? "请点击“设置”重新填写。");
                return false;
            }

            if (!PackUpSettingsStore.TryResolveTargetDirectory(
                    settings.TargetDirectory,
                    PackUpOptions.InstallDirectory,
                    out targetDirectory,
                    out var savedTargetError))
            {
                ShowFailure("目标目录无效", savedTargetError ?? "请点击“设置”重新选择目录。");
                return false;
            }

            _sessionLogger?.Write("PackUp 设置已保存。");
            return true;
        }

        if (!PackUpSettingsStore.TryParseManifestUrl(
                settings!.ManifestUrl,
                out manifestUri,
                out _) ||
            !PackUpSettingsStore.TryResolveTargetDirectory(
                settings.TargetDirectory,
                PackUpOptions.InstallDirectory,
                out targetDirectory,
                out _))
        {
            ShowFailure("设置无效", "无法读取当前的 manifest 地址或目标目录配置。");
            return false;
        }

        return true;
    }

    private void NormalizeLegacyTargetDirectory(PackUpSettings settings)
    {
        try
        {
            if (!PackUpSettingsStore.TryNormalizeTargetDirectory(
                    settings.TargetDirectory,
                    PackUpOptions.InstallDirectory,
                    out var storedDirectory,
                    out _,
                    out _))
            {
                return;
            }

            if (string.Equals(
                    storedDirectory ?? string.Empty,
                    settings.TargetDirectory ?? string.Empty,
                    StringComparison.Ordinal))
            {
                return;
            }

            settings.TargetDirectory = storedDirectory!;
            _settingsStore.Save(settings);
            _sessionLogger?.Write($"目标目录配置已改写为可随目录移动的写法：{settings.TargetDirectory}");
        }
        catch (Exception exception)
        {
            // 配置文件只读或损坏不应阻止本次更新。
            _sessionLogger?.Write("目标目录写法迁移失败（不影响本次更新）：" + exception.Message);
        }
    }

    private static bool IsSettingsOnlyLaunch()
    {
        return Environment.GetCommandLineArgs()
            .Skip(1)
            .Any(argument =>
                string.Equals(argument, "--settings", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(argument, "-settings", StringComparison.OrdinalIgnoreCase));
    }

    private void RunSettingsOnlyMode()
    {
        StatusText.Text = "PackUp 设置";
        DetailText.Text = "保存后程序会关闭；下次启动 PackUp 将使用新的服务器地址和目标目录。";
        WorkProgress.IsIndeterminate = false;
        WorkProgress.Visibility = Visibility.Collapsed;
        ProgressText.Text = string.Empty;
        HintText.Text = "保存后关闭，重新启动即可更新。";
        SettingsButton.IsEnabled = false;

        PackUpSettings? settings = null;
        string? message = null;
        try
        {
            settings = _settingsStore.Load();
        }
        catch (Exception exception)
        {
            message = "配置文件读取失败：" + exception.Message;
        }

        var dialog = new SettingsWindow(
            _settingsStore.FilePath,
            PackUpOptions.InstallDirectory,
            settings?.ManifestUrl,
            settings?.TargetDirectory,
            message)
        {
            Owner = this,
        };

        dialog.ShowDialog();
        Close();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || _closing)
        {
            return;
        }

        try
        {
            PackUpSettings? settings = null;
            string? message = null;

            try
            {
                settings = _settingsStore.Load();
            }
            catch (Exception exception)
            {
                message = "配置文件读取失败：" + exception.Message;
            }

            var dialog = new SettingsWindow(
                _settingsStore.FilePath,
                PackUpOptions.InstallDirectory,
                settings?.ManifestUrl,
                settings?.TargetDirectory,
                message)
            {
                Owner = this,
            };

            if (dialog.ShowDialog() == true)
            {
                _sessionLogger?.Write("PackUp 设置已更新。");
                HintText.Text = "设置已保存，点击“重试”使用新地址和目标目录。";

                if (ErrorPanel.Visibility == Visibility.Visible)
                {
                    DetailText.Text = "服务器地址或目标目录已更新，点击重试继续。";
                }
            }
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                this,
                "打开设置失败：" + exception.Message,
                "PackUp",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OnUpdateProgress(UpdateProgress progress)
    {
        if (_closing || _ignoreProgress || !_isRunning)
        {
            return;
        }

        StatusText.Foreground = NormalStatusBrush;
        StatusText.Text = progress.Phase switch
        {
            UpdatePhase.Preparing => "正在准备更新……",
            UpdatePhase.FetchingManifest => "正在检查服务器版本……",
            UpdatePhase.CheckingLocalFiles => "正在校验本地文件……",
            UpdatePhase.Downloading => "正在下载整合包更新……",
            UpdatePhase.Applying => "正在应用更新……",
            UpdatePhase.WritingState => "正在保存更新状态……",
            UpdatePhase.Completed => "正在完成更新……",
            _ => "正在更新……",
        };

        DetailText.Text = progress.Message;

        if (progress.Total > 0)
        {
            WorkProgress.IsIndeterminate = false;
            WorkProgress.Maximum = progress.Total;
            WorkProgress.Value = Math.Min(progress.Completed, progress.Total);

            var progressText = $"{progress.Completed} / {progress.Total} 个文件";
            if (progress.BytesTotal > 0)
            {
                progressText +=
                    $" · {FormatBytes(progress.BytesCompleted)} / {FormatBytes(progress.BytesTotal)}";
            }

            ProgressText.Text = progressText;
        }
        else if (progress.Phase is UpdatePhase.Preparing
                 or UpdatePhase.FetchingManifest
                 or UpdatePhase.WritingState)
        {
            WorkProgress.IsIndeterminate = true;
            ProgressText.Text = string.Empty;
        }
    }

    private void ShowWorkingState()
    {
        ErrorPanel.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Collapsed;
        ExitButton.Visibility = Visibility.Collapsed;
        ErrorTextBox.Clear();
        SettingsButton.IsEnabled = false;

        StatusText.Foreground = NormalStatusBrush;
        StatusText.Text = "正在准备更新……";
        DetailText.Text = "正在初始化更新环境。";
        WorkProgress.IsIndeterminate = true;
        ProgressText.Text = string.Empty;
        HintText.Text = "更新成功后程序会自动退出。";
    }

    private void ShowFailure(string title, string details)
    {
        if (_closing)
        {
            return;
        }

        _ignoreProgress = true;
        _sessionLogger?.Write("更新失败：" + title);
        _sessionLogger?.Write(details);

        StatusText.Foreground = ErrorStatusBrush;
        StatusText.Text = "更新未完成";
        DetailText.Text = title;
        ErrorTextBox.Text = details;
        ErrorPanel.Visibility = Visibility.Visible;
        RetryButton.Visibility = Visibility.Visible;
        ExitButton.Visibility = Visibility.Visible;
        SettingsButton.IsEnabled = true;
        WorkProgress.IsIndeterminate = false;
        ProgressText.Text = string.Empty;
        HintText.Text = "失败信息已写入日志；网络问题可关闭游戏后重试。";
        LogPathText.Text = _sessionLogger?.LogFilePath is { } logPath
            ? "日志：" + logPath
            : "日志文件无法创建。";

        RetryButton.Focus();
    }

    private void LogResult(UpdateResult result)
    {
        _sessionLogger?.Write(
            $"结果：success={result.Success}, packVersion={result.PackVersion ?? "未知"}, " +
            $"added={result.Added}, updated={result.Updated}, removed={result.Removed}, " +
            $"skipped={result.Skipped}, updatedBytes={result.UpdatedBytes}, " +
            $"warnings={result.WarningCount}, failed={result.Failed}, elapsed={result.Elapsed}");

        foreach (var warning in result.Warnings.Take(MaxLoggedDetailLines))
        {
            _sessionLogger?.Write("WARNING: " + warning);
        }

        if (result.Warnings.Count > MaxLoggedDetailLines)
        {
            _sessionLogger?.Write(
                $"WARNING: 其余 {result.Warnings.Count - MaxLoggedDetailLines} 条警告已省略。");
        }

        foreach (var error in result.Errors.Take(MaxLoggedDetailLines))
        {
            _sessionLogger?.Write("ERROR: " + error);
        }

        if (result.Errors.Count > MaxLoggedDetailLines)
        {
            _sessionLogger?.Write(
                $"ERROR: 其余 {result.Errors.Count - MaxLoggedDetailLines} 条错误已省略。");
        }
    }

    private static string BuildResultDetails(UpdateResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"服务器版本：{result.PackVersion ?? "未知"}");
        builder.AppendLine(
            $"本次更新 {result.Added + result.Updated} 个文件，共 {FormatBytes(result.UpdatedBytes)}");
        builder.AppendLine(
            $"新增 {result.Added} / 更新 {result.Updated} / 删除 {result.Removed} / " +
            $"跳过 {result.Skipped} / 警告 {result.WarningCount} / 失败 {result.Failed}");
        builder.AppendLine($"用时：{FormatElapsed(result.Elapsed)}");

        if (result.Errors.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("错误：");
            foreach (var error in result.Errors)
            {
                builder.AppendLine("• " + error);
            }
        }

        if (result.Warnings.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("警告：");
            foreach (var warning in result.Warnings)
            {
                builder.AppendLine("• " + warning);
            }
        }

        if (result.Errors.Count == 0 && result.Warnings.Count == 0)
        {
            builder.AppendLine();
            builder.Append("状态文件未更新；请查看日志并重试。");
        }

        return builder.ToString().TrimEnd();
    }

    private async void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || _closing)
        {
            return;
        }

        RetryButton.Visibility = Visibility.Collapsed;
        ExitButton.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ErrorTextBox.Clear();
        _ignoreProgress = false;

        await BeginUpdateAsync();
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        Application.Current.Shutdown(1);
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        _ignoreProgress = true;
        _lifetimeCancellation.Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        _sessionLogger?.Dispose();
        _sessionLogger = null;

        // 如更新仍在后台收尾，取消令牌可能还被 HttpClient 注册；让进程退出时回收即可。
        if (!_isRunning)
        {
            _lifetimeCancellation.Dispose();
        }

        base.OnClosed(e);
    }

    private static string FormatElapsed(TimeSpan elapsed)
    {
        return elapsed.TotalSeconds < 1
            ? $"{elapsed.TotalMilliseconds:0} ms"
            : $"{elapsed.TotalSeconds:0.##} s";
    }

    private static string FormatBytes(long bytes)
    {
        double value = Math.Max(0, bytes);
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var unitIndex = 0;

        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{bytes} B"
            : $"{value:0.##} {units[unitIndex]}";
    }

    private static Brush CreateBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// 把高频的更新进度压缩成少量日志行：
    /// 每个阶段只记录开始、阶段状态消息（重试/错误等）和完成汇总，
    /// 不记录逐文件的校验、下载和写入进度（UI 仍会实时显示）。
    /// </summary>
    private sealed class ProgressLogFilter
    {
        private const int MaxStatusMessagesPerPhase = 200;

        private readonly object _sync = new();
        private UpdatePhase? _phase;
        private bool _phaseFinished;
        private int _statusMessages;
        private bool _suppressedNoted;

        public string? Select(UpdateProgress progress)
        {
            lock (_sync)
            {
                if (_phase != progress.Phase)
                {
                    _phase = progress.Phase;
                    _phaseFinished = false;
                    _statusMessages = 0;
                    _suppressedNoted = false;
                    return Format(progress);
                }

                if (progress.Total > 0)
                {
                    if (progress.Completed == 0)
                    {
                        return Format(progress);
                    }

                    if (progress.Completed >= progress.Total && !_phaseFinished)
                    {
                        _phaseFinished = true;
                        return FormatCompleted(progress);
                    }

                    // 逐文件进度不写日志。
                    return null;
                }

                if (_statusMessages++ < MaxStatusMessagesPerPhase)
                {
                    return Format(progress);
                }

                if (!_suppressedNoted)
                {
                    _suppressedNoted = true;
                    return $"[{progress.Phase}] 该阶段状态消息过多，后续已省略。";
                }

                return null;
            }
        }

        private static string Format(UpdateProgress progress)
        {
            var counts = progress.Total > 0
                ? $" ({progress.Completed}/{progress.Total})"
                : string.Empty;
            var bytes = progress.BytesTotal > 0
                ? $" ({FormatBytes(progress.BytesCompleted)}/{FormatBytes(progress.BytesTotal)})"
                : string.Empty;
            return $"[{progress.Phase}] {progress.Message}{counts}{bytes}";
        }

        private static string FormatCompleted(UpdateProgress progress)
        {
            var bytes = progress.BytesTotal > 0
                ? $"（{FormatBytes(progress.BytesCompleted)}/{FormatBytes(progress.BytesTotal)}）"
                : string.Empty;
            return $"[{progress.Phase}] 完成：{progress.Completed}/{progress.Total} 项{bytes}";
        }
    }

    private sealed class ProgressReporter : IProgress<UpdateProgress>
    {
        private readonly Dispatcher _dispatcher;
        private readonly Action<UpdateProgress> _logAction;
        private readonly Action<UpdateProgress> _uiAction;
        private readonly object _sync = new();
        private UpdateProgress? _pending;
        private bool _scheduled;

        public ProgressReporter(
            Dispatcher dispatcher,
            Action<UpdateProgress> logAction,
            Action<UpdateProgress> uiAction)
        {
            _dispatcher = dispatcher;
            _logAction = logAction;
            _uiAction = uiAction;
        }

        public void Report(UpdateProgress value)
        {
            // 日志保留每一个进度事件；UI 只消费最新状态，避免上千个文件刷爆 Dispatcher 队列。
            _logAction(value);

            lock (_sync)
            {
                _pending = value;
                if (_scheduled)
                {
                    return;
                }

                _scheduled = true;
            }

            try
            {
                _dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(FlushLatest));
            }
            catch (InvalidOperationException)
            {
                ResetSchedule();
            }
            catch (TaskCanceledException)
            {
                ResetSchedule();
            }
        }

        private void FlushLatest()
        {
            UpdateProgress? value;
            lock (_sync)
            {
                value = _pending;
                _pending = null;
                _scheduled = false;
            }

            if (value is not null)
            {
                _uiAction(value);
            }
        }

        private void ResetSchedule()
        {
            lock (_sync)
            {
                _pending = null;
                _scheduled = false;
            }
        }
    }
}
