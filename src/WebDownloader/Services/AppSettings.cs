using System;
using WebDownloader.Core;

namespace WebDownloader.Services;

public sealed class AppSettings
{
    public string DownloadDirectory { get; set; } = "";
    public int MaxConcurrentDownloads { get; set; } = 3;
    public int ConnectionsPerDownload { get; set; } = 8;
    public int SpeedLimitKBps { get; set; }
    public int MaxRetries { get; set; } = 30;
    public string UserAgent { get; set; } = new EngineOptions().UserAgent;

    public bool ResumeOnStartup { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    public bool MonitorClipboard { get; set; }
    public bool StartWithWindows { get; set; }
    public bool AutoRetry { get; set; } = true;
    public bool PreventSleep { get; set; } = true;

    public double WindowWidth { get; set; } = 1000;
    public double WindowHeight { get; set; } = 560;

    private string _path = "";

    /// <summary>Last download folder seen in the installer's ini, so a changed choice on reinstall wins over the saved setting.</summary>
    public string? InstallerDownloadDirectory { get; set; }

    public static AppSettings Load(string path, AppPaths paths)
    {
        var s = JsonStore.Read<AppSettings>(path) ?? new AppSettings();
        s._path = path;
        if (paths.IniDownloadDirectory is { } fromIni
            && !string.Equals(fromIni, s.InstallerDownloadDirectory, StringComparison.OrdinalIgnoreCase))
        {
            s.DownloadDirectory = fromIni;
            s.InstallerDownloadDirectory = fromIni;
        }
        if (string.IsNullOrWhiteSpace(s.DownloadDirectory)) s.DownloadDirectory = paths.DefaultDownloadDirectory;
        s.StartWithWindows = Shell.IsStartWithWindows();
        s.MaxConcurrentDownloads = Math.Clamp(s.MaxConcurrentDownloads, 1, 20);
        s.ConnectionsPerDownload = Math.Clamp(s.ConnectionsPerDownload, 1, 32);
        s.MaxRetries = Math.Clamp(s.MaxRetries, 1, 1000);
        s.SpeedLimitKBps = Math.Max(0, s.SpeedLimitKBps);
        return s;
    }

    public void Save()
    {
        try { JsonStore.Write(_path, this); }
        catch (Exception ex) { Log.Error("Could not save settings", ex); }
    }

    public void ApplyTo(DownloadManager manager)
    {
        manager.Options.MaxConcurrentDownloads = MaxConcurrentDownloads;
        manager.Options.MaxRetries = MaxRetries;
        manager.Options.AutoRetry = AutoRetry;
        manager.Options.UserAgent = string.IsNullOrWhiteSpace(UserAgent) ? new EngineOptions().UserAgent : UserAgent.Trim();
        manager.Limiter.BytesPerSecond = SpeedLimitKBps * 1024L;
        manager.Reschedule();
    }
}
