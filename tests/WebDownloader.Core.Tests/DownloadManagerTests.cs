using Xunit;

namespace WebDownloader.Core.Tests;

public sealed class DownloadManagerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wd-tests", Guid.NewGuid().ToString("N"));

    public DownloadManagerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private DownloadManager NewManager(int maxRetries = 10) => new(
        Path.Combine(_dir, "state", "downloads.json"),
        new EngineOptions
        {
            MinSegmentSize = 64 * 1024,
            MaxRetries = maxRetries,
            MaxRetryDelay = TimeSpan.FromMilliseconds(200),
            StallTimeout = TimeSpan.FromSeconds(10),
            FirstAutoRetryDelay = TimeSpan.FromMilliseconds(300),
            MaxAutoRetryDelay = TimeSpan.FromSeconds(1),
        });

    private static async Task<DownloadItem> WaitForAsync(DownloadManager m, DownloadItem item, DownloadStatus status, int seconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (item.Status == status) return item;
            if (item.Status == DownloadStatus.Failed && status != DownloadStatus.Failed)
                throw new Xunit.Sdk.XunitException("Download failed: " + item.Error);
            await Task.Delay(50);
        }
        throw new TimeoutException($"Status stayed {item.Status} ({item.StatusDetail}), expected {status}");
    }

    [Fact]
    public async Task Segmented_download_matches_source_and_uses_parallel_connections()
    {
        var data = TestServer.RandomBytes(3 * 1024 * 1024 + 123);
        using var server = new TestServer(data) { ChunkDelayMs = 5 };
        using var m = NewManager();

        var item = m.Add(server.Url, _dir, new AddOptions { Connections = 8 });
        await WaitForAsync(m, item, DownloadStatus.Completed);

        Assert.Equal("test.bin", item.FileName);
        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath!));
        Assert.True(server.MaxConcurrent >= 4, $"expected parallel connections, saw {server.MaxConcurrent}");
        Assert.False(File.Exists(item.PartPath));
    }

    [Fact]
    public async Task Server_without_range_support_downloads_single_stream()
    {
        var data = TestServer.RandomBytes(700_000);
        using var server = new TestServer(data) { SupportsRanges = false };
        using var m = NewManager();

        var item = m.Add(server.Url, _dir);
        await WaitForAsync(m, item, DownloadStatus.Completed);

        Assert.False(item.SupportsRange);
        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath!));
    }

    [Fact]
    public async Task Unknown_length_chunked_response_downloads()
    {
        var data = TestServer.RandomBytes(300_000);
        using var server = new TestServer(data) { SupportsRanges = false, SendContentLength = false };
        using var m = NewManager();

        var item = m.Add(server.Url, _dir);
        await WaitForAsync(m, item, DownloadStatus.Completed);

        Assert.Equal(data.Length, item.TotalBytes);
        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath!));
    }

    [Fact]
    public async Task Dropped_connections_are_retried_and_resumed()
    {
        var data = TestServer.RandomBytes(2 * 1024 * 1024);
        using var server = new TestServer(data) { FailEveryNth = 3 };
        using var m = NewManager();

        var item = m.Add(server.Url, _dir, new AddOptions { Connections = 4 });
        await WaitForAsync(m, item, DownloadStatus.Completed);

        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath!));
    }

    [Fact]
    public async Task Throttling_server_makes_connections_back_off_instead_of_hammering()
    {
        var data = TestServer.RandomBytes(3 * 1024 * 1024);
        using var server = new TestServer(data) { ConnectionLimit = 2, ChunkDelayMs = 5 };
        using var m = NewManager(maxRetries: 5);

        var item = m.Add(server.Url, _dir, new AddOptions { Connections = 8 });
        await WaitForAsync(m, item, DownloadStatus.Completed);

        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath!));
        // 8 connections, 2 allowed: extra connections retire on first 429 instead of retrying forever.
        Assert.True(server.Throttled < 20, $"too many throttled requests: {server.Throttled}");
    }

    [Fact]
    public async Task Pause_then_resume_in_a_new_manager_continues_from_saved_progress()
    {
        var data = TestServer.RandomBytes(4 * 1024 * 1024);
        using var server = new TestServer(data) { ChunkDelayMs = 20 };
        var stateFile = Path.Combine(_dir, "state", "downloads.json");

        Guid id;
        using (var m1 = NewManager())
        {
            var item = m1.Add(server.Url, _dir, new AddOptions { Connections = 4 });
            id = item.Id;
            while (item.DownloadedBytes < 512 * 1024) await Task.Delay(20);
            await m1.ShutdownAsync(); // simulates closing the app mid-download
            Assert.True(File.Exists(item.PartPath));
        }

        int requestsBefore = server.RequestCount;
        server.ChunkDelayMs = 0;
        using var m2 = NewManager();
        m2.Load(resumeUnfinished: true);
        var resumed = m2.Items.Single(i => i.Id == id);
        Assert.True(resumed.DownloadedBytes > 0);
        await WaitForAsync(m2, resumed, DownloadStatus.Completed);

        Assert.Equal(data, await File.ReadAllBytesAsync(resumed.FullPath!));
        Assert.True(server.RequestCount > requestsBefore);
    }

    [Fact]
    public async Task Changed_file_on_server_restarts_instead_of_corrupting()
    {
        var v1 = TestServer.RandomBytes(2 * 1024 * 1024, seed: 1);
        var v2 = TestServer.RandomBytes(2 * 1024 * 1024, seed: 2);
        using var server = new TestServer(v1) { ChunkDelayMs = 20 };

        Guid id;
        using (var m1 = NewManager())
        {
            var item = m1.Add(server.Url, _dir, new AddOptions { Connections = 4 });
            id = item.Id;
            while (item.DownloadedBytes < 256 * 1024) await Task.Delay(20);
            await m1.ShutdownAsync();
        }

        server.Content = v2;
        server.ETag = "\"v2\"";
        server.ChunkDelayMs = 0;
        using var m2 = NewManager();
        m2.Load(resumeUnfinished: true);
        var resumed = m2.Items.Single(i => i.Id == id);
        await WaitForAsync(m2, resumed, DownloadStatus.Completed);

        Assert.Equal(v2, await File.ReadAllBytesAsync(resumed.FullPath!));
    }

    [Fact]
    public async Task Content_disposition_name_is_used_and_collisions_get_suffix()
    {
        var data = TestServer.RandomBytes(10_000);
        using var server = new TestServer(data) { ContentDisposition = "attachment; filename=\"report.pdf\"" };
        await File.WriteAllTextAsync(Path.Combine(_dir, "report.pdf"), "existing");
        using var m = NewManager();

        var item = m.Add(server.Url, _dir);
        await WaitForAsync(m, item, DownloadStatus.Completed);

        Assert.Equal("report (1).pdf", item.FileName);
        Assert.Equal("existing", await File.ReadAllTextAsync(Path.Combine(_dir, "report.pdf")));
    }

    [Fact]
    public async Task Http_404_fails_without_endless_retries()
    {
        using var server = new TestServer(Array.Empty<byte>());
        using var m = NewManager();

        var item = m.Add(server.Url.Replace("/files/", "/missing/"), _dir);
        await WaitForAsync(m, item, DownloadStatus.Failed, seconds: 20);
        Assert.Contains("HTTP 404", item.Error);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task Checksum_mismatch_fails_the_download()
    {
        var data = TestServer.RandomBytes(50_000);
        using var server = new TestServer(data);
        using var m = NewManager();

        var item = m.Add(server.Url, _dir, new AddOptions { ExpectedSha256 = new string('0', 64) });
        await WaitForAsync(m, item, DownloadStatus.Failed);
        Assert.Contains("SHA-256", item.Error);
    }

    [Fact]
    public async Task Rate_limit_is_respected()
    {
        var data = TestServer.RandomBytes(600 * 1024);
        using var server = new TestServer(data);
        using var m = NewManager();
        m.Limiter.BytesPerSecond = 400 * 1024;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var item = m.Add(server.Url, _dir, new AddOptions { Connections = 4 });
        await WaitForAsync(m, item, DownloadStatus.Completed);

        // 600 KB at 400 KB/s with a 400 KB initial burst allowance ≈ 0.5 s minimum.
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(400), $"finished too fast: {sw.Elapsed}");
    }

    [Fact]
    public async Task Server_unreachable_at_start_waits_and_downloads_when_it_comes_back()
    {
        var data = TestServer.RandomBytes(1024 * 1024);
        using var server = new TestServer(data) { Offline = true };
        using var m = NewManager(maxRetries: 2);

        var item = m.Add(server.Url, _dir, new AddOptions { Connections = 4 });
        await WaitForAsync(m, item, DownloadStatus.Waiting, seconds: 20);
        Assert.NotNull(item.NextRetryUtc);

        server.Offline = false;
        await WaitForAsync(m, item, DownloadStatus.Completed, seconds: 30);
        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath!));
    }

    [Fact]
    public async Task Connection_lost_mid_download_resumes_without_starting_over()
    {
        var data = TestServer.RandomBytes(4 * 1024 * 1024);
        using var server = new TestServer(data) { ChunkDelayMs = 15 };
        using var m = NewManager(maxRetries: 2);

        var item = m.Add(server.Url, _dir, new AddOptions { Connections = 4 });
        while (item.DownloadedBytes < 1024 * 1024) await Task.Delay(20);

        server.Offline = true; // "internet gone" for a while: longer than the per-connection retries last
        await WaitForAsync(m, item, DownloadStatus.Waiting, seconds: 20);
        long kept = item.DownloadedBytes;
        await Task.Delay(1500);

        server.ChunkDelayMs = 0;
        server.Offline = false;
        await WaitForAsync(m, item, DownloadStatus.Completed, seconds: 30);

        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath!));
        Assert.True(kept >= 1024 * 1024, "progress from before the outage was kept");
        // Resumed, not restarted: total bytes served stay well below two full copies.
        Assert.True(server.BytesSent < data.Length * 3 / 2, $"re-downloaded too much: {server.BytesSent} of {data.Length}");
    }

    [Theory]
    [InlineData(50_000, 1)]  // below the minimum range size: the probe response *is* the download
    [InlineData(200_000, 3)] // 3 ranges of ≥64 KB: range 0 rides the probe, so 3 requests instead of 4
    public async Task Probe_response_is_reused_for_the_first_range(int size, int expectedRequests)
    {
        var data = TestServer.RandomBytes(size);
        using var server = new TestServer(data);
        using var m = NewManager();

        var item = m.Add(server.Url, _dir, new AddOptions { Connections = 8 });
        await WaitForAsync(m, item, DownloadStatus.Completed);

        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath!));
        Assert.Equal(expectedRequests, server.RequestCount);
    }

    [Fact]
    public async Task Crawling_connection_is_recycled()
    {
        var data = TestServer.RandomBytes(4 * 1024 * 1024);
        // Request 1 is the probe (reused for range 0); request 2 is the first extra range, served at ~21 KB/s.
        using var server = new TestServer(data) { ChunkDelayMs = 10, SlowRequestNumber = 2 };
        using var m = NewManager();
        m.Options.SlowCheckAfter = TimeSpan.FromSeconds(1);
        m.Options.MinSegmentSize = 512 * 1024; // splitting stops early, leaving the crawler a ≥512 KB tail

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var item = m.Add(server.Url, _dir, new AddOptions { Connections = 4 });
        await WaitForAsync(m, item, DownloadStatus.Completed);

        Assert.Equal(data, await File.ReadAllBytesAsync(item.FullPath!));
        // Left alone, the crawler would need ≥ 24 s for its tail; taking it over finishes in a few seconds.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"took {sw.Elapsed.TotalSeconds:0.0}s");
    }

    [Fact]
    public async Task Completed_download_state_is_collapsed_to_one_segment()
    {
        var data = TestServer.RandomBytes(2 * 1024 * 1024);
        using var server = new TestServer(data);
        using var m = NewManager();

        var item = m.Add(server.Url, _dir, new AddOptions { Connections = 8 });
        await WaitForAsync(m, item, DownloadStatus.Completed);

        Assert.Single(item.Segments);
        Assert.Equal(data.Length, item.DownloadedBytes);
    }

    [Fact]
    public async Task Pausing_a_waiting_download_stops_auto_retry()
    {
        using var server = new TestServer(TestServer.RandomBytes(100_000)) { Offline = true };
        using var m = NewManager(maxRetries: 1);

        var item = m.Add(server.Url, _dir);
        await WaitForAsync(m, item, DownloadStatus.Waiting, seconds: 20);
        m.Pause(item);
        server.Offline = false;
        await Task.Delay(2000);

        Assert.Equal(DownloadStatus.Paused, item.Status);
    }

    [Fact]
    public void Sanitize_strips_paths_and_reserved_names()
    {
        Assert.Equal("evil.exe", FileNameHelper.Sanitize("..\\..\\Windows\\evil.exe"));
        Assert.Equal("_CON.txt", FileNameHelper.Sanitize("CON.txt"));
        Assert.Equal("a_b.txt", FileNameHelper.Sanitize("a:b.txt"));
        Assert.Equal("download", FileNameHelper.Sanitize("..."));
    }
}
