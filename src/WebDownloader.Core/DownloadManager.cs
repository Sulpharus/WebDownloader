using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;

namespace WebDownloader.Core;

public sealed class AddOptions
{
    public string? FileName { get; init; }
    public int Connections { get; init; } = 8;
    public string? Referer { get; init; }
    public string? Cookie { get; init; }
    /// <summary>The browser's user agent, for links whose cookies are bound to it; null = engine default.</summary>
    public string? UserAgent { get; init; }
    public string? ExpectedSha256 { get; init; }
    public bool Start { get; init; } = true;
}

/// <summary>
/// Owns the download list, the queue (max concurrent), persistence and the shared HttpClient.
/// Thread-safe; events fire on thread-pool threads.
/// </summary>
public sealed class DownloadManager : IDisposable
{
    private readonly object _sync = new();
    private readonly object _saveSync = new();
    private readonly List<DownloadItem> _items = new();
    private readonly Dictionary<Guid, DownloadTask> _running = new();
    private readonly string _stateFile;
    private readonly Timer _timer;
    private readonly Stopwatch _tickClock = Stopwatch.StartNew();
    private bool _dirty;
    private int _ticks;
    private bool _shuttingDown;

    public DownloadManager(string stateFile, EngineOptions? options = null, HttpMessageHandler? handler = null)
    {
        _stateFile = stateFile;
        Options = options ?? new EngineOptions();
        Http = new HttpClient(handler ?? CreateHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _timer = new Timer(_ => Tick(), null, 1000, 1000);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    // ------------------------------------------------------------------ network recovery

    private CancellationTokenSource _wake = new();
    private long _wakeAtTicks; // Environment.TickCount64 when a debounced wake is due; 0 = none

    private void OnNetworkChanged(object? sender, EventArgs e) => NotifyNetworkChanged();

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) NotifyNetworkChanged();
    }

    /// <summary>
    /// Network came back, adapter switched, or the PC woke from sleep: retry everything that is waiting now
    /// instead of sitting out its back-off. Debounced, because these events arrive in bursts while links settle.
    /// </summary>
    public void NotifyNetworkChanged() => Interlocked.Exchange(ref _wakeAtTicks, Environment.TickCount64 + 3000);

    private void WakeWaiters()
    {
        Interlocked.Exchange(ref _wake, new CancellationTokenSource()).Cancel();
        lock (_sync)
        {
            foreach (var item in _items)
            {
                if (item.Status != DownloadStatus.Waiting) continue;
                item.Status = DownloadStatus.Queued;
                item.NextRetryUtc = null;
                _dirty = true;
            }
        }
        Pump();
    }

    /// <summary>Retry back-off used by connections; ends early on a network change.</summary>
    internal async Task DelayForRetryAsync(TimeSpan delay, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, Volatile.Read(ref _wake).Token);
        try { await Task.Delay(delay, linked.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    private TimeSpan AutoRetryDelay(int attempt)
    {
        double seconds = Options.FirstAutoRetryDelay.TotalSeconds * Math.Pow(2, Math.Min(attempt - 1, 16));
        return TimeSpan.FromSeconds(Math.Min(seconds, Options.MaxAutoRetryDelay.TotalSeconds));
    }

    public EngineOptions Options { get; }
    public RateLimiter Limiter { get; } = new();
    internal HttpClient Http { get; }

    public event Action<DownloadItem>? ItemAdded;
    public event Action<DownloadItem>? ItemRemoved;
    public event Action<DownloadItem>? ItemCompleted;
    public event Action<DownloadItem>? ItemFailed;

    public IReadOnlyList<DownloadItem> Items { get { lock (_sync) return _items.ToList(); } }

    public double TotalBytesPerSecond
    {
        get { lock (_sync) return _running.Values.Sum(t => t.Item.BytesPerSecond); }
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AutomaticDecompression = DecompressionMethods.None,
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 20,
        ConnectTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), // pick up DNS/CDN changes after network switches
        MaxConnectionsPerServer = int.MaxValue,
        UseCookies = false, // per-download Cookie header instead
        UseProxy = true,    // honours the Windows system proxy
    };

    // ------------------------------------------------------------------ lifecycle

    public void Load(bool resumeUnfinished)
    {
        var items = JsonStore.Read<List<DownloadItem>>(_stateFile) ?? new();
        lock (_sync)
        {
            foreach (var item in items)
            {
                if (item.Status is DownloadStatus.Downloading or DownloadStatus.Queued or DownloadStatus.Waiting)
                {
                    item.Status = resumeUnfinished ? DownloadStatus.Queued : DownloadStatus.Paused;
                    item.NextRetryUtc = null;
                }
                _items.Add(item);
            }
        }
        Pump();
    }

    public async Task ShutdownAsync()
    {
        List<DownloadTask> tasks;
        lock (_sync)
        {
            _shuttingDown = true;
            tasks = _running.Values.ToList();
        }
        foreach (var t in tasks) t.Cancel(StopReason.Shutdown);
        await Task.WhenAny(Task.WhenAll(tasks.Select(t => t.Completion)), Task.Delay(TimeSpan.FromSeconds(8)));
        Save();
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _timer.Dispose();
        Http.Dispose();
    }

    // ------------------------------------------------------------------ page scanning

    public Task<ScanResult> ScanPageAsync(string pageUrl, string? cookie = null, CancellationToken ct = default) =>
        LinkScanner.ScanAsync(Http, pageUrl, Options.UserAgent, cookie, ct);

    /// <summary>Size of a remote file via a 1-byte range request (null if the server won't say). Never throws.</summary>
    public async Task<long?> GetRemoteSizeAsync(string url, string? referer = null, CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", Options.UserAgent);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            if (!string.IsNullOrWhiteSpace(referer)) request.Headers.TryAddWithoutValidation("Referer", referer);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentRange is { HasLength: true } cr) return cr.Length;
            return response.StatusCode == HttpStatusCode.OK ? response.Content.Headers.ContentLength : null;
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ commands

    public DownloadItem Add(string url, string directory, AddOptions? options = null)
    {
        options ??= new AddOptions();
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException($"Not an http(s) URL: {url}");

        var item = new DownloadItem
        {
            Url = uri.AbsoluteUri,
            Directory = directory,
            FileName = string.IsNullOrWhiteSpace(options.FileName) ? null : FileNameHelper.Sanitize(options.FileName),
            MaxConnections = Math.Clamp(options.Connections, 1, 32),
            Referer = options.Referer,
            Cookie = options.Cookie,
            UserAgent = string.IsNullOrWhiteSpace(options.UserAgent) ? null : options.UserAgent,
            ExpectedSha256 = string.IsNullOrWhiteSpace(options.ExpectedSha256) ? null : options.ExpectedSha256.Trim(),
            Status = options.Start ? DownloadStatus.Queued : DownloadStatus.Paused,
        };
        item.FileNameFromUser = item.FileName is not null;

        lock (_sync)
        {
            _items.Add(item);
            _dirty = true;
        }
        ItemAdded?.Invoke(item);
        Pump();
        return item;
    }

    public void Resume(DownloadItem item)
    {
        lock (_sync)
        {
            if (item.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Waiting)
            {
                item.Status = DownloadStatus.Queued;
                item.Error = null;
                item.NextRetryUtc = null;
                item.AutoRetryCount = 0;
                _dirty = true;
            }
        }
        Pump();
    }

    public void Pause(DownloadItem item)
    {
        lock (_sync)
        {
            if (_running.TryGetValue(item.Id, out var task)) task.Cancel(StopReason.Pause);
            else if (item.Status is DownloadStatus.Queued or DownloadStatus.Waiting)
            {
                item.Status = DownloadStatus.Paused;
                item.NextRetryUtc = null;
            }
            _dirty = true;
        }
    }

    public void PauseAll()
    {
        foreach (var item in Items) Pause(item);
    }

    public void ResumeAll()
    {
        foreach (var item in Items.Where(i => i.Status is DownloadStatus.Paused or DownloadStatus.Waiting)) Resume(item);
    }

    /// <summary>Removes from the list and deletes the partial file. The finished file (if any) is left alone.</summary>
    public async Task RemoveAsync(DownloadItem item)
    {
        DownloadTask? task;
        lock (_sync)
        {
            if (!_items.Remove(item)) return;
            _running.TryGetValue(item.Id, out task);
            _dirty = true;
        }
        if (task is not null)
        {
            task.Cancel(StopReason.Remove);
            await task.Completion;
        }
        if (item.Status != DownloadStatus.Completed) TryDelete(item.PartPath);
        ItemRemoved?.Invoke(item);
        Pump();
    }

    /// <summary>Discards progress and downloads again from zero.</summary>
    public async Task RestartAsync(DownloadItem item)
    {
        await StopAndWaitAsync(item);
        if (item.Status != DownloadStatus.Completed) TryDelete(item.PartPath);
        lock (_sync)
        {
            item.ResetProgress();
            item.Status = DownloadStatus.Queued;
            item.Error = null;
            item.CompletedUtc = null;
            _dirty = true;
        }
        Pump();
    }

    /// <summary>Points an unfinished download at a fresh link (e.g. expired signed URL) and keeps its progress.</summary>
    public async Task UpdateUrlAsync(DownloadItem item, string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException($"Not an http(s) URL: {url}");
        await StopAndWaitAsync(item);
        lock (_sync)
        {
            item.Url = uri.AbsoluteUri;
            // A mirror or re-signed link usually carries a different ETag for the same bytes;
            // the Content-Range length check still guards against a different file.
            item.ETag = null;
            item.LastModified = null;
            if (item.Status != DownloadStatus.Completed) { item.Status = DownloadStatus.Queued; item.Error = null; }
            _dirty = true;
        }
        Pump();
    }

    private async Task StopAndWaitAsync(DownloadItem item)
    {
        DownloadTask? task;
        lock (_sync) _running.TryGetValue(item.Id, out task);
        if (task is null) return;
        task.Cancel(StopReason.Pause);
        await task.Completion;
    }

    // ------------------------------------------------------------------ scheduling

    private void Pump()
    {
        lock (_sync)
        {
            if (_shuttingDown) return;
            int slots = Math.Max(1, Options.MaxConcurrentDownloads) - _running.Count;
            foreach (var item in _items)
            {
                if (slots <= 0) break;
                if (item.Status != DownloadStatus.Queued || _running.ContainsKey(item.Id)) continue;
                StartTask(item);
                slots--;
            }
        }
    }

    /// <summary>Re-evaluates the queue, e.g. after MaxConcurrentDownloads changed.</summary>
    public void Reschedule() => Pump();

    private void StartTask(DownloadItem item)
    {
        var task = new DownloadTask(item, this) { LastBytes = item.DownloadedBytes };
        _running[item.Id] = task;
        item.Status = DownloadStatus.Downloading;
        item.Error = null;
        _dirty = true;
        task.Completion = Task.Run(() => RunTaskAsync(task));
    }

    private async Task RunTaskAsync(DownloadTask task)
    {
        Exception? error = null;
        bool completed = false;
        long startBytes = task.Item.DownloadedBytes;
        try
        {
            await task.RunAsync();
            completed = true;
        }
        catch (Exception) when (task.IsCancelled) { } // anything thrown while stopping is just the stop
        catch (Exception ex) { error = ex; }

        var item = task.Item;
        bool failedForGood = false;
        lock (_sync)
        {
            _running.Remove(item.Id);
            item.BytesPerSecond = 0;
            item.StatusDetail = null;
            if (completed)
            {
                item.Status = DownloadStatus.Completed;
                item.CompletedUtc = DateTime.UtcNow;
                item.AutoRetryCount = 0;
                item.NextRetryUtc = null;
                item.CollapseSegments();
            }
            else if (error is null)
            {
                item.Status = task.StopReason == StopReason.Shutdown ? DownloadStatus.Queued : DownloadStatus.Paused;
            }
            else
            {
                item.Error = error is DownloadException ? error.Message : $"{error.GetType().Name}: {error.Message}";
                // Unexpected exceptions (not a DownloadException) are treated as recoverable too:
                // retrying later is cheap, losing a download to a one-off glitch is not.
                bool retryable = error is not DownloadException { Retryable: false };
                if (retryable && Options.AutoRetry && !_shuttingDown)
                {
                    // Progress during this run means the problem is intermittent: restart the back-off.
                    item.AutoRetryCount = item.DownloadedBytes > startBytes ? 1 : item.AutoRetryCount + 1;
                    item.NextRetryUtc = DateTime.UtcNow + AutoRetryDelay(item.AutoRetryCount);
                    item.Status = DownloadStatus.Waiting;
                    Log.Info($"Will retry {item.FileName ?? item.Url} at {item.NextRetryUtc:HH:mm:ss}: {item.Error}");
                }
                else
                {
                    item.Status = DownloadStatus.Failed;
                    failedForGood = true;
                    Log.Error($"Download failed: {item.Url}", error);
                }
            }
            _dirty = true;
        }

        if (task.StopReason != StopReason.Remove)
        {
            if (completed) ItemCompleted?.Invoke(item);
            else if (failedForGood) ItemFailed?.Invoke(item);
        }
        Pump();
    }

    // ------------------------------------------------------------------ naming

    private bool IsNameTaken(DownloadItem self, string directory, string name)
    {
        var full = Path.Combine(directory, name);
        if (File.Exists(full) || File.Exists(full + ".wdpart")) return true;
        return _items.Any(o => !ReferenceEquals(o, self)
            && o.Status != DownloadStatus.Completed
            && o.FullPath is { } p
            && string.Equals(Path.GetFullPath(p), Path.GetFullPath(full), StringComparison.OrdinalIgnoreCase));
    }

    internal string ReserveFileName(DownloadItem item, string desired)
    {
        lock (_sync)
        {
            var name = FileNameHelper.MakeUnique(desired, n => IsNameTaken(item, item.Directory, n));
            item.FileName = name;
            _dirty = true;
            return name;
        }
    }

    /// <summary>Final name for the finished file; differs from FileName only if something appeared there meanwhile.</summary>
    internal string ReserveFinalName(DownloadItem item)
    {
        lock (_sync)
        {
            var name = item.FileName!;
            return FileNameHelper.MakeUnique(name, n => File.Exists(Path.Combine(item.Directory, n)));
        }
    }

    // ------------------------------------------------------------------ persistence & speed

    private void Tick()
    {
        try
        {
            double seconds = _tickClock.Elapsed.TotalSeconds;
            _tickClock.Restart();
            bool anyRunning;
            lock (_sync)
            {
                anyRunning = _running.Count > 0;
                foreach (var t in _running.Values)
                {
                    long now = t.Item.DownloadedBytes;
                    double instant = Math.Max(0, now - t.LastBytes) / Math.Max(0.1, seconds);
                    t.LastBytes = now;
                    var item = t.Item;
                    item.BytesPerSecond = item.BytesPerSecond <= 0 ? instant : item.BytesPerSecond * 0.7 + instant * 0.3;
                }
            }

            // Debounced network-change wake, then any Waiting download whose back-off has elapsed.
            long wakeAt = Interlocked.Read(ref _wakeAtTicks);
            if (wakeAt != 0 && Environment.TickCount64 >= wakeAt && Interlocked.CompareExchange(ref _wakeAtTicks, 0, wakeAt) == wakeAt)
                WakeWaiters();

            bool due = false;
            var utcNow = DateTime.UtcNow;
            lock (_sync)
            {
                foreach (var item in _items)
                {
                    if (item.Status == DownloadStatus.Waiting && item.NextRetryUtc is { } at && at <= utcNow)
                    {
                        item.Status = DownloadStatus.Queued;
                        item.NextRetryUtc = null;
                        _dirty = due = true;
                    }
                }
            }
            if (due) Pump();

            _ticks++;
            int checkpointTicks = Math.Max(1, (int)Options.CheckpointInterval.TotalSeconds);
            if (_dirty || (anyRunning && _ticks % checkpointTicks == 0)) Save();
        }
        catch (Exception ex)
        {
            Log.Error("Manager tick failed", ex);
        }
    }

    public void Save()
    {
        lock (_saveSync)
        {
            List<DownloadItem> snapshot;
            List<DownloadTask> running;
            lock (_sync)
            {
                _dirty = false;
                snapshot = _items.Select(i => i.Snapshot()).ToList();
                running = _running.Values.ToList();
            }
            // Snapshot first, then flush: every byte the snapshot claims is on disk before the state file says so.
            foreach (var t in running) t.FlushToDisk();
            try
            {
                JsonStore.Write(_stateFile, snapshot);
            }
            catch (Exception ex)
            {
                _dirty = true;
                Log.Error("Could not save download list", ex);
            }
        }
    }

    private static void TryDelete(string? path)
    {
        try { if (path is not null && File.Exists(path)) File.Delete(path); } catch { }
    }
}
