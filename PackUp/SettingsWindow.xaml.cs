using System.IO;
using System.Windows;
using McPack.Core.Client;
using Microsoft.Win32;

namespace PackUp;

public partial class SettingsWindow : Window
{
    private readonly PackUpSettingsStore _settingsStore;
    private readonly string _installDirectory;

    public SettingsWindow(
        string settingsFilePath,
        string installDirectory,
        string? currentManifestUrl,
        string? currentTargetDirectory,
        string? initialMessage = null)
    {
        InitializeComponent();

        _settingsStore = new PackUpSettingsStore(settingsFilePath);
        _installDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));

        ManifestUrlTextBox.Text = currentManifestUrl ?? string.Empty;
        TargetDirectoryTextBox.Text = string.IsNullOrWhiteSpace(currentTargetDirectory)
            ? _installDirectory
            : currentTargetDirectory;
        ConfigPathText.Text = _settingsStore.FilePath;

        if (!string.IsNullOrWhiteSpace(initialMessage))
        {
            ShowMessage(initialMessage);
        }

        Loaded += (_, _) =>
        {
            ManifestUrlTextBox.Focus();
            ManifestUrlTextBox.SelectAll();
        };
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!PackUpSettingsStore.TryParseManifestUrl(
                ManifestUrlTextBox.Text,
                out _,
                out var validationError))
        {
            ShowMessage(validationError ?? "manifest 地址不合法。");
            ManifestUrlTextBox.Focus();
            return;
        }

        if (!PackUpSettingsStore.TryNormalizeTargetDirectory(
                TargetDirectoryTextBox.Text,
                _installDirectory,
                out var storedTarget,
                out _,
                out var targetError))
        {
            ShowMessage(targetError ?? "目标目录不合法。");
            TargetDirectoryTextBox.Focus();
            return;
        }

        try
        {
            _settingsStore.Save(new PackUpSettings
            {
                ManifestUrl = ManifestUrlTextBox.Text.Trim(),
                TargetDirectory = storedTarget!,
            });

            // 空值代表默认工作目录；界面上仍显示完整路径，避免玩家困惑。
            TargetDirectoryTextBox.Text = string.IsNullOrEmpty(storedTarget)
                ? _installDirectory
                : storedTarget;
            DialogResult = true;
        }
        catch (Exception exception)
        {
            ShowMessage("保存失败：" + exception.Message);
        }
    }

    private void BrowseTargetButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "选择目标游戏目录",
                Multiselect = false,
            };

            var current = TargetDirectoryTextBox.Text.Trim();
            if (Directory.Exists(current))
            {
                dialog.InitialDirectory = Path.GetFullPath(current);
            }
            else if (Directory.Exists(_installDirectory))
            {
                dialog.InitialDirectory = _installDirectory;
            }

            if (dialog.ShowDialog(this) == true)
            {
                TargetDirectoryTextBox.Text = dialog.FolderName;
            }
        }
        catch (Exception exception)
        {
            ShowMessage("无法打开目录选择器：" + exception.Message);
        }
    }

    private void ShowMessage(string message)
    {
        MessageText.Text = message;
        MessagePanel.Visibility = Visibility.Visible;
    }
}
