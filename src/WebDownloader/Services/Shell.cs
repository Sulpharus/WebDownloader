using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using WebDownloader.Core;

namespace WebDownloader.Services;

/// <summary>Small Windows-shell helpers: open/reveal files, recycle bin, autostart, dark title bars.</summary>
public static class Shell
{
    public static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show($"Could not open {path}\n\n{ex.Message}", "WebDownloader"); }
    }

    public static void Reveal(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(Path.GetDirectoryName(path))) Process.Start("explorer.exe", $"\"{Path.GetDirectoryName(path)}\"");
        }
        catch (Exception ex) { Log.Error("Reveal failed", ex); }
    }

    public static void OpenFolder(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start("explorer.exe", $"\"{directory}\"");
        }
        catch (Exception ex) { Log.Error("Open folder failed", ex); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref ShFileOpStruct op);

    /// <summary>Moves a file to the Recycle Bin (no VisualBasic/WinForms dependency).</summary>
    public static void Recycle(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var op = new ShFileOpStruct
            {
                wFunc = 3, // FO_DELETE
                pFrom = Path.GetFullPath(path) + "\0", // list must be double-null terminated
                fFlags = 0x40 | 0x10 | 0x04 | 0x400,   // ALLOWUNDO | NOCONFIRMATION | SILENT | NOERRORUI
            };
            int rc = SHFileOperationW(ref op);
            if (rc != 0) Log.Error($"Recycle of {path} failed with code {rc}");
        }
        catch (Exception ex) { Log.Error($"Could not recycle {path}", ex); }
    }

    // ---------------------------------------------------------------- power

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private static bool _keepingAwake;

    /// <summary>Stops Windows from sleeping (screen may still turn off) while downloads run. Call from the UI thread.</summary>
    public static void KeepSystemAwake(bool awake)
    {
        if (awake == _keepingAwake) return;
        _keepingAwake = awake;
        const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x00000001;
        SetThreadExecutionState(awake ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED : ES_CONTINUOUS);
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    /// <summary>
    /// Hands the UI's memory back to Windows while the app sits in the tray. Pages come back on demand if the
    /// window is reopened; the download engine itself uses very little.
    /// </summary>
    public static void TrimMemory()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: true, compacting: true);
            SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, -1, -1);
        }
        catch { }
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "WebDownloader";

    public static bool IsStartWithWindows()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is not null;
        }
        catch { return false; }
    }

    public static void SetStartWithWindows(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --minimized");
            else if (key.GetValue(RunValue) is not null) key.DeleteValue(RunValue);
        }
        catch (Exception ex) { Log.Error("Could not update autostart", ex); }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Dark caption bar to match the theme (Windows 10 20H1+ / 11; ignored elsewhere).</summary>
    public static void UseDarkTitleBar(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            try
            {
                int on = 1;
                DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20, ref on, sizeof(int));
            }
            catch { }
        };
    }
}
