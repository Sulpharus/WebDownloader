namespace WebDownloader.Core;

/// <summary>Live-tunable engine settings. Read by running downloads on every use, so changes apply immediately.</summary>
public sealed class EngineOptions
{
    public int MaxConcurrentDownloads { get; set; } = 3;

    /// <summary>Consecutive failed attempts (without progress) per connection before the download is marked failed.</summary>
    public int MaxRetries { get; set; } = 30;

    public string UserAgent { get; set; } = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) WebDownloader/1.0";

    /// <summary>A connection that delivers no bytes for this long is dropped and retried.</summary>
    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Smallest range worth giving its own connection. Also the split threshold (x2) for dynamic splitting.</summary>
    public long MinSegmentSize { get; set; } = 1024 * 1024;

    /// <summary>Upper bound for the back-off between retries.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// When a connection exhausts its retries for a recoverable reason (network down, server errors), the download
    /// goes to Waiting and is re-queued after FirstAutoRetryDelay, doubling up to MaxAutoRetryDelay — indefinitely.
    /// </summary>
    public bool AutoRetry { get; set; } = true;
    public TimeSpan FirstAutoRetryDelay { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan MaxAutoRetryDelay { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// A connection is recycled when, after <see cref="SlowCheckAfter"/>, it runs below this fraction of the
    /// per-connection average of the whole download (only with 3+ connections and when not throttled).
    /// </summary>
    public double SlowConnectionRatio { get; set; } = 0.15;
    public TimeSpan SlowCheckAfter { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How often progress of running downloads is made durable (fsync + state file).</summary>
    public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromSeconds(10);
}
