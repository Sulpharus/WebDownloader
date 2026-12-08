using Xunit;

namespace WebDownloader.Core.Tests;

public sealed class LinkScannerTests
{
    private static readonly Uri Page = new("https://example.com/downloads/index.html");

    [Fact]
    public void Finds_relative_absolute_and_script_links_resolved_and_deduplicated()
    {
        var html = """
            <a href="setup.exe">Setup</a>
            <a href='/files/big%20archive.zip'>Zip</a>
            <a href=https://cdn.example.net/app.msi>MSI</a>
            <a href="setup.exe#top">duplicate</a>
            <img src="logo.png">
            <script>var cfg = {"iso":"https:\/\/mirror.example.org\/os\/disk.iso?token=a&amp;b=1"};</script>
            <a href="about.html">About</a>
            <a href="javascript:void(0)">x</a> <a href="mailto:a@b.c">mail</a>
            """;

        var links = LinkScanner.Extract(html, Page);
        var files = links.Where(l => l.IsFile).Select(l => l.Url).ToList();

        Assert.Equal(new[]
        {
            "https://example.com/downloads/setup.exe",
            "https://example.com/files/big%20archive.zip",
            "https://cdn.example.net/app.msi",
            "https://mirror.example.org/os/disk.iso?token=a&b=1",
        }, files);
        Assert.Contains(links, l => l.Url.EndsWith("about.html") && !l.IsFile);
        Assert.DoesNotContain(links, l => l.Url.StartsWith("javascript") || l.Url.StartsWith("mailto"));
        Assert.Equal("big archive.zip", links.Single(l => l.Url.EndsWith("archive.zip")).Name);
    }

    [Fact]
    public void Respects_base_href()
    {
        var links = LinkScanner.Extract("""<base href="https://files.example.com/v2/"><a href="tool.7z">t</a>""", Page);
        Assert.Contains(links, l => l.Url == "https://files.example.com/v2/tool.7z" && l.IsFile);
    }

    [Fact]
    public void File_name_from_query_parameter()
    {
        var links = LinkScanner.Extract("""<a href="/get.php?id=5&file=driver_v2.zip">dl</a>""", Page);
        var link = Assert.Single(links);
        Assert.True(link.IsFile);
        Assert.Equal("driver_v2.zip", link.Name);
    }

    [Fact]
    public void Skips_links_whose_name_contains_line_breaks()
    {
        var links = LinkScanner.Extract("""<a href="/rel/abc%20%20npp.exe%0Aee84%20%20npp.x64.exe">sums</a><a href="/rel/npp.x64.exe">x64</a>""", Page);
        Assert.Equal("npp.x64.exe", Assert.Single(links).Name);
    }

    [Fact]
    public async Task Scanning_a_file_url_returns_the_file_itself()
    {
        using var server = new TestServer(TestServer.RandomBytes(1000));
        using var m = new DownloadManager(Path.Combine(Path.GetTempPath(), "wd-tests", Guid.NewGuid().ToString("N"), "s.json"));

        var result = await m.ScanPageAsync(server.Url);

        Assert.True(result.PageIsFile);
        Assert.Equal("test.bin", Assert.Single(result.Links).Name);
        Assert.Equal(1000, await m.GetRemoteSizeAsync(server.Url));
    }
}
