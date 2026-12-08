using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using WebDownloader.Core;

namespace WebDownloader.Services;

/// <summary>What the browser knows about a link: needed to download it the way the browser would.</summary>
public sealed record LinkContext(string? Referer, string? Cookie, string? UserAgent);

/// <summary>
/// Handles messages from the browser extension (relayed by <see cref="NativeHost"/> over the single-instance pipe).
///   add:  { type, items: [{ url, referer?, cookie? }], userAgent?, ask }
///   scan: { type, pageUrl, html, cookies: { host: cookie }, userAgent? }   — "download all links on this page"
/// </summary>
public static class ExtensionBridge
{
    /// <summary>First pipe argument of an extension message; the second is the JSON.</summary>
    public const string Marker = "--extension";

    private sealed class Message
    {
        public string Type { get; set; } = "";
        public List<Item>? Items { get; set; }
        public string? UserAgent { get; set; }
        public bool Ask { get; set; } = true;
        public string? PageUrl { get; set; }
        public string? Html { get; set; }
        public Dictionary<string, string>? Cookies { get; set; }
    }

    private sealed class Item
    {
        public string Url { get; set; } = "";
        public string? Referer { get; set; }
        public string? Cookie { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static void Handle(string json, MainWindow main)
    {
        Message? msg;
        try { msg = JsonSerializer.Deserialize<Message>(json, Json); }
        catch (JsonException ex) { Log.Error("Bad extension message", ex); return; }
        if (msg is null) return;

        var ua = string.IsNullOrWhiteSpace(msg.UserAgent) ? null : msg.UserAgent;
        switch (msg.Type)
        {
            case "add":
                var items = (msg.Items ?? new()).Where(i => IsHttp(i.Url)).ToList();
                if (items.Count == 0) return;
                var context = new Dictionary<string, LinkContext>(StringComparer.Ordinal);
                foreach (var i in items) context[i.Url] = new LinkContext(Blank(i.Referer), Blank(i.Cookie), ua);
                if (msg.Ask) main.ShowAddDialog(items.Select(i => i.Url), CommonReferer(items), context);
                else main.AddDirect(items.Select(i => i.Url), context);
                break;

            case "scan":
                if (!Uri.TryCreate(msg.PageUrl, UriKind.Absolute, out var page) || msg.Html is null) return;
                var links = LinkScanner.Extract(msg.Html, page);
                var cookies = new Dictionary<string, string>(msg.Cookies ?? new(), StringComparer.OrdinalIgnoreCase);
                main.ShowScanWindow(new ScanResult(page, links, PageIsFile: false), url => ContextFor(url, page, cookies, ua));
                break;

            default:
                Log.Info($"Ignored extension message '{msg.Type}'");
                break;
        }
    }

    /// <summary>Cookies only ever go to the host they belong to.</summary>
    private static LinkContext ContextFor(string url, Uri page, Dictionary<string, string> cookiesByHost, string? ua)
    {
        string? cookie = Uri.TryCreate(url, UriKind.Absolute, out var u) && cookiesByHost.TryGetValue(u.Host, out var c) ? Blank(c) : null;
        return new LinkContext(page.AbsoluteUri, cookie, ua);
    }

    private static string? CommonReferer(List<Item> items)
    {
        var referers = items.Select(i => Blank(i.Referer)).Distinct().ToList();
        return referers.Count == 1 ? referers[0] : null;
    }

    private static bool IsHttp(string? s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
