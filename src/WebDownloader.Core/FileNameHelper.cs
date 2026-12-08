namespace WebDownloader.Core;

public static class FileNameHelper
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly Dictionary<string, string> MimeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["text/html"] = ".html", ["text/plain"] = ".txt", ["application/json"] = ".json",
        ["application/pdf"] = ".pdf", ["application/zip"] = ".zip", ["application/x-7z-compressed"] = ".7z",
        ["application/x-msdownload"] = ".exe", ["application/x-msi"] = ".msi", ["application/gzip"] = ".gz",
        ["image/jpeg"] = ".jpg", ["image/png"] = ".png", ["image/gif"] = ".gif", ["image/webp"] = ".webp",
        ["video/mp4"] = ".mp4", ["video/webm"] = ".webm", ["audio/mpeg"] = ".mp3", ["application/x-iso9660-image"] = ".iso",
    };

    /// <summary>Best guess before the server has been contacted (used for display only).</summary>
    public static string FromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "download";
        return FromUri(uri) ?? Sanitize(uri.Host);
    }

    public static string FromResponse(HttpResponseMessage response, Uri requestUri)
    {
        string? name = null;
        var cd = response.Content.Headers.ContentDisposition;
        if (cd is not null) name = (cd.FileNameStar ?? cd.FileName)?.Trim().Trim('"');

        var finalUri = response.RequestMessage?.RequestUri ?? requestUri;
        if (string.IsNullOrWhiteSpace(name)) name = FromUri(finalUri) ?? FromUri(requestUri);
        if (string.IsNullOrWhiteSpace(name)) name = finalUri.Host;

        name = Sanitize(name!);
        if (!Path.HasExtension(name)
            && response.Content.Headers.ContentType?.MediaType is string mt
            && MimeExtensions.TryGetValue(mt, out var ext))
        {
            name += ext;
        }
        return name;
    }

    private static string? FromUri(Uri uri)
    {
        var last = uri.Segments.Length > 0 ? uri.Segments[^1] : "";
        last = Uri.UnescapeDataString(last).Trim('/');
        return string.IsNullOrWhiteSpace(last) ? null : Sanitize(last);
    }

    public static string Sanitize(string name)
    {
        // Strip any path components a malicious Content-Disposition might carry.
        name = name.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) || c < 32 ? '_' : c).ToArray();
        name = new string(chars).Trim().TrimEnd('.', ' ');
        if (name.Length == 0 || name.All(c => c == '.')) name = "download";

        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        if (Reserved.Contains(stem)) stem = "_" + stem;
        if (ext.Length > 16) { stem += ext; ext = ""; }
        if (stem.Length > 180) stem = stem[..180];
        return stem + ext;
    }

    /// <summary>"file.zip" → "file (1).zip", "file (2).zip"… until <paramref name="isTaken"/> says no.</summary>
    public static string MakeUnique(string name, Func<string, bool> isTaken)
    {
        if (!isTaken(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!isTaken(candidate)) return candidate;
        }
    }
}
