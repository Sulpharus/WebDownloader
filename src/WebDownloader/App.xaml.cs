using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using WebDownloader.Branding;
using WebDownloader.Core;
using WebDownloader.Services;

namespace WebDownloader;

public partial class App : Application
{
    public static AppPaths Paths { get; private set; } = null!;
    public static AppSettings Settings { get; private set; } = null!;
    public static DownloadManager Manager { get; private set; } = null!;
    public static TrayIcon Tray { get; private set; } = null!;

    private readonly CancellationTokenSource _lifetime = new();
    private MainWindow _main = null!;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Started by Brave/Chrome/Edge as the extension's native-messaging host: relay and exit, no UI, no mutex.
        if (NativeHost.IsHostLaunch(e.Args))
        {
            Shutdown(NativeHost.Run());
            return;
        }

        if (!SingleInstance.TryAcquire())
        {
            SingleInstance.SendToPrimary(e.Args.Length > 0 ? e.Args : new[] { "--show" });
            Shutdown();
            return;
        }

        Paths = AppPaths.Load();
        Log.Init(Paths.LogDirectory);
        Log.Info($"Starting {typeof(App).Assembly.GetName().Version} data={Paths.DataDirectory}");
        HostRegistration.Ensure();

        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log.Error("Unhandled exception", a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) => { Log.Error("Unobserved task exception", a.Exception); a.SetObserved(); };

        Settings = AppSettings.Load(Paths.SettingsFile, Paths);
        Manager = new DownloadManager(Paths.StateFile);
        Settings.ApplyTo(Manager);
        Manager.ItemCompleted += item => Dispatcher.BeginInvoke(() => OnCompleted(item));
        Manager.ItemFailed += item => Dispatcher.BeginInvoke(() => OnFailed(item));
        Manager.Load(Settings.ResumeOnStartup);

        // Tray first: the main window's refresh timer updates its tooltip.
        Tray = new TrayIcon(
            show: () => _main.ShowFromTray(),
            add: () => _main.ShowAddDialog(Array.Empty<string>()),
            pauseAll: Manager.PauseAll,
            resumeAll: Manager.ResumeAll,
            exit: ExitApp);
        _main = new MainWindow();
        MainWindow = _main;

        // Waking from sleep leaves every socket dead: reconnect right away instead of waiting out timeouts.
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, p) =>
        {
            if (p.Mode == Microsoft.Win32.PowerModes.Resume) Manager.NotifyNetworkChanged();
        };

        if (!e.Args.Contains("--minimized"))
        {
            // Intro animation only for a plain start; links from the browser or --nosplash open straight away.
            bool skipSplash = e.Args.Length > 0;
            SplashWindow.Run(new WebDownloaderLogo(), () => { _main.Show(); _main.Activate(); }, skipSplash);
        }
        else Dispatcher.BeginInvoke(Shell.TrimMemory, DispatcherPriority.ApplicationIdle);

        SingleInstance.Listen(args => Dispatcher.BeginInvoke(() => HandleArgs(args)), _lifetime.Token);
        HandleArgs(e.Args);
    }

    private void HandleArgs(string[] args)
    {
        if (args.Length == 2 && args[0] == ExtensionBridge.Marker)
        {
            ExtensionBridge.Handle(args[1], _main);
            return;
        }
        var urls = args.Where(a => Uri.TryCreate(a, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")).ToArray();
        if (urls.Length > 0) _main.ShowAddDialog(urls);
        else if (args.Contains("--show")) _main.ShowFromTray();
    }

    private void OnCompleted(DownloadItem item)
    {
        if (!Settings.ShowNotifications || item.FullPath is not { } path) return;
        Tray.Notify("Download complete", item.FileName ?? "", onClick: () => Shell.Reveal(path));
    }

    private void OnFailed(DownloadItem item)
    {
        if (!Settings.ShowNotifications) return;
        Tray.Notify("Download failed", $"{item.FileName ?? item.Url}\n{item.Error}", error: true, onClick: () => _main.ShowFromTray());
    }

    public async void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            _lifetime.Cancel();
            _main.SaveWindowState();
            _main.PrepareForExit();
            _main.Hide();
            Tray.Dispose();
            await Manager.ShutdownAsync();
            Settings.Save();
            Manager.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("Error during exit", ex);
        }
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Windows is logging off / shutting down: persist progress synchronously.
        try
        {
            Manager.ShutdownAsync().Wait(TimeSpan.FromSeconds(5));
            Settings.Save();
        }
        catch (Exception ex) { Log.Error("Session ending save failed", ex); }
        base.OnSessionEnding(e);
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("UI exception", e.Exception);
        MessageBox.Show($"Something went wrong, but your downloads are safe.\n\n{e.Exception.Message}",
            "WebDownloader", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
