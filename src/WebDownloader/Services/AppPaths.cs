using System;
using System.IO;
using System.Runtime.InteropServices;

namespace WebDownloader.Services;

/// <summary>
/// Where the app keeps its data. The installer writes the user's choices to webdownloader.ini next to the exe:
/// <code>
/// [Paths]
/// DataDirectory=D:\Apps\WebDownloader\Data
/// DownloadDirectory=E:\Downloads
/// </code>
/// Without the ini (e.g. running from a build folder) it falls back to %LOCALAPPDATA%\WebDownloader.
/// </summary>
public sealed class AppPaths
{
    public const string IniFileName = "webdownloader.ini";

    public required string DataDirectory { get; init; }
    public required string DefaultDownloadDirectory { get; init; }
    public string? IniPath { get; init; }
    /// <summary>The downloads folder chosen in the installer, if any.</summary>
    public string? IniDownloadDirectory { get; init; }

    public string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public string StateFile => Path.Combine(DataDirectory, "downloads.json");
    public string LogDirectory => Path.Combine(DataDirectory, "logs");

    public static AppPaths Load()
    {
        string? data = null, downloads = null;
        var ini = Path.Combine(AppContext.BaseDirectory, IniFileName);
        if (File.Exists(ini))
        {
            try
            {
                foreach (var raw in File.ReadAllLines(ini))
                {
                    var line = raw.Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || line.StartsWith(';') || line.StartsWith('[')) continue;
                    var key = line[..eq].Trim();
                    var value = Environment.ExpandEnvironmentVariables(line[(eq + 1)..].Trim().Trim('"'));
                    if (value.Length == 0) continue;
                    if (key.Equals("DataDirectory", StringComparison.OrdinalIgnoreCase)) data = value;
                    else if (key.Equals("DownloadDirectory", StringComparison.OrdinalIgnoreCase)) downloads = value;
                }
            }
            catch { /* unreadable ini → defaults */ }
        }

        var iniDownloads = downloads;
        data ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WebDownloader");
        downloads ??= KnownDownloadsFolder();
        Directory.CreateDirectory(data);
        return new AppPaths
        {
            DataDirectory = data,
            DefaultDownloadDirectory = downloads,
            IniDownloadDirectory = iniDownloads,
            IniPath = File.Exists(ini) ? ini : null,
        };
    }

    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);

    public static string KnownDownloadsFolder()
    {
        try
        {
            if (SHGetKnownFolderPath(DownloadsFolderId, 0, IntPtr.Zero, out var ptr) == 0)
            {
                try { return Marshal.PtrToStringUni(ptr)!; }
                finally { Marshal.FreeCoTaskMem(ptr); }
            }
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }
}
