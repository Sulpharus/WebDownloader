using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace WebDownloader.Services;

/// <summary>
/// Notification-area icon on raw Shell_NotifyIcon, so the app doesn't load WinForms and System.Drawing
/// just for this. Uses the app's own dark WPF context menu and re-adds itself if Explorer restarts.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_USER = 0x0400;
    private const int CallbackMessage = WM_USER + 77;
    private const int NIN_SELECT = WM_USER;
    private const int NIN_KEYSELECT = WM_USER + 1;
    private const int NIN_BALLOONUSERCLICK = WM_USER + 5;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const int NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    private const int NIIF_INFO = 0x01, NIIF_ERROR = 0x03;
    private const int NOTIFYICON_VERSION_4 = 4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(int message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessageW(string message);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, int type, int cx, int cy, int flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ExtractIconExW(string file, int index, IntPtr[]? large, IntPtr[]? small, int count);

    // A plain Win32 window, *not* a WPF HwndSource: an HwndSource spins up WPF's render thread and
    // DirectX device (~15 MB) even though this window never draws anything.
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public int cbSize;
        public int style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassEx wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    private readonly WndProcDelegate _wndProc; // kept alive: native code holds a pointer to it
    private readonly IntPtr _hwnd;
    private readonly int _taskbarCreated;
    private ContextMenu? _menu;
    private readonly Action _add, _pauseAll, _resumeAll, _exit;
    private readonly Action _show;
    private IntPtr _icon;
    private string _tooltip = "WebDownloader";
    private Action? _balloonClick;
    private bool _disposed;

    public TrayIcon(Action show, Action add, Action pauseAll, Action resumeAll, Action exit)
    {
        _show = show;
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated"); // before the window: messages arrive during creation
        // Invisible top-level window (not message-only: those miss Explorer's TaskbarCreated broadcast).
        _wndProc = WndProc;
        var hInstance = GetModuleHandleW(null);
        var wc = new WndClassEx
        {
            cbSize = Marshal.SizeOf<WndClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = "WebDownloaderTray",
        };
        RegisterClassExW(ref wc);
        _hwnd = CreateWindowExW(0, "WebDownloaderTray", "WebDownloader", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
        _icon = LoadIcon();

        (_add, _pauseAll, _resumeAll, _exit) = (add, pauseAll, resumeAll, exit);
        AddToTray();
    }

    /// <summary>Built on first right-click: most sessions never open it, so don't pay for it at startup.</summary>
    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        void Add(string header, Action action, bool bold = false)
        {
            var item = new MenuItem { Header = header };
            if (bold) item.FontWeight = FontWeights.SemiBold;
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        void Separator() => menu.Items.Add(new Separator { Style = (Style)Application.Current.FindResource("MenuSeparator") });

        Add("Open WebDownloader", _show, bold: true);
        Add("Add download…", _add);
        Separator();
        Add("Resume all", _resumeAll);
        Add("Pause all", _pauseAll);
        Separator();
        Add("Exit", _exit);
        return menu;
    }

    private static IntPtr LoadIcon()
    {
        int size = GetSystemMetrics(49 /* SM_CXSMICON */);
        var ico = Path.Combine(AppContext.BaseDirectory, "app.ico");
        if (File.Exists(ico))
        {
            var h = LoadImageW(IntPtr.Zero, ico, 1 /* IMAGE_ICON */, size, size, 0x10 /* LR_LOADFROMFILE */);
            if (h != IntPtr.Zero) return h;
        }
        var small = new IntPtr[1];
        ExtractIconExW(Environment.ProcessPath ?? "", 0, null, small, 1);
        return small[0];
    }

    private NotifyIconData NewData(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = _tooltip,
        szInfo = "",
        szInfoTitle = "",
    };

    private void AddToTray()
    {
        var data = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIconW(NIM_ADD, ref data);
        data.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIconW(NIM_SETVERSION, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == _taskbarCreated && _taskbarCreated != 0 && !_disposed)
            {
                AddToTray(); // Explorer restarted and forgot every icon
            }
            else if (msg == CallbackMessage)
            {
                switch ((int)(lParam.ToInt64() & 0xFFFF))
                {
                    case NIN_SELECT:
                    case NIN_KEYSELECT:
                        _show();
                        break;
                    case WM_CONTEXTMENU:
                        SetForegroundWindow(_hwnd); // lets the menu close when clicking elsewhere
                        _menu ??= BuildMenu();
                        _menu.Placement = PlacementMode.MousePoint;
                        _menu.IsOpen = true;
                        break;
                    case NIN_BALLOONUSERCLICK:
                        _balloonClick?.Invoke();
                        break;
                }
                return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            // An exception escaping into native code would kill the process.
            Core.Log.Error("Tray icon callback failed", ex);
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void SetTooltip(string text)
    {
        if (text.Length > 127) text = text[..127];
        if (text == _tooltip || _disposed) return;
        _tooltip = text;
        var data = NewData(NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public void Notify(string title, string text, bool error = false, Action? onClick = null)
    {
        if (_disposed) return;
        _balloonClick = onClick;
        var data = NewData(NIF_INFO);
        data.szInfoTitle = title.Length > 63 ? title[..63] : title;
        data.szInfo = text.Length > 255 ? text[..255] : text;
        data.dwInfoFlags = error ? NIIF_ERROR : NIIF_INFO;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var data = NewData(0);
        Shell_NotifyIconW(NIM_DELETE, ref data);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        DestroyWindow(_hwnd);
    }
}
