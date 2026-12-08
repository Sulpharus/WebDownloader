using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using WebDownloader.Services;

namespace WebDownloader.Views;

/// <summary>Curated links to official downloads of hard-to-find software. Modeless: stays open while downloads are added.</summary>
public partial class LibraryWindow : Window
{
    private readonly ICollectionView _view;
    private readonly Action<LibraryEntry> _download;
    private readonly Action<LibraryEntry> _scan;

    public LibraryWindow(List<LibraryEntry> entries, Action<LibraryEntry> download, Action<LibraryEntry> scan)
    {
        InitializeComponent();
        Shell.UseDarkTitleBar(this);
        _download = download;
        _scan = scan;

        _view = new CollectionViewSource { Source = entries }.View;
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LibraryEntry.Category)));
        _view.Filter = o => o is LibraryEntry e && Matches(e);
        List.ItemsSource = _view;
        Loaded += (_, _) => SearchBox.Focus();
    }

    private bool Matches(LibraryEntry e)
    {
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return true;
        foreach (var word in q.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!(e.Name.Contains(word, StringComparison.OrdinalIgnoreCase) || e.Category.Contains(word, StringComparison.OrdinalIgnoreCase)
                  || e.Host.Contains(word, StringComparison.OrdinalIgnoreCase) || e.Description.Contains(word, StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }

    private LibraryEntry? Selected => List.SelectedItem as LibraryEntry;

    private void OnSearchChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => _view?.Refresh();

    private void OnSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        var entry = Selected;
        ActionButton.IsEnabled = BrowserButton.IsEnabled = CopyButton.IsEnabled = entry is not null;
        if (entry is null) return;
        ActionButton.Content = entry.ActionText;
        BrowserButton.Visibility = entry.Kind == "browser" ? Visibility.Collapsed : Visibility.Visible;
        DetailText.Text = (entry.Description.Length > 0 ? entry.Description + "  " : "") + entry.Url;
    }

    private void OnAction(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry) return;
        switch (entry.Kind)
        {
            case "file": _download(entry); break;
            case "browser": Shell.Open(entry.Url); break;
            default: _scan(entry); break;
        }
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e) => OnAction(sender, e);

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { OnAction(sender, e); e.Handled = true; }
    }

    private void OnOpenInBrowser(object sender, RoutedEventArgs e)
    {
        if (Selected is { } entry) Shell.Open(entry.Url);
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry) return;
        try { Clipboard.SetText(entry.Url); } catch { /* clipboard busy */ }
    }

    private void OnEditUserLibrary(object sender, RoutedEventArgs e)
    {
        try { Shell.Open(Library.EnsureUserFile(App.Paths.DataDirectory)); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "My entries"); }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
