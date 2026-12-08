using System.Net;
using System.Net.Sockets;

namespace WebDownloader.Core.Tests;

/// <summary>Minimal HTTP file server with switchable range support and fault injection.</summary>
internal sealed class TestServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private int _requests;

    public byte[] Content { get; set; }
    public bool SupportsRanges { get; set; } = true;
    public bool SendContentLength { get; set; } = true;
    /// <summary>Abort every Nth response after sending half its bytes.</summary>
    public int FailEveryNth { get; set; }
    /// <summary>Delay per 64 KB chunk, to keep downloads running long enough to pause them.</summary>
    public int ChunkDelayMs { get; set; }
    public string? ContentDisposition { get; set; }
    public string ETag { get; set; } = "\"v1\"";
    public int RequestCount => Volatile.Read(ref _requests);
    public int MaxConcurrent;
    /// <summary>Answer 429 when more than this many requests are in flight (0 = unlimited).</summary>
    public int ConnectionLimit { get; set; }
    public int Throttled;
    /// <summary>Simulates losing the internet: every connection (new and in-flight) is reset.</summary>
    public volatile bool Offline;
    /// <summary>Request number (1-based) that is served painfully slowly, like a bad CDN node.</summary>
    public int SlowRequestNumber { get; set; }
    private long _bytesSent;
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    private int _concurrent;

    public string Url { get; }

    public TestServer(byte[] content)
    {
        Content = content;
        int port = FreePort();
        Url = $"http://localhost:{port}/files/test.bin";
        _listener.Prefixes.Add($"http://localhost:{port}/");
        _listener.Start();
        _ = Task.Run(LoopAsync);
    }

    public static byte[] RandomBytes(int length, int seed = 42)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        int n = Interlocked.Increment(ref _requests);
        int c = Interlocked.Increment(ref _concurrent);
        InterlockedMax(ref MaxConcurrent, c);
        var res = ctx.Response;
        try
        {
            if (Offline) { res.Abort(); return; }
            if (!ctx.Request.Url!.AbsolutePath.StartsWith("/files/"))
            {
                res.StatusCode = 404;
                res.Close();
                return;
            }
            if (ConnectionLimit > 0 && c > ConnectionLimit)
            {
                Interlocked.Increment(ref Throttled);
                res.StatusCode = 429;
                res.Close();
                return;
            }
            long from = 0, to = Content.Length - 1;
            bool partial = false;
            var range = ctx.Request.Headers["Range"];
            if (SupportsRanges && range is not null && range.StartsWith("bytes="))
            {
                var ifRange = ctx.Request.Headers["If-Range"];
                if (ifRange is null || ifRange == ETag)
                {
                    var parts = range[6..].Split('-');
                    from = long.Parse(parts[0]);
                    if (parts[1].Length > 0) to = Math.Min(long.Parse(parts[1]), Content.Length - 1);
                    partial = true;
                }
            }

            res.StatusCode = partial ? 206 : 200;
            if (SupportsRanges) res.Headers["ETag"] = ETag;
            if (partial) res.Headers["Content-Range"] = $"bytes {from}-{to}/{Content.Length}";
            if (ContentDisposition is not null) res.Headers["Content-Disposition"] = ContentDisposition;
            res.ContentType = "application/octet-stream";
            long length = to - from + 1;
            if (SendContentLength) res.ContentLength64 = length;
            else res.SendChunked = true;

            bool fail = FailEveryNth > 0 && n % FailEveryNth == 0 && length > 2;
            long limit = fail ? length / 2 : length;
            long sent = 0;
            while (sent < limit)
            {
                if (Offline) { res.Abort(); return; }
                int chunk = (int)Math.Min(64 * 1024, limit - sent);
                await res.OutputStream.WriteAsync(Content.AsMemory((int)(from + sent), chunk));
                sent += chunk;
                Interlocked.Add(ref _bytesSent, chunk);
                if (n == SlowRequestNumber) await Task.Delay(3000);
                else if (ChunkDelayMs > 0) await Task.Delay(ChunkDelayMs);
            }
            if (fail) { res.Abort(); return; }
            res.Close();
        }
        catch
        {
            try { res.Abort(); } catch { }
        }
        finally
        {
            Interlocked.Decrement(ref _concurrent);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value
               && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
    }
}
