using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace WebDownloader.Core;

public sealed record FoundLink(string Url, string Name, string Extension, bool IsFile);

public sealed record ScanResult(Uri PageUri, IReadOnlyList<FoundLink> Links, bool PageIsFile);

/// <summary>
/// Pulls download links out of a web page's HTML — including links hidden in scripts/JSON — so the user can
/// grab files without clicking through ad-heavy pages. It does not run JavaScript: links a page builds only
/// at runtime won't appear (the browser extension covers those).
/// </summary>
public static class LinkScanner
{
    private const int MaxPageBytes = 8 * 1024 * 1024;

    public static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // archives & disk images
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".lz", ".lzma", ".cab",
        ".iso", ".img", ".vhd", ".vhdx", ".vmdk", ".ova", ".qcow2", ".wim", ".esd", ".dmg",
        // installers & packages
        ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle", ".apk", ".xapk", ".deb", ".rpm",
        ".pkg", ".appimage", ".flatpakref", ".snap", ".jar", ".bin", ".run",
        // media
        ".mp4", ".mkv", ".avi", ".mov", ".webm", ".wmv", ".flv", ".m4v", ".mpg", ".mpeg", ".ts",
        ".mp3", ".flac", ".wav", ".m4a", ".ogg", ".opus", ".aac", ".wma",
        // documents & data
        ".pdf", ".epub", ".mobi", ".djvu", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods",
        ".csv", ".sql", ".db", ".sqlite", ".txt", // not .json/.xml: on web pages those are almost always page metadata
        // models, fonts, torrents, misc
        ".safetensors", ".gguf", ".ckpt", ".pth", ".onnx", ".bin", ".ttf", ".otf", ".torrent", ".psd",
        ".sha256", ".sha256sum", ".md5", ".sig", ".asc",
    };

    private static readonly Regex AttributeRx = new(
        @"\b(?:href|src|data-href|data-url|data-src|data-download|content|action)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Absolute URLs anywhere (scripts, JSON, plain text), including JSON-escaped "https:\/\/…".
    private static readonly Regex AbsoluteUrlRx = new(
        @"https?:(?:\\?/){2}[^\s""'<>`\\^{}|]+(?:\\/[^\s""'<>`\\^{}|]*)*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BaseRx = new(@"<base\s[^>]*href\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Fetches <paramref name="pageUrl"/> and extracts links. If the URL is itself a file, returns just that.</summary>
    internal static async Task<ScanResult> ScanAsync(HttpClient http, string pageUrl, string userAgent, string? cookie, CancellationToken ct)
    {
        if (!Uri.TryCreate(pageUrl.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException($"Not an http(s) URL: {pageUrl}");

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,*/*;q=0.8");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        if (!string.IsNullOrWhiteSpace(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new DownloadException($"The page returned HTTP {(int)response.StatusCode} {response.ReasonPhrase}");

        var finalUri = response.RequestMessage?.RequestUri ?? uri;
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
        bool isPage = mediaType.Length == 0 || mediaType.Contains("html") || mediaType.Contains("xml") || mediaType.StartsWith("text/");
        if (!isPage || response.Content.Headers.ContentDisposition?.DispositionType == "attachment")
        {
            var name = FileNameHelper.FromResponse(response, finalUri);
            return new ScanResult(finalUri, new[] { new FoundLink(uri.AbsoluteUri, name, Path.GetExtension(name), true) }, PageIsFile: true);
        }

        // Read at most MaxPageBytes: some "pages" are endless or huge.
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while (buffer.Length < MaxPageBytes && (read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            buffer.Write(chunk, 0, read);

        var encoding = GetEncoding(response.Content.Headers.ContentType?.CharSet);
        var html = encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        var links = Extract(html, finalUri);

        // Lazy-loaded fragments (GitHub release assets use <include-fragment src=…>): fetch a few, same host only.
        foreach (Match m in FragmentRx.Matches(html).Take(3))
        {
            if (!Uri.TryCreate(finalUri, WebUtility.HtmlDecode(m.Groups[1].Value), out var fragUri) || fragUri.Host != finalUri.Host) continue;
            try
            {
                using var fragRequest = new HttpRequestMessage(HttpMethod.Get, fragUri);
                fragRequest.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                fragRequest.Headers.TryAddWithoutValidation("Accept", "text/html");
                using var fragResponse = await http.SendAsync(fragRequest, timeout.Token);
                if (!fragResponse.IsSuccessStatusCode) continue;
                var fragHtml = await fragResponse.Content.ReadAsStringAsync(timeout.Token);
                var known = links.Select(l => l.Url).ToHashSet();
                links.AddRange(Extract(fragHtml, fragUri).Where(l => known.Add(l.Url)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { /* optional extra */ }
        }
        return new ScanResult(finalUri, links, PageIsFile: false);
    }

    private static readonly Regex FragmentRx = new(@"<include-fragment[^>]*\ssrc\s*=\s*[""']([^""']+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static Encoding GetEncoding(string? charset)
    {
        try { return string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset.Trim('"')); }
        catch { return Encoding.UTF8; }
    }

    /// <summary>All distinct http(s) links in <paramref name="html"/>, resolved against the page, in page order.</summary>
    public static List<FoundLink> Extract(string html, Uri pageUri)
    {
        var baseUri = pageUri;
        var baseMatch = BaseRx.Match(html);
        if (baseMatch.Success && Uri.TryCreate(pageUri, WebUtility.HtmlDecode(baseMatch.Groups[1].Value), out var b)) baseUri = b;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<FoundLink>();

        void Consider(string raw)
        {
            raw = WebUtility.HtmlDecode(raw.Trim()).Replace("\\/", "/").Replace("\\u0026", "&").Replace("\\u002F", "/");
            if (raw.Length == 0 || raw.StartsWith('#') || raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return;
            if (!Uri.TryCreate(baseUri, raw, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)) return;

            var clean = u.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.Fragment, UriFormat.UriEscaped);
            if (!seen.Add(clean)) return;

            var (name, ext) = NameOf(u);
            if (name.Any(char.IsControl)) return;   // e.g. a checksum block pasted into a link: never a real file
            result.Add(new FoundLink(clean, name, ext, FileExtensions.Contains(ext)));
        }

        foreach (Match m in AttributeRx.Matches(html))
            Consider(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
        foreach (Match m in AbsoluteUrlRx.Matches(html))
            Consider(m.Value.TrimEnd('.', ',', ';', ')', ']'));

        return result;
    }

    /// <summary>File name from the path, or from a "?file=x.zip"-style query parameter.</summary>
    private static (string Name, string Extension) NameOf(Uri u)
    {
        var last = Uri.UnescapeDataString(u.Segments.Length > 0 ? u.Segments[^1] : "").Trim('/');
        var ext = Path.GetExtension(last);
        if (!FileExtensions.Contains(ext) && u.Query.Length > 1)
        {
            foreach (var pair in u.Query.TrimStart('?').Split('&'))
            {
                var value = Uri.UnescapeDataString(pair[(pair.IndexOf('=') + 1)..].Replace('+', ' '));
                var qext = Path.GetExtension(value);
                if (FileExtensions.Contains(qext) && value.Length < 260)
                    return (FileNameHelper.Sanitize(Path.GetFileName(value)), qext);
            }
        }
        if (last.Length == 0) last = u.Host;
        return (last, ext);
    }
}
