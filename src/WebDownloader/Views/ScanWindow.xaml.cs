using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using WebDownloader.Core;
using WebDownloader.Services;

namespace WebDownloader.Views;

/// <summary>One link found on a scanned page.</summary>
public sealed class FoundLinkRow : INotifyPropertyChanged
{
    public FoundLinkRow(FoundLink link)
    {
        Link = link;
        Source = Uri.TryCreate(link.Url, UriKind.Absolute, out var u) ? u.Host + u.AbsolutePath : link.Url;
    }

    public FoundLink Link { get; }
    public string Url => Link.Url;
    public string Name => Link.Name;
    public bool IsFile => Link.IsFile;
    public string TypeText => Link.IsFile ? Link.Extension.TrimStart('.').ToUpperInvariant() : "page";
    public string Source { get; }

    private bool _isChecked;
    public bool IsChecked { get => _isChecked; set { if (_isChecked != value) { _isChecked = value; Changed(nameof(IsChecked)); } } }

    private string _sizeText = "";
    public string SizeText { get => _sizeText; set { _sizeText = value; Changed(nameof(SizeText)); } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Scans a page for download links (see <see cref="LinkScanner"/>) and lets the user pick which to download.
/// Double-clicking a non-file link scans that page instead, so directory listings can be browsed.
/// </summary>
public partial class ScanWindow : Window
{
    private const int MaxSizeLookups = 200;

    private readonly ObservableCollection<FoundLinkRow> _rows = new();
    private readonly ICollectionView _view;
    private readonly Stack<string> _history = new();
    private CancellationTokenSource? _cts;
    private string? _currentPage;

    /// <summary>Links the user chose, and the page they came from (sent as Referer).</summary>
    public List<string> SelectedUrls { get; } = new();
    public string? Referer { get; private set; }

    /// <summary>Shows links the browser extension already collected from the rendered page (catches script-built links).</summary>
    public ScanWindow(ScanResult preset) : this(preset.PageUri.AbsoluteUri, scanNow: false)
    {
        Loaded += (_, _) =>
        {
            EmptyText.Visibility = Visibility.Collapsed;
            _cts = new CancellationTokenSource();
            Present(preset, _cts.Token);
        };
    }

    public ScanWindow(string? url, bool scanNow)
    {
        InitializeComponent();
        Shell.UseDarkTitleBar(this);

        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => o is FoundLinkRow r && (r.IsFile || AllLinksBox.IsChecked == true) && MatchesFilter(r);
        List.ItemsSource = _view;

        UrlBox.Text = url ?? "";
        Loaded += (_, _) =>
        {
            UrlBox.Focus();
            UrlBox.SelectAll();
            if (scanNow && UrlBox.Text.Length > 0) _ = ScanAsync(UrlBox.Text, pushHistory: false);
        };
        Closed += (_, _) => _cts?.Cancel();
        CommandBindings.Add(new CommandBinding(NavigationCommands.BrowseBack, (_, _) => OnBack(this, null!)));
        InputBindings.Add(new KeyBinding(NavigationCommands.BrowseBack, Key.Left, ModifierKeys.Alt));
    }

    private bool MatchesFilter(FoundLinkRow r)
    {
        var f = FilterBox.Text.Trim();
        return f.Length == 0 || r.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Url.Contains(f, StringComparison.OrdinalIgnoreCase);
    }

    private void OnScan(object sender, RoutedEventArgs e)
    {
        if (_cts is { IsCancellationRequested: false } && ScanButtonText.Text == "Stop") { _cts.Cancel(); return; }
        _ = ScanAsync(UrlBox.Text, pushHistory: true);
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (_history.Count == 0) return;
        var previous = _history.Pop();
        UrlBox.Text = previous;
        _ = ScanAsync(previous, pushHistory: false);
    }

    private async Task ScanAsync(string url, bool pushHistory)
    {
        url = url.Trim();
        if (url.Length == 0) return;
        if (!url.Contains("://")) url = "https://" + url;

        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        if (pushHistory && _currentPage is not null && _currentPage != url) _history.Push(_currentPage);
        BackButton.IsEnabled = _history.Count > 0;

        _rows.Clear();
        UpdateButtons();
        EmptyText.Visibility = Visibility.Collapsed;
        StatusText.Text = "Reading the page…";
        ScanButtonText.Text = "Stop";

        try
        {
            var result = await App.Manager.ScanPageAsync(url, ct: cts.Token);
            if (cts.IsCancellationRequested) return;
            Present(result, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            StatusText.Text = "Stopped.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Scan failed: " + (ex is TaskCanceledException ? "the page did not respond in time." : ex.Message);
            Log.Info($"Scan of {url} failed: {ex.Message}");
        }
        finally
        {
            if (_cts == cts) ScanButtonText.Text = "Scan";
        }
    }

    private void Present(ScanResult result, CancellationToken ct)
    {
        _currentPage = result.PageUri.AbsoluteUri;
        UrlBox.Text = _currentPage;
        Referer = result.PageIsFile ? null : _currentPage;
        foreach (var link in result.Links) _rows.Add(new FoundLinkRow(link));

        int files = _rows.Count(r => r.IsFile);
        if (files == 1) _rows.First(r => r.IsFile).IsChecked = true;
        if (files == 0 && _rows.Count > 0) AllLinksBox.IsChecked = true;   // e.g. a directory listing of version folders

        StatusText.Text = result.PageIsFile
            ? "This link is a file itself."
            : files == 0
                ? $"No file links found ({_rows.Count} other links). The page may build its links with scripts — use the browser extension there, or double-click a link to scan it."
                : $"{files} file link{(files == 1 ? "" : "s")} found ({_rows.Count - files} other links hidden).";
        if (_rows.Count == 0)
        {
            EmptyText.Text = "Nothing found on this page.";
            EmptyText.Visibility = Visibility.Visible;
        }
        UpdateButtons();
        _ = FillSizesAsync(ct);
    }

    /// <summary>Looks up file sizes in the background, a few at a time.</summary>
    private async Task FillSizesAsync(CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(6);
        var referer = Referer;
        var tasks = _rows.Where(r => r.IsFile).Take(MaxSizeLookups).Select(async row =>
        {
            await gate.WaitAsync(ct);
            try
            {
                row.SizeText = "…";
                var size = await App.Manager.GetRemoteSizeAsync(row.Url, referer, ct);
                row.SizeText = size is long s ? Format.Bytes(s) : "?";
            }
            finally { gate.Release(); }
        }).ToList();
        try { await Task.WhenAll(tasks); } catch (OperationCanceledException) { }
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (_view is null) return;
        _view.Refresh();
        UpdateButtons();
    }

    private IEnumerable<FoundLinkRow> Shown => _view.Cast<FoundLinkRow>();

    private void OnSelectAll(object sender, RoutedEventArgs e) { foreach (var r in Shown) r.IsChecked = true; UpdateButtons(); }
    private void OnSelectNone(object sender, RoutedEventArgs e) { foreach (var r in _rows) r.IsChecked = false; UpdateButtons(); }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (List.SelectedItem is not FoundLinkRow row) return;
        if (row.IsFile) { row.IsChecked = !row.IsChecked; UpdateButtons(); return; }
        UrlBox.Text = row.Url;
        _ = ScanAsync(row.Url, pushHistory: true);
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space) return;
        var sel = List.SelectedItems.Cast<FoundLinkRow>().ToList();
        bool check = sel.Any(r => !r.IsChecked);
        foreach (var r in sel) r.IsChecked = check;
        UpdateButtons();
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        Dispatcher.BeginInvoke(UpdateButtons);   // a row checkbox may have been toggled
    }

    private void UpdateButtons()
    {
        int n = _rows.Count(r => r.IsChecked);
        DownloadButton.IsEnabled = n > 0;
        DownloadButton.Content = n > 1 ? $"Download {n} files" : "Download selected";
    }

    private void OnDownload(object sender, RoutedEventArgs e)
    {
        SelectedUrls.AddRange(_rows.Where(r => r.IsChecked).Select(r => r.Url));
        if (SelectedUrls.Count == 0) return;
        DialogResult = true;
    }
}
