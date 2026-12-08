using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using WebDownloader.Core;

namespace WebDownloader.Services;

/// <summary>
/// One library entry. Kind: "file" = direct download link, "scan" = a page whose files the scanner can list,
/// "browser" = a page that only works in a real browser (links built by scripts or per-session).
/// </summary>
public sealed class LibraryEntry
{
    public string Category { get; set; } = "Other";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "scan";
    public string Url { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsUser { get; set; }

    public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host : "";
    public string KindText => Kind switch { "file" => "Direct download", "browser" => "Opens in browser", _ => "Download page" };
    public string ActionText => Kind switch { "file" => "Download", "browser" => "Open in browser", _ => "Find downloads" };
}

/// <summary>The built-in software library (Assets/library.json) plus the user's own user-library.json in the data folder.</summary>
public static class Library
{
    public const string UserFileName = "user-library.json";

    private sealed class LibraryFile { public List<LibraryEntry> Entries { get; set; } = new(); }

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static List<LibraryEntry> Load(string dataDirectory)
    {
        var entries = new List<LibraryEntry>();
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/library.json"));
            using var stream = info!.Stream;
            entries.AddRange(JsonSerializer.Deserialize<LibraryFile>(stream, Json)?.Entries ?? new());
        }
        catch (Exception ex) { Log.Error("Built-in library could not be read", ex); }

        var userFile = Path.Combine(dataDirectory, UserFileName);
        try
        {
            if (File.Exists(userFile))
            {
                var user = JsonSerializer.Deserialize<LibraryFile>(File.ReadAllText(userFile), Json)?.Entries ?? new();
                foreach (var e in user) { e.IsUser = true; if (string.IsNullOrWhiteSpace(e.Category)) e.Category = "My entries"; }
                entries.AddRange(user);
            }
        }
        catch (Exception ex) { Log.Error($"{UserFileName} could not be read", ex); }

        return entries.Where(e => e.Name.Length > 0 && Uri.TryCreate(e.Url, UriKind.Absolute, out var u)
                                  && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)).ToList();
    }

    /// <summary>Creates user-library.json with one example entry if it does not exist, and returns its path.</summary>
    public static string EnsureUserFile(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, UserFileName);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, """
                {
                  "entries": [
                    { "category": "My entries", "name": "Example — replace me", "kind": "scan",
                      "url": "https://www.7-zip.org/download.html",
                      "description": "kind: file = direct link, scan = page to search for files, browser = open in the browser." }
                  ]
                }
                """);
        }
        return path;
    }
}
