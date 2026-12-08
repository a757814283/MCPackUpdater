using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using McPack.Core;
using McPack.Core.Server;
using Microsoft.Win32;

namespace PackMan;

public partial class MainWindow : Window
{
    private const int FileConcurrency = 4;

    private static readonly Brush NeutralStatusBrush = CreateBrush(0x4B, 0x55, 0x63);
    private static readonly Brush SuccessStatusBrush = CreateBrush(0x04, 0x78, 0x57);
    private static readonly Brush ProblemStatusBrush = CreateBrush(0xB4, 0x53, 0x09);
    private static readonly Brush ErrorStatusBrush = CreateBrush(0xB9, 0x1C, 0x1C);

    private bool _isBusy;
    private bool _ignoreProgress;
    private CancellationTokenSource? _operationCancellation;

    public MainWindow()
    {
        InitializeComponent();

        var settings = PackManSettings.Load();
        SourceDirectoryTextBox.Text = settings.SourceDirectory;
        PackVersionTextBox.Text = string.IsNullOrWhiteSpace(settings.PackVersion)
            ? "1.0.0"
            : settings.PackVersion;
        OutputManifestPathTextBox.Text = settings.OutputManifestPath;
        ExcludePatternsTextBox.Text = string.IsNullOrWhiteSpace(settings.ExcludePatterns)
            ? PackManSettings.DefaultExcludeText
            : settings.ExcludePatterns;

        if (string.IsNullOrWhiteSpace(OutputManifestPathTextBox.Text) &&
            Directory.Exists(SourceDirectoryTextBox.Text))
        {
            OutputManifestPathTextBox.Text = Path.Combine(
                Path.GetFullPath(SourceDirectoryTextBox.Text),
                "manifest.json");
        }
    }

    private sealed record InputSnapshot(
        string SourceDirectory,
        string PackVersion,
        string OutputManifestPath,
        string[] ExcludePatterns);

    private async void GenerateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var input = GetInputs(requireExistingManifest: false);
        if (input is null)
        {
            return;
        }

        if (!ConfirmIfLikelyGameDirectory(input.SourceDirectory))
        {
            return;
        }

        if (!ConfirmOutputOverwriteIfNotManifest(input.OutputManifestPath))
        {
            return;
        }

        await RunOperationAsync("正在生成 manifest", async cancellationToken =>
        {
            AppendLog($"开始生成。发布目录：{input.SourceDirectory}");
            var progress = new ScanProgressReporter(Dispatcher, OnScanProgress);
            var options = new GenerateOptions
            {
                SourceDirectory = input.SourceDirectory,
                PackVersion = input.PackVersion,
                OutputManifestPath = input.OutputManifestPath,
                ExcludePatterns = input.ExcludePatterns,
                MaxConcurrency = FileConcurrency,
            };

            var result = await Task.Run(
                () => ManifestGenerator.GenerateAsync(options, progress, cancellationToken),
                cancellationToken);

            _ignoreProgress = true;
            WorkProgress.IsIndeterminate = false;
            WorkProgress.Maximum = 100;
            WorkProgress.Value = 100;
            StatusText.Foreground = SuccessStatusBrush;
            StatusText.Text =
                $"生成完成：{result.Scan.IncludedFileCount} 个文件，{FormatBytes(result.Scan.IncludedTotalBytes)}。";
            OutputTabs.SelectedIndex = 0;

            AppendLog(
                $"生成成功。packVersion={result.Manifest.PackVersion}，" +
                $"纳入 {result.Scan.IncludedFileCount} 个文件，总计 {FormatBytes(result.Scan.IncludedTotalBytes)}，" +
                $"排除 {result.Scan.ExcludedFileCount} 个，用时 {FormatElapsed(result.Elapsed)}。");
            AppendLog($"输出：{result.OutputManifestPath}");
            AppendLog(result.PreservedGeneratedAt
                ? "发布内容未变化，已复用旧 generatedAt，重复生成字节稳定。"
                : $"已写入新的 generatedAt：{result.Manifest.GeneratedAt}");

            foreach (var warning in result.Warnings)
            {
                AppendLog("警告：" + warning);
            }

            SaveSettingsSilently();
        });
    }

    private async void VerifyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var input = GetInputs(requireExistingManifest: true);
        if (input is null)
        {
            return;
        }

        await RunOperationAsync("正在重新扫描并复查", async cancellationToken =>
        {
            AppendLog($"开始复查。manifest：{input.OutputManifestPath}");

            var progress = new ScanProgressReporter(Dispatcher, OnScanProgress);
            var options = new VerifyOptions
            {
                SourceDirectory = input.SourceDirectory,
                ManifestPath = input.OutputManifestPath,
                ExcludePatterns = input.ExcludePatterns,
                MaxConcurrency = FileConcurrency,
            };

            var report = await Task.Run(
                () => ManifestVerifier.VerifyAsync(options, progress, cancellationToken),
                cancellationToken);

            _ignoreProgress = true;
            VerifyGrid.ItemsSource = report.Issues
                .Select(issue => new VerifyRow(
                    CategoryFor(issue.Kind),
                    issue.Path,
                    issue.Detail))
                .ToArray();

            var problems = report.HasProblems;
            WorkProgress.IsIndeterminate = false;
            WorkProgress.Maximum = 100;
            WorkProgress.Value = 100;
            StatusText.Foreground = problems ? ProblemStatusBrush : SuccessStatusBrush;
            StatusText.Text = problems
                ? "复查完成：发现需要处理的问题。"
                : "复查完成：未发现需要处理的问题。";
            OutputTabs.SelectedIndex = 1;

            VerifySummaryText.Foreground = problems ? ProblemStatusBrush : SuccessStatusBrush;
            VerifySummaryText.Text =
                $"缺失 {report.MissingCount} · 哈希不一致 {report.HashMismatchCount} · " +
                $"未排除新文件 {report.DiskOnlyUnexpectedCount} · " +
                $"已被 exclude 排除 {report.DiskOnlyExcludedCount} · " +
                $"清单文件将被排除 {report.ManifestNowExcludedCount} · " +
                $"用时 {FormatElapsed(report.Elapsed)}";

            AppendLog(
                $"复查完成。缺失 {report.MissingCount}，哈希不一致 {report.HashMismatchCount}，" +
                $"未排除新文件 {report.DiskOnlyUnexpectedCount}，被 exclude 排除 {report.DiskOnlyExcludedCount}，" +
                $"清单文件被当前规则排除 {report.ManifestNowExcludedCount}。");
            if (report.Issues.Count == 0)
            {
                AppendLog("未发现任何差异。");
            }
            else if (problems)
            {
                AppendLog("请重点检查“复查结果”页：未排除新文件、缺失和哈希不一致都可能表示发布清单已过期。");
            }
            else
            {
                AppendLog("仅存在正常的 exclude 排除项，没有发现发布清单过期迹象。");
            }

            SaveSettingsSilently();
        });
    }

    private void BrowseSourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "选择发布目录",
                Multiselect = false,
            };

            if (Directory.Exists(SourceDirectoryTextBox.Text))
            {
                dialog.InitialDirectory = Path.GetFullPath(SourceDirectoryTextBox.Text);
            }

            if (dialog.ShowDialog(this) == true)
            {
                SourceDirectoryTextBox.Text = dialog.FolderName;
                OutputManifestPathTextBox.Text = Path.Combine(dialog.FolderName, "manifest.json");
            }
        }
        catch (Exception exception)
        {
            ShowInputError("无法打开目录选择器：" + exception.Message);
        }
    }

    private void BrowseOutputButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "选择 manifest 输出位置",
                Filter = "manifest.json (*.json)|*.json|所有文件 (*.*)|*.*",
                DefaultExt = ".json",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = "manifest.json",
            };

            var current = OutputManifestPathTextBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(current))
            {
                var directory = Path.GetDirectoryName(current);
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                {
                    dialog.InitialDirectory = directory;
                }

                var fileName = Path.GetFileName(current);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    dialog.FileName = fileName;
                }
            }
            else if (Directory.Exists(SourceDirectoryTextBox.Text))
            {
                dialog.InitialDirectory = Path.GetFullPath(SourceDirectoryTextBox.Text);
            }

            if (dialog.ShowDialog(this) == true)
            {
                OutputManifestPathTextBox.Text = dialog.FileName;
            }
        }
        catch (Exception exception)
        {
            ShowInputError("无法打开文件选择器：" + exception.Message);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _operationCancellation?.Cancel();
        try
        {
            SaveSettings();
        }
        catch
        {
        }
    }

    private async Task RunOperationAsync(
        string busyLabel,
        Func<CancellationToken, Task> operation)
    {
        if (_isBusy)
        {
            return;
        }

        _isBusy = true;
        _ignoreProgress = false;
        _operationCancellation = new CancellationTokenSource();

        InputsPanel.IsEnabled = false;
        ExcludePatternsTextBox.IsEnabled = false;
        GenerateButton.IsEnabled = false;
        VerifyButton.IsEnabled = false;
        WorkProgress.IsIndeterminate = true;
        WorkProgress.Value = 0;
        StatusText.Foreground = NeutralStatusBrush;
        StatusText.Text = busyLabel + "……";
        Mouse.OverrideCursor = Cursors.Wait;

        try
        {
            await operation(_operationCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            _ignoreProgress = true;
            WorkProgress.IsIndeterminate = false;
            WorkProgress.Value = 0;
            StatusText.Foreground = ProblemStatusBrush;
            StatusText.Text = "操作已取消。";
            AppendLog("操作已取消。");
        }
        catch (Exception exception)
        {
            _ignoreProgress = true;
            WorkProgress.IsIndeterminate = false;
            WorkProgress.Value = 0;
            StatusText.Foreground = ErrorStatusBrush;
            StatusText.Text = "操作失败：" + exception.Message;
            AppendLog("错误：" + exception.Message);
            MessageBox.Show(
                this,
                exception.Message,
                "操作失败",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _isBusy = false;
            _operationCancellation.Dispose();
            _operationCancellation = null;

            InputsPanel.IsEnabled = true;
            ExcludePatternsTextBox.IsEnabled = true;
            GenerateButton.IsEnabled = true;
            VerifyButton.IsEnabled = true;
            Mouse.OverrideCursor = null;
        }
    }

    private InputSnapshot? GetInputs(bool requireExistingManifest)
    {
        var sourceText = SourceDirectoryTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            ShowInputError("请选择发布目录。");
            return null;
        }

        string sourceDirectory;
        try
        {
            sourceDirectory = ReleaseDirectoryValidator.Validate(sourceText);
        }
        catch (Exception exception)
        {
            ShowInputError(exception.Message);
            return null;
        }

        SourceDirectoryTextBox.Text = sourceDirectory;

        var packVersion = PackVersionTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(packVersion))
        {
            ShowInputError("请填写版本号。");
            PackVersionTextBox.Focus();
            return null;
        }

        var outputText = OutputManifestPathTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(outputText))
        {
            outputText = Path.Combine(sourceDirectory, "manifest.json");
        }

        string outputManifestPath;
        try
        {
            outputManifestPath = Path.GetFullPath(outputText);
        }
        catch (Exception exception)
        {
            ShowInputError("输出 manifest 路径无效：" + exception.Message);
            return null;
        }

        if (Directory.Exists(outputManifestPath))
        {
            ShowInputError("输出 manifest 路径是一个目录，请选择文件路径。");
            return null;
        }

        if (requireExistingManifest && !File.Exists(outputManifestPath))
        {
            ShowInputError($"manifest 文件不存在：{outputManifestPath}");
            return null;
        }

        OutputManifestPathTextBox.Text = outputManifestPath;

        var excludePatterns = ExcludePatternsTextBox.Text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

        return new InputSnapshot(sourceDirectory, packVersion, outputManifestPath, excludePatterns);
    }

    private bool ConfirmIfLikelyGameDirectory(string sourceDirectory)
    {
        if (!ReleaseDirectoryValidator.LooksLikeGameDirectory(sourceDirectory))
        {
            return true;
        }

        var answer = MessageBox.Show(
            this,
            "这个目录看起来像 Minecraft 游戏目录本身（例如名为 .minecraft，或包含 versions/libraries/assets/runtime）。\n\n" +
            "发布目录必须是专门准备的副本，否则会把启动器文件、本体文件和玩家状态分发出去。\n\n" +
            "仍要在这个目录上生成 manifest 吗？",
            "疑似游戏目录",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return answer == MessageBoxResult.Yes;
    }

    private bool ConfirmOutputOverwriteIfNotManifest(string outputManifestPath)
    {
        if (!File.Exists(outputManifestPath))
        {
            return true;
        }

        try
        {
            var bytes = File.ReadAllBytes(outputManifestPath);
            ManifestJson.Deserialize(bytes);
            return true;
        }
        catch
        {
            // 不是一份可解析的旧 manifest；防止误把发布内容文件选成输出路径。
        }

        var answer = MessageBox.Show(
            this,
            $"输出文件已存在，但不是一个有效的 manifest：\n\n{outputManifestPath}\n\n" +
            "继续会覆盖该文件。确定要这样做吗？",
            "确认覆盖输出文件",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return answer == MessageBoxResult.Yes;
    }

    private void OnScanProgress(ScanProgress progress)
    {
        if (!_isBusy || _ignoreProgress)
        {
            return;
        }

        StatusText.Foreground = NeutralStatusBrush;

        switch (progress.Phase)
        {
            case ScanPhase.Enumerating:
            case ScanPhase.Writing:
                WorkProgress.IsIndeterminate = true;
                StatusText.Text = progress.Message;
                break;

            case ScanPhase.Hashing:
                WorkProgress.IsIndeterminate = false;
                if (progress.Total > 0)
                {
                    WorkProgress.Maximum = progress.Total;
                    WorkProgress.Value = Math.Min(progress.Completed, progress.Total);
                    StatusText.Text = $"{progress.Message}（{progress.Completed}/{progress.Total}）";
                }
                else
                {
                    StatusText.Text = progress.Message;
                }

                break;

            case ScanPhase.Completed:
                WorkProgress.IsIndeterminate = false;
                if (progress.Total > 0)
                {
                    WorkProgress.Maximum = progress.Total;
                    WorkProgress.Value = Math.Min(progress.Completed, progress.Total);
                }

                StatusText.Text = progress.Message;
                break;
        }
    }

    private void AppendLog(string message)
    {
        if (LogTextBox.Text.Length > 250_000)
        {
            LogTextBox.Clear();
        }

        LogTextBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        LogTextBox.ScrollToEnd();
    }

    private static string CategoryFor(VerifyIssueKind kind)
    {
        return kind switch
        {
            VerifyIssueKind.MissingOnDisk => "清单有，磁盘无",
            VerifyIssueKind.HashMismatch => "哈希不一致",
            VerifyIssueKind.DiskOnlyUnexpected => "磁盘有，清单无（未排除）",
            VerifyIssueKind.DiskOnlyExcluded => "磁盘有，清单无（已排除）",
            VerifyIssueKind.ManifestNowExcluded => "清单文件被排除规则命中",
            _ => kind.ToString(),
        };
    }

    private void SaveSettingsSilently()
    {
        try
        {
            SaveSettings();
        }
        catch (Exception exception)
        {
            AppendLog("无法保存界面设置：" + exception.Message);
        }
    }

    private void SaveSettings()
    {
        new PackManSettings
        {
            SourceDirectory = SourceDirectoryTextBox.Text.Trim(),
            PackVersion = PackVersionTextBox.Text.Trim(),
            OutputManifestPath = OutputManifestPathTextBox.Text.Trim(),
            ExcludePatterns = ExcludePatternsTextBox.Text,
        }.Save();
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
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

    private static string FormatElapsed(TimeSpan elapsed)
    {
        return elapsed.TotalSeconds < 1
            ? $"{elapsed.TotalMilliseconds:0} ms"
            : $"{elapsed.TotalSeconds:0.##} s";
    }

    private void ShowInputError(string message)
    {
        MessageBox.Show(
            this,
            message,
            "请检查输入",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private static Brush CreateBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private sealed class ScanProgressReporter : IProgress<ScanProgress>
    {
        private readonly Dispatcher _dispatcher;
        private readonly Action<ScanProgress> _uiAction;
        private readonly object _sync = new();
        private ScanProgress? _pending;
        private bool _scheduled;

        public ScanProgressReporter(Dispatcher dispatcher, Action<ScanProgress> uiAction)
        {
            _dispatcher = dispatcher;
            _uiAction = uiAction;
        }

        public void Report(ScanProgress value)
        {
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
        }

        private void FlushLatest()
        {
            ScanProgress? value;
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
