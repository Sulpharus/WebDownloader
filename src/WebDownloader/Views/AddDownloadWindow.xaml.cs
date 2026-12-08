using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using WebDownloader.Services;

namespace WebDownloader.Views;

public sealed record AddRequest(
    List<string> Urls, string Directory, string? FileName, int Connections,
    string? Referer, string? Cookie, string? Sha256, bool StartNow);

public partial class AddDownloadWindow : Window
{
    public AddRequest? Result { get; private set; }

    public AddDownloadWindow(IReadOnlyList<string> urls, string directory, int connections, string? referer = null)
    {
        InitializeComponent();
        Shell.UseDarkTitleBar(this);

        if (urls.Count == 0) urls = UrlsFromClipboard();
        UrlsBox.Text = string.Join(Environment.NewLine, urls);
        DirBox.Text = directory;
        ConnSlider.Value = connections;
        RefererBox.Text = referer ?? "";
        Loaded += (_, _) =>
        {
            UrlsBox.Focus();
            UrlsBox.CaretIndex = UrlsBox.Text.Length;
        };
        OnUrlsChanged(this, null!);
    }

    public void AppendUrls(IEnumerable<string> urls)
    {
        var existing = ParseUrls().ToHashSet();
        var add = urls.Where(u => !existing.Contains(u)).ToList();
        if (add.Count == 0) return;
        var text = UrlsBox.Text.TrimEnd();
        UrlsBox.Text = (text.Length > 0 ? text + Environment.NewLine : "") + string.Join(Environment.NewLine, add);
    }

    private static IReadOnlyList<string> UrlsFromClipboard()
    {
        try
        {
            if (!Clipboard.ContainsText()) return Array.Empty<string>();
            return Clipboard.GetText().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(IsHttpUrl).Take(200).ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    private static bool IsHttpUrl(string s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    private List<string> ParseUrls() =>
        UrlsBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    private void OnUrlsChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (NameBox is null) return;
        bool single = ParseUrls().Count <= 1;
        NameBox.IsEnabled = single;
        NameHint.Text = single ? "Leave empty to use the server's file name." : "Names come from the server when adding several links.";
    }

    private void OnAdvancedToggled(object sender, RoutedEventArgs e) =>
        AdvancedPanel.Visibility = AdvancedToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Save downloads to", InitialDirectory = Directory.Exists(DirBox.Text) ? DirBox.Text : null };
        if (dialog.ShowDialog(this) == true) DirBox.Text = dialog.FolderName;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var urls = ParseUrls();
        if (urls.Count == 0) { ShowError("Enter at least one link."); return; }
        var bad = urls.Where(u => !IsHttpUrl(u)).ToList();
        if (bad.Count > 0) { ShowError($"Not a valid http(s) link: {bad[0]}"); return; }

        var dir = DirBox.Text.Trim();
        try
        {
            if (dir.Length == 0 || !Path.IsPathFullyQualified(dir)) { ShowError("Choose a full folder path to save to."); return; }
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex) { ShowError($"Cannot use that folder: {ex.Message}"); return; }

        var sha = ShaBox.Text.Trim();
        if (sha.Length > 0 && (sha.Length != 64 || !sha.All(Uri.IsHexDigit))) { ShowError("SHA-256 must be 64 hex characters."); return; }

        Result = new AddRequest(
            urls, dir,
            string.IsNullOrWhiteSpace(NameBox.Text) ? null : NameBox.Text.Trim(),
            (int)ConnSlider.Value,
            NullIfEmpty(RefererBox.Text), NullIfEmpty(CookieBox.Text), NullIfEmpty(sha),
            StartBox.IsChecked == true);
        DialogResult = true;
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
