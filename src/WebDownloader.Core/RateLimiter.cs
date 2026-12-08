using System.Diagnostics;

namespace WebDownloader.Core;

/// <summary>Global token bucket shared by every connection. Limit 0 = unlimited.</summary>
public sealed class RateLimiter
{
    private readonly object _sync = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _limit;
    private double _tokens;
    private double _last;

    public long BytesPerSecond
    {
        get => Volatile.Read(ref _limit);
        set
        {
            lock (_sync)
            {
                _limit = Math.Max(0, value);
                _tokens = 0;
                _last = _clock.Elapsed.TotalSeconds;
            }
        }
    }

    public ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        if (Volatile.Read(ref _limit) <= 0) return ValueTask.CompletedTask; // unlimited: no lock on the hot path
        TimeSpan delay;
        lock (_sync)
        {
            if (_limit <= 0) return ValueTask.CompletedTask;
            double now = _clock.Elapsed.TotalSeconds;
            _tokens = Math.Min(_limit, _tokens + (now - _last) * _limit);
            _last = now;
            _tokens -= bytes;
            if (_tokens >= 0) return ValueTask.CompletedTask;
            delay = TimeSpan.FromSeconds(-_tokens / _limit);
        }
        return new ValueTask(Task.Delay(delay, ct));
    }
}
