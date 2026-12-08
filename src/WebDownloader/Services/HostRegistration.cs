using System;
using System.IO;
using Microsoft.Win32;
using WebDownloader.Core;

namespace WebDownloader.Services;

/// <summary>
/// Registers this copy as the browser extension's native-messaging host (per-user, no admin rights).
/// The installer used to be the only place that did this, so a portable copy (e.g. installed by WTU) had a
/// dead extension. Each start points Chrome, Edge and Chromium (Brave reads Chrome's key) at the host
/// manifest next to the running exe; a moved or updated copy fixes its own registration.
/// </summary>
public static class HostRegistration
{
    public const string HostName = "com.webdownloader.host";
    private static readonly string[] Browsers = { @"Software\Google\Chrome", @"Software\Microsoft\Edge", @"Software\Chromium" };

    public static string ManifestPath => Path.Combine(AppContext.BaseDirectory, HostName + ".json");

    public static void Ensure()
    {
        try
        {
            var manifest = ManifestPath;
            if (!File.Exists(manifest)) { Log.Info($"Native host manifest missing next to the exe ({manifest}); extension link not registered."); return; }
            foreach (var browser in Browsers)
            {
                using var key = Registry.CurrentUser.CreateSubKey($@"{browser}\NativeMessagingHosts\{HostName}");
                if (!string.Equals(key.GetValue("") as string, manifest, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue("", manifest);
                    Log.Info($"Registered native host for {browser}: {manifest}");
                }
            }
        }
        catch (Exception ex) { Log.Error("Registering the native-messaging host failed", ex); }
    }
}
