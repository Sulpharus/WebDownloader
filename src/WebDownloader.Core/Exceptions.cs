namespace WebDownloader.Core;

/// <summary>A failure with a user-facing message. <see cref="Retryable"/> ones (network gone, file locked…)
/// are re-queued automatically; the rest (HTTP 404, disk full, checksum mismatch) need the user.</summary>
public sealed class DownloadException : Exception
{
    public bool Retryable { get; }

    public DownloadException(string message, Exception? inner = null, bool retryable = false) : base(message, inner)
        => Retryable = retryable;
}

/// <summary>The remote file changed or stopped honouring ranges; the download must start over.</summary>
internal sealed class RestartRequiredException : Exception
{
    public RestartRequiredException(string message) : base(message) { }
}

/// <summary>Retryable HTTP status (408/429/5xx), optionally carrying the server's Retry-After.</summary>
internal sealed class TransientHttpException : Exception
{
    public TimeSpan? RetryAfter { get; }
    /// <summary>429/503: the server is limiting us, so more connections make things worse.</summary>
    public bool IsThrottle { get; }
    public TransientHttpException(string message, TimeSpan? retryAfter, bool isThrottle) : base(message)
    {
        RetryAfter = retryAfter;
        IsThrottle = isThrottle;
    }
}

/// <summary>This connection is far slower than its siblings; reconnecting usually lands on a better route or node.</summary>
internal sealed class SlowConnectionException : Exception
{
    public SlowConnectionException(string message) : base(message) { }
}

/// <summary>A throttled connection gives its range back to the remaining connections and retires.</summary>
internal sealed class ConnectionYieldException : Exception
{
    public ConnectionYieldException(Exception inner) : base("Connection retired after server throttling", inner) { }
}
