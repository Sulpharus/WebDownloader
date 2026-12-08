using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WebDownloader.Services;

/// <summary>Raises <see cref="LinkCopied"/> when a link to a downloadable-looking file is copied anywhere.</summary>
public sealed class ClipboardMonitor : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".xz", ".bz2", ".zst",
        ".exe", ".msi", ".msix", ".appx", ".iso", ".img", ".bin", ".dmg", ".apk", ".deb", ".rpm", ".jar",
        ".mp4", ".mkv", ".avi", ".mov", ".webm", ".wmv", ".flv", ".m4v",
        ".mp3", ".flac", ".wav", ".m4a", ".ogg", ".opus", ".aac",
        ".pdf", ".epub", ".docx", ".xlsx", ".pptx", ".psd", ".safetensors", ".gguf", ".ckpt", ".pth",
    };

    private readonly HwndSource _source;
    private readonly IntPtr _hwnd;
    private string? _last;

    public event Action<string>? LinkCopied;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    public ClipboardMonitor(Window window)
    {
        _hwnd = new WindowInteropHelper(window).EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source.AddHook(WndProc);
        AddClipboardFormatListener(_hwnd);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE) OnClipboardChanged();
        return IntPtr.Zero;
    }

    private void OnClipboardChanged()
    {
        string text;
        try
        {
            if (!Clipboard.ContainsText()) return;
            text = Clipboard.GetText().Trim();
        }
        catch (Exception) { return; } // clipboard is locked by another app

        if (text.Length is 0 or > 4096 || text.Contains('\n') || text.Contains(' ')) return;
        if (!LooksLikeDownload(text) || text == _last) return;
        _last = text;
        LinkCopied?.Invoke(text);
    }

    public static bool LooksLikeDownload(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && Extensions.Contains(Path.GetExtension(uri.AbsolutePath));

    public void Dispose()
    {
        RemoveClipboardFormatListener(_hwnd);
        _source.RemoveHook(WndProc);
    }
}
