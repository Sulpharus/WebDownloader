using System;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using WebDownloader.Services;

namespace WebDownloader.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly AppPaths _paths;

    public SettingsWindow(AppSettings settings, AppPaths paths)
    {
        InitializeComponent();
        Shell.UseDarkTitleBar(this);
        _settings = settings;
        _paths = paths;

        DirBox.Text = settings.DownloadDirectory;
        ConcurrentSlider.Value = settings.MaxConcurrentDownloads;
        ConnSlider.Value = settings.ConnectionsPerDownload;
        LimitBox.Text = settings.SpeedLimitKBps.ToString();
        RetriesBox.Text = settings.MaxRetries.ToString();
        UserAgentBox.Text = settings.UserAgent;
        ResumeBox.IsChecked = settings.ResumeOnStartup;
        AutoRetryBox.IsChecked = settings.AutoRetry;
        SleepBox.IsChecked = settings.PreventSleep;
        TrayBox.IsChecked = settings.CloseToTray;
        NotifyBox.IsChecked = settings.ShowNotifications;
        ClipboardBox.IsChecked = settings.MonitorClipboard;
        StartupBox.IsChecked = settings.StartWithWindows;
        DataBox.Text = paths.DataDirectory;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Default download folder", InitialDirectory = Directory.Exists(DirBox.Text) ? DirBox.Text : null };
        if (dialog.ShowDialog(this) == true) DirBox.Text = dialog.FolderName;
    }

    private void OnOpenData(object sender, RoutedEventArgs e) => Shell.OpenFolder(_paths.DataDirectory);

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var dir = DirBox.Text.Trim();
        if (dir.Length == 0 || !Path.IsPathFullyQualified(dir)) { ShowError("The download folder must be a full path."); return; }
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) { ShowError($"Cannot use that folder: {ex.Message}"); return; }
        if (!int.TryParse(LimitBox.Text.Trim(), out var limit) || limit < 0) { ShowError("Speed limit must be a whole number ≥ 0."); return; }
        if (!int.TryParse(RetriesBox.Text.Trim(), out var retries) || retries < 1 || retries > 1000) { ShowError("Retries must be between 1 and 1000."); return; }

        _settings.DownloadDirectory = dir;
        _settings.MaxConcurrentDownloads = (int)ConcurrentSlider.Value;
        _settings.ConnectionsPerDownload = (int)ConnSlider.Value;
        _settings.SpeedLimitKBps = limit;
        _settings.MaxRetries = retries;
        _settings.UserAgent = UserAgentBox.Text.Trim();
        _settings.ResumeOnStartup = ResumeBox.IsChecked == true;
        _settings.AutoRetry = AutoRetryBox.IsChecked == true;
        _settings.PreventSleep = SleepBox.IsChecked == true;
        _settings.CloseToTray = TrayBox.IsChecked == true;
        _settings.ShowNotifications = NotifyBox.IsChecked == true;
        _settings.MonitorClipboard = ClipboardBox.IsChecked == true;
        _settings.StartWithWindows = StartupBox.IsChecked == true;
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
