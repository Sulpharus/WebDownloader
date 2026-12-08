using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Shell;
using System.Windows.Threading;
using WebDownloader.Core;
using WebDownloader.Services;
using WebDownloader.Views;

namespace WebDownloader;

public partial class MainWindow : Window
{
    private static readonly Regex UrlPattern = new(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ObservableCollection<DownloadViewModel> _rows = new();
    private readonly Dictionary<Guid, DownloadViewModel> _byId = new();
    private readonly ListCollectionView _view;
    private readonly DispatcherTimer _timer;
    private ClipboardMonitor? _clipboard;
    private AddDownloadWindow? _addWindow;
    private string _filter = "All";
    private bool _exiting;
    private bool _trayHintShown;

    public MainWindow()
    {
        InitializeComponent();
        Shell.UseDarkTitleBar(this);

        Width = Math.Max(MinWidth, App.Settings.WindowWidth);
        Height = Math.Max(MinHeight, App.Settings.WindowHeight);

        foreach (var item in App.Manager.Items.OrderByDescending(i => i.AddedUtc)) AddRow(item, atTop: false);
        App.Manager.ItemAdded += item => Dispatcher.BeginInvoke(() => AddRow(item, atTop: true));
        App.Manager.ItemRemoved += item => Dispatcher.BeginInvoke(() => RemoveRow(item));

        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => Matches((DownloadViewModel)o);
        _view.IsLiveFiltering = true;
        _view.LiveFilteringProperties.Add(nameof(DownloadViewModel.State));
        List.ItemsSource = _view;

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) =>
        {
            try { Tick(); }
            catch (Exception ex) { Log.Error("Refresh failed", ex); } // never a dialog per tick
        }, Dispatcher);
        _timer.Start();

        PreviewKeyDown += OnPreviewKeyDown;
        Drop += OnDrop;
        DragOver += OnDragOver;
        Closing += OnClosing;

        ApplySettings();
        Tick();
    }

    // ------------------------------------------------------------------ rows

    private void AddRow(DownloadItem item, bool atTop)
    {
        if (_byId.ContainsKey(item.Id)) return;
        var vm = new DownloadViewModel(item);
        _byId[item.Id] = vm;
        if (atTop) _rows.Insert(0, vm); else _rows.Add(vm);
    }

    private void RemoveRow(DownloadItem item)
    {
        if (_byId.Remove(item.Id, out var vm)) _rows.Remove(vm);
    }

    private bool Matches(DownloadViewModel vm) => _filter switch
    {
        "Active" => vm.State is DownloadStatus.Downloading or DownloadStatus.Queued or DownloadStatus.Paused or DownloadStatus.Waiting,
        "Completed" => vm.State == DownloadStatus.Completed,
        "Failed" => vm.State == DownloadStatus.Failed,
        _ => true,
    };

    private List<DownloadViewModel> Selected => List.SelectedItems.Cast<DownloadViewModel>().ToList();

    // ------------------------------------------------------------------ periodic refresh

    private void Tick()
    {
        var items = App.Manager.Items;
        int downloading = 0, queued = 0, done = 0, failed = 0, waiting = 0;
        long activeDone = 0, activeTotal = 0;
        foreach (var i in items)
        {
            switch (i.Status)
            {
                case DownloadStatus.Downloading:
                    downloading++;
                    if (i.TotalBytes > 0) { activeDone += i.DownloadedBytes; activeTotal += i.TotalBytes; }
                    break;
                case DownloadStatus.Queued: queued++; break;
                case DownloadStatus.Completed: done++; break;
                case DownloadStatus.Failed: failed++; break;
                case DownloadStatus.Waiting: waiting++; break;
            }
        }
        double speed = App.Manager.TotalBytesPerSecond;

        // Sleep would cut every connection; hold it off while there is work (queued/waiting included).
        Shell.KeepSystemAwake(App.Settings.PreventSleep && downloading + queued + waiting > 0);

        // Hidden in the tray: tick 4x less often; only the tooltip and taskbar need updating.
        var interval = TimeSpan.FromMilliseconds(IsVisible ? 500 : 2000);
        if (_timer.Interval != interval) _timer.Interval = interval;

        App.Tray.SetTooltip(downloading > 0
            ? $"WebDownloader — {downloading} active, {Format.Speed(speed)}"
            : "WebDownloader — idle");

        // Skip all per-row work while nobody can see it.
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            UpdateTaskbar(downloading, activeDone, activeTotal);
            return;
        }

        foreach (var row in _rows) row.Refresh();
        EmptyState.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var parts = new List<string>();
        if (downloading > 0) parts.Add($"↓ {Format.Speed(speed)}  ·  {downloading} downloading");
        if (waiting > 0) parts.Add($"{waiting} waiting to reconnect");
        if (queued > 0) parts.Add($"{queued} queued");
        if (done > 0) parts.Add($"{done} completed");
        if (failed > 0) parts.Add($"{failed} failed");
        StatusText.Text = parts.Count > 0 ? string.Join("  ·  ", parts) : "Ready";
        LimitText.Text = App.Settings.SpeedLimitKBps > 0 ? $"Speed limit {Format.Bytes(App.Settings.SpeedLimitKBps * 1024.0)}/s" : "";

        UpdateTaskbar(downloading, activeDone, activeTotal);
        UpdateCommandStates();
    }

    private void UpdateTaskbar(int downloading, long done, long total)
    {
        if (downloading == 0) Taskbar.ProgressState = TaskbarItemProgressState.None;
        else if (total <= 0) Taskbar.ProgressState = TaskbarItemProgressState.Indeterminate;
        else
        {
            Taskbar.ProgressState = TaskbarItemProgressState.Normal;
            Taskbar.ProgressValue = (double)done / total;
        }
    }

    private void UpdateCommandStates()
    {
        var sel = Selected;
        ResumeButton.IsEnabled = sel.Any(CanResume);
        PauseButton.IsEnabled = sel.Any(CanPause);
        RemoveButton.IsEnabled = sel.Count > 0;
    }

    private static bool CanResume(DownloadViewModel vm) => vm.Item.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Waiting;
    private static bool CanPause(DownloadViewModel vm) => vm.Item.Status is DownloadStatus.Downloading or DownloadStatus.Queued or DownloadStatus.Waiting;

    // ------------------------------------------------------------------ add

    /// <summary>Browser context (cookies, user agent) for links in the open add dialog, keyed by URL.</summary>
    private readonly Dictionary<string, LinkContext> _linkContext = new(StringComparer.Ordinal);

    public void ShowAddDialog(IEnumerable<string> urls, string? referer = null, IReadOnlyDictionary<string, LinkContext>? context = null)
    {
        var list = urls.ToList();
        if (context is not null) foreach (var (url, ctx) in context) _linkContext[url] = ctx;
        if (_addWindow is { IsLoaded: true })
        {
            _addWindow.AppendUrls(list);
            _addWindow.Activate();
            return;
        }

        _addWindow = new AddDownloadWindow(list, App.Settings.DownloadDirectory, App.Settings.ConnectionsPerDownload, referer);
        if (IsVisible && WindowState != WindowState.Minimized) _addWindow.Owner = this;
        else _addWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        BringToFront(_addWindow);

        if (_addWindow.ShowDialog() == true)
        {
            var r = _addWindow.Result!;
            var errors = new List<string>();
            foreach (var url in r.Urls)
            {
                try
                {
                    _linkContext.TryGetValue(url, out var ctx);
                    App.Manager.Add(url, r.Directory, new AddOptions
                    {
                        FileName = r.Urls.Count == 1 ? r.FileName : null,
                        Connections = r.Connections,
                        Referer = r.Referer ?? ctx?.Referer,
                        Cookie = r.Cookie ?? ctx?.Cookie,
                        UserAgent = ctx?.UserAgent,
                        ExpectedSha256 = r.Sha256,
                        Start = r.StartNow,
                    });
                }
                catch (ArgumentException ex) { errors.Add(ex.Message); }
            }
            if (errors.Count > 0) MessageBox.Show(this, string.Join("\n", errors), "Some links were skipped");
        }
        _addWindow = null;
        _linkContext.Clear();
    }

    /// <summary>Adds links from the browser straight to the queue (extension set to not ask).</summary>
    public void AddDirect(IEnumerable<string> urls, IReadOnlyDictionary<string, LinkContext> context)
    {
        foreach (var url in urls)
        {
            context.TryGetValue(url, out var ctx);
            try
            {
                var item = App.Manager.Add(url, App.Settings.DownloadDirectory, new AddOptions
                {
                    Connections = App.Settings.ConnectionsPerDownload,
                    Referer = ctx?.Referer,
                    Cookie = ctx?.Cookie,
                    UserAgent = ctx?.UserAgent,
                });
                if (App.Settings.ShowNotifications) App.Tray.Notify("Download added", item.FileName ?? url, onClick: ShowFromTray);
            }
            catch (ArgumentException ex) { Log.Error($"Browser link rejected: {url}", ex); }
        }
    }

    /// <summary>
    /// Windows won't let a background app steal focus; briefly topmost at least puts the dialog above the browser
    /// when a link arrives from the extension.
    /// </summary>
    private static void BringToFront(Window w) => w.ContentRendered += (_, _) =>
    {
        w.Topmost = true;
        w.Activate();
        w.Topmost = false;
    };

    private void OnAdd(object sender, RoutedEventArgs e) => ShowAddDialog(Array.Empty<string>());

    // ------------------------------------------------------------------ scan & library

    /// <summary>Opens the page scanner; chosen links go to the add dialog with the page as Referer.</summary>
    public void ShowScanWindow(string? url = null, Window? owner = null) =>
        OpenScan(new ScanWindow(url ?? ClipboardUrl(), scanNow: url is not null), owner, contextFor: null);

    /// <summary>Links the browser extension collected from a rendered page.</summary>
    public void ShowScanWindow(ScanResult preset, Func<string, LinkContext> contextFor) =>
        OpenScan(new ScanWindow(preset), owner: null, contextFor);

    private void OpenScan(ScanWindow scan, Window? owner, Func<string, LinkContext>? contextFor)
    {
        owner ??= IsVisible && WindowState != WindowState.Minimized ? this : null;
        if (owner is not null) scan.Owner = owner;
        else scan.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        BringToFront(scan);
        if (scan.ShowDialog() != true) return;
        var context = contextFor is null ? null : scan.SelectedUrls.Distinct().ToDictionary(u => u, contextFor);
        ShowAddDialog(scan.SelectedUrls, scan.Referer, context);
    }

    private static string? ClipboardUrl()
    {
        try { return Clipboard.ContainsText() ? ExtractUrls(Clipboard.GetText()).FirstOrDefault() : null; }
        catch { return null; }
    }

    private LibraryWindow? _library;

    private void OnScanPage(object sender, RoutedEventArgs e) => ShowScanWindow();

    private void OnLibrary(object sender, RoutedEventArgs e)
    {
        if (_library is { IsLoaded: true }) { _library.Activate(); return; }
        _library = new LibraryWindow(Library.Load(App.Paths.DataDirectory),
            download: entry => ShowAddDialog(new[] { entry.Url }),
            scan: entry => ShowScanWindow(entry.Url, _library)) { Owner = this };
        _library.Closed += (_, _) => _library = null;
        _library.Show();
    }

    private static List<string> ExtractUrls(string? text) =>
        text is null ? new() : UrlPattern.Matches(text).Select(m => m.Value.TrimEnd('.', ',', ')', ';')).Distinct().ToList();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && e.OriginalSource is not TextBox)
        {
            string? text = null;
            try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch { }
            var urls = ExtractUrls(text);
            if (urls.Count > 0)
            {
                ShowAddDialog(urls);
                e.Handled = true;
            }
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        var text = e.Data.GetData(DataFormats.UnicodeText) as string ?? e.Data.GetData(DataFormats.Text) as string;
        var urls = ExtractUrls(text);
        if (urls.Count > 0) ShowAddDialog(urls);
    }

    // ------------------------------------------------------------------ row commands

    private void OnResume(object sender, RoutedEventArgs e)
    {
        foreach (var vm in Selected.Where(CanResume)) App.Manager.Resume(vm.Item);
        Tick();
    }

    private void OnPause(object sender, RoutedEventArgs e)
    {
        foreach (var vm in Selected.Where(CanPause)) App.Manager.Pause(vm.Item);
        Tick();
    }

    private void OnResumeAll(object sender, RoutedEventArgs e)
    {
        foreach (var i in App.Manager.Items.Where(i => i.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Waiting)) App.Manager.Resume(i);
        Tick();
    }

    private void OnPauseAll(object sender, RoutedEventArgs e)
    {
        App.Manager.PauseAll();
        Tick();
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel.Count == 0) return;

        bool anyCompleted = sel.Any(v => v.Item.Status == DownloadStatus.Completed && File.Exists(v.Item.FullPath));
        bool anyUnfinished = sel.Any(v => v.Item.Status != DownloadStatus.Completed && v.Item.DownloadedBytes > 0);
        bool deleteFiles = false;

        var what = sel.Count == 1 ? $"\"{sel[0].Name}\"" : $"{sel.Count} downloads";
        if (anyCompleted)
        {
            var answer = MessageBox.Show(this,
                $"Remove {what} from the list?\n\nYes — also move the downloaded file(s) to the Recycle Bin\nNo — keep the file(s) on disk",
                "Remove", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer == MessageBoxResult.Cancel) return;
            deleteFiles = answer == MessageBoxResult.Yes;
        }
        else if (anyUnfinished)
        {
            var answer = MessageBox.Show(this,
                $"Remove {what}? Partially downloaded data will be deleted.",
                "Remove", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;
        }

        foreach (var vm in sel)
        {
            var path = vm.Item.Status == DownloadStatus.Completed ? vm.Item.FullPath : null;
            await App.Manager.RemoveAsync(vm.Item);
            if (deleteFiles && path is not null) Shell.Recycle(path);
        }
    }

    private void OnClearCompleted(object sender, RoutedEventArgs e)
    {
        foreach (var item in App.Manager.Items.Where(i => i.Status == DownloadStatus.Completed))
            _ = App.Manager.RemoveAsync(item);
    }

    private async void OnRestart(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel.Count == 0) return;
        if (MessageBox.Show(this, "Discard progress and download again from the beginning?", "Restart",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        foreach (var vm in sel) await App.Manager.RestartAsync(vm.Item);
    }

    private async void OnUpdateUrl(object sender, RoutedEventArgs e)
    {
        if (Selected.FirstOrDefault() is not { } vm) return;
        var dialog = new InputDialog("Update URL",
            "Paste a fresh link to the same file. Progress is kept; if the server delivers a different file, the download restarts.",
            vm.Item.Url) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try { await App.Manager.UpdateUrlAsync(vm.Item, dialog.Value); }
        catch (ArgumentException ex) { MessageBox.Show(this, ex.Message, "Update URL"); }
    }

    private void OnCopyUrl(object sender, RoutedEventArgs e)
    {
        var urls = string.Join(Environment.NewLine, Selected.Select(v => v.Item.Url));
        if (urls.Length > 0) try { Clipboard.SetText(urls); } catch { }
    }

    private void OnOpenFile(object sender, RoutedEventArgs e)
    {
        if (Selected.FirstOrDefault() is { Item: { Status: DownloadStatus.Completed, FullPath: { } path } }) Shell.Open(path);
    }

    private void OnReveal(object sender, RoutedEventArgs e)
    {
        if (Selected.FirstOrDefault() is not { } vm) return;
        var item = vm.Item;
        if (item.Status == DownloadStatus.Completed && item.FullPath is { } full) Shell.Reveal(full);
        else if (item.PartPath is { } part && File.Exists(part)) Shell.Reveal(part);
        else Shell.OpenFolder(item.Directory);
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Selected.FirstOrDefault() is not { } vm) return;
        if (vm.Item.Status == DownloadStatus.Completed) OnOpenFile(sender, e);
        else if (CanResume(vm)) App.Manager.Resume(vm.Item);
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Delete:
                OnRemove(sender, e);
                e.Handled = true;
                break;
            case Key.Enter:
                OnOpenFile(sender, e);
                e.Handled = true;
                break;
            case Key.Space:
                var sel = Selected;
                if (sel.Any(CanPause)) OnPause(sender, e); else OnResume(sender, e);
                e.Handled = true;
                break;
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateCommandStates();

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var sel = Selected;
        if (sel.Count == 0) { e.Handled = true; return; }
        MenuOpen.IsEnabled = sel[0].Item.Status == DownloadStatus.Completed;
        MenuResume.IsEnabled = sel.Any(CanResume);
        MenuPause.IsEnabled = sel.Any(CanPause);
        MenuUpdateUrl.IsEnabled = sel.Count == 1 && sel[0].Item.Status != DownloadStatus.Completed;
    }

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        _filter = (string)((RadioButton)sender).Tag;
        _view?.Refresh();
    }

    // ------------------------------------------------------------------ settings / window

    private void OnOpenDownloads(object sender, RoutedEventArgs e) => Shell.OpenFolder(App.Settings.DownloadDirectory);

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(App.Settings, App.Paths) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        App.Settings.Save();
        App.Settings.ApplyTo(App.Manager);
        Shell.SetStartWithWindows(App.Settings.StartWithWindows);
        ApplySettings();
        Tick();
    }

    private void ApplySettings()
    {
        if (App.Settings.MonitorClipboard && _clipboard is null)
        {
            _clipboard = new ClipboardMonitor(this);
            _clipboard.LinkCopied += url => Dispatcher.BeginInvoke(() => ShowAddDialog(new[] { url }));
        }
        else if (!App.Settings.MonitorClipboard && _clipboard is not null)
        {
            _clipboard.Dispose();
            _clipboard = null;
        }
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Tick();
    }

    public void SaveWindowState()
    {
        if (WindowState == WindowState.Normal && ActualWidth > 0)
        {
            App.Settings.WindowWidth = ActualWidth;
            App.Settings.WindowHeight = ActualHeight;
        }
    }

    public void PrepareForExit()
    {
        _exiting = true;
        _timer.Stop();
        Shell.KeepSystemAwake(false);
        _clipboard?.Dispose();
        _clipboard = null;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;
        SaveWindowState();
        e.Cancel = true;

        if (!App.Settings.CloseToTray)
        {
            ((App)Application.Current).ExitApp();
            return;
        }

        Hide();
        Dispatcher.BeginInvoke(Shell.TrimMemory, DispatcherPriority.ApplicationIdle);
        if (!_trayHintShown && App.Manager.Items.Any(i => i.Status is DownloadStatus.Downloading or DownloadStatus.Queued))
        {
            _trayHintShown = true;
            App.Tray.Notify("Still downloading", "WebDownloader keeps running in the notification area. Right-click the icon to exit.");
        }
    }
}
