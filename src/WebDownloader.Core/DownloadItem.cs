using System.Text.Json.Serialization;

namespace WebDownloader.Core;

public enum DownloadStatus
{
    Queued,
    Downloading,
    Paused,
    Completed,
    Failed,
    /// <summary>Failed for a recoverable reason (network, server); re-queued automatically at <see cref="DownloadItem.NextRetryUtc"/>.</summary>
    Waiting,
}

/// <summary>A contiguous byte range of the file fetched by one connection. End is inclusive; null = unknown length.</summary>
public sealed class Segment
{
    public long Start { get; set; }
    public long? End { get; set; }
    public long Downloaded { get; set; }

    [JsonIgnore] internal readonly object Sync = new();
    [JsonIgnore] internal bool Active;
    /// <summary>Measured speed of the connection currently working this range (bytes/s, 0 = not yet known).</summary>
    [JsonIgnore] internal double Rate;
    /// <summary>Cancels the connection working this range (used when its whole remainder is taken over).</summary>
    [JsonIgnore] internal CancellationTokenSource? Owner;

    [JsonIgnore] public long Position => Start + Downloaded;
    [JsonIgnore] public long Remaining => End is long e ? e - Position + 1 : long.MaxValue;
    [JsonIgnore] public bool IsComplete => End is long e && Position > e;

    internal Segment Clone()
    {
        lock (Sync) return new Segment { Start = Start, End = End, Downloaded = Downloaded };
    }
}

public sealed class DownloadItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Url { get; set; } = "";
    public string? Referer { get; set; }
    public string? Cookie { get; set; }
    public string? UserAgent { get; set; }
    public string? ExpectedSha256 { get; set; }

    public string Directory { get; set; } = "";
    public string? FileName { get; set; }
    public bool FileNameFromUser { get; set; }

    public long TotalBytes { get; set; } = -1;
    public bool SupportsRange { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }

    public int MaxConnections { get; set; } = 8;
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public string? Error { get; set; }
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }
    public int AutoRetryCount { get; set; }
    public DateTime? NextRetryUtc { get; set; }

    public List<Segment> Segments { get; set; } = new();

    // ---- runtime only ----
    [JsonIgnore] internal readonly object SegmentsSync = new();
    [JsonIgnore] internal int ActiveConnectionCount;
    [JsonIgnore] public int ActiveConnections => Volatile.Read(ref ActiveConnectionCount);
    [JsonIgnore] public double BytesPerSecond { get; internal set; }
    /// <summary>Transient info such as "Retrying (3)…" or "Verifying checksum…".</summary>
    [JsonIgnore] public string? StatusDetail { get; internal set; }

    [JsonIgnore]
    public long DownloadedBytes
    {
        get
        {
            lock (SegmentsSync)
            {
                long sum = 0;
                foreach (var s in Segments) sum += s.Downloaded;
                return sum;
            }
        }
    }

    [JsonIgnore] public string? FullPath => FileName is null ? null : Path.Combine(Directory, FileName);
    [JsonIgnore] public string? PartPath => FullPath is null ? null : FullPath + ".wdpart";

    /// <summary>Consistent copy for persistence while workers are writing.</summary>
    internal DownloadItem Snapshot()
    {
        var copy = (DownloadItem)MemberwiseClone();
        lock (SegmentsSync) copy.Segments = Segments.Select(s => s.Clone()).ToList();
        return copy;
    }

    /// <summary>A finished file needs no range bookkeeping: keep the state file and progress sums tiny.</summary>
    internal void CollapseSegments()
    {
        lock (SegmentsSync)
        {
            Segments = TotalBytes > 0
                ? new List<Segment> { new() { Start = 0, End = TotalBytes - 1, Downloaded = TotalBytes } }
                : new List<Segment>();
        }
    }

    internal void ResetProgress()
    {
        lock (SegmentsSync) Segments.Clear();
        TotalBytes = -1;
        SupportsRange = false;
        ETag = null;
        LastModified = null;
        if (!FileNameFromUser) FileName = null;
    }
}
