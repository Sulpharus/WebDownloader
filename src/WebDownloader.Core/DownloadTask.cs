using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace WebDownloader.Core;

internal enum StopReason { None, Pause, Remove, Shutdown }

/// <summary>
/// Runs one download: probe → allocate → N connections over byte ranges → verify → rename.
/// Connections that finish early steal half of the largest remaining range (dynamic splitting),
/// so slow tails don't leave bandwidth idle. Every connection retries independently with back-off.
/// </summary>
internal sealed class DownloadTask
{
    private const int BufferSize = 128 * 1024;

    private readonly DownloadItem _item;
    private readonly DownloadManager _manager;
    private readonly CancellationTokenSource _cts = new();
    private FileStream? _file;

    public DownloadTask(DownloadItem item, DownloadManager manager)
    {
        _item = item;
        _manager = manager;
    }

    public DownloadItem Item => _item;
    public StopReason StopReason { get; private set; }
    public bool IsCancelled => _cts.IsCancellationRequested;
    public Task Completion { get; set; } = Task.CompletedTask;
    internal long LastBytes;

    private EngineOptions Options => _manager.Options;

    public void Cancel(StopReason reason)
    {
        if (StopReason == StopReason.None) StopReason = reason;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Makes bytes already reported as downloaded durable before the state file claims them.</summary>
    public void FlushToDisk()
    {
        try { _file?.Flush(flushToDisk: true); } catch { /* closed or closing */ }
    }

    public async Task RunAsync()
    {
        var ct = _cts.Token;
        int restarts = 0;
        while (true)
        {
            try
            {
                if (_item.FileName is null || _item.TotalBytes < 0 || _item.Segments.Count == 0)
                {
                    // Starting from scratch: a stale part file would only collide with the name reservation.
                    TryDelete(_item.PartPath);
                    lock (_item.SegmentsSync) _item.Segments.Clear();
                    await ProbeAsync(ct);
                }
                OpenFile();
                await RunConnectionsAsync(ct);
                await FinishAsync(ct);
                return;
            }
            catch (RestartRequiredException ex) when (restarts++ < 2 && !ct.IsCancellationRequested)
            {
                Log.Info($"Restarting {_item.Url}: {ex.Message}");
                CloseFile();
                TryDelete(_item.PartPath);
                _item.ResetProgress();
            }
            finally
            {
                CloseFile();
                Interlocked.Exchange(ref _handoff, null)?.Dispose();
            }
        }
    }

    /// <summary>
    /// The probe asks for "bytes=0-", which is exactly what the first range needs. Instead of throwing that
    /// response away (and paying another connect + TLS handshake), the connection that starts at offset 0 reads it.
    /// </summary>
    private HttpResponseMessage? _handoff;

    // ------------------------------------------------------------------ probe

    private async Task ProbeAsync(CancellationToken ct)
    {
        _item.StatusDetail = "Connecting…";
        await WithRetriesAsync(async () =>
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(Options.StallTimeout);
            using var request = CreateRequest();
            request.Headers.Range = new RangeHeaderValue(0, null);

            var response = await SendAsync(request, attempt, ct);
            try
            {
                EnsureSuccess(response);
                ReadProbe(response, request);
                Interlocked.Exchange(ref _handoff, response)?.Dispose();
                response = null;
            }
            finally
            {
                response?.Dispose();
            }
        }, ct, progressed: () => false);

        CheckFreeSpace(_item.TotalBytes);
        BuildSegments();
        _item.StatusDetail = null;
    }

    private void ReadProbe(HttpResponseMessage response, HttpRequestMessage request)
    {
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode == HttpStatusCode.PartialContent && range is { HasLength: true, From: 0 })
        {
            _item.SupportsRange = true;
            _item.TotalBytes = range.Length!.Value;
        }
        else
        {
            _item.SupportsRange = false;
            _item.TotalBytes = response.Content.Headers.ContentLength ?? -1;
        }
        _item.ETag = response.Headers.ETag is { IsWeak: false } etag ? etag.ToString() : null;
        _item.LastModified = response.Content.Headers.LastModified?.ToString("R");

        var name = _item.FileNameFromUser && _item.FileName is not null
            ? _item.FileName
            : FileNameHelper.FromResponse(response, request.RequestUri!);
        _item.FileName = _manager.ReserveFileName(_item, name);
    }

    private void BuildSegments()
    {
        var segments = new List<Segment>();
        long total = _item.TotalBytes;
        if (total > 0 && _item.SupportsRange)
        {
            long maxByMin = Math.Max(1, total / Math.Max(1, Options.MinSegmentSize));
            int n = (int)Math.Clamp(Math.Min(_item.MaxConnections, maxByMin), 1, 64);
            long size = total / n;
            for (int i = 0; i < n; i++)
            {
                long start = i * size;
                long end = i == n - 1 ? total - 1 : start + size - 1;
                segments.Add(new Segment { Start = start, End = end });
            }
        }
        else if (total != 0)
        {
            segments.Add(new Segment { Start = 0, End = total > 0 ? total - 1 : null });
        }
        lock (_item.SegmentsSync) _item.Segments = segments;
    }

    private void CheckFreeSpace(long total)
    {
        if (total <= 0) return;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_item.Directory));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return;
            var free = new DriveInfo(root).AvailableFreeSpace;
            if (free < total - _item.DownloadedBytes)
                throw new DownloadException($"Not enough disk space on {root} (needs {Format.Bytes(total)}, {Format.Bytes(free)} free)");
        }
        catch (DownloadException) { throw; }
        catch { /* unknown drive type: let the write fail if it must */ }
    }

    // ------------------------------------------------------------------ file

    private void OpenFile()
    {
        System.IO.Directory.CreateDirectory(_item.Directory);
        var part = _item.PartPath!;
        bool fresh = !File.Exists(part);
        if (fresh)
        {
            // Part file vanished (user deleted it?) — any recorded progress is void.
            lock (_item.SegmentsSync) foreach (var s in _item.Segments) s.Downloaded = 0;
        }

        try
        {
            _file = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
                bufferSize: 0, FileOptions.RandomAccess);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Often temporary: antivirus holding the file, external drive unplugged, network share offline.
            throw new DownloadException($"Cannot write to {part}: {ex.Message}", ex, retryable: true);
        }

        int segmentCount;
        lock (_item.SegmentsSync) segmentCount = _item.Segments.Count;
        if (fresh && segmentCount > 1 && _item.TotalBytes > 32L * 1024 * 1024)
            NativeFile.TrySetSparse(_file.SafeFileHandle, true);
    }

    private void CloseFile()
    {
        var f = Interlocked.Exchange(ref _file, null);
        if (f is null) return;
        try { f.Flush(flushToDisk: true); } catch { }
        f.Dispose();
    }

    private void Write(byte[] buffer, int count, long offset)
    {
        try
        {
            RandomAccess.Write(_file!.SafeFileHandle, buffer.AsSpan(0, count), offset);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DownloadException($"Disk write failed: {ex.Message}", ex, retryable: !IsDiskFull(ex));
        }
    }

    private static bool IsDiskFull(Exception ex)
    {
        int code = ex.HResult & 0xFFFF;
        return code is 112 /* ERROR_DISK_FULL */ or 39 /* ERROR_HANDLE_DISK_FULL */;
    }

    // ------------------------------------------------------------------ connections

    private async Task RunConnectionsAsync(CancellationToken ct)
    {
        int workers = _item.SupportsRange && _item.TotalBytes > 0 ? Math.Clamp(_item.MaxConnections, 1, 64) : 1;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? firstError = null;
        _workers = workers;

        async Task Worker()
        {
            try
            {
                while (!linked.Token.IsCancellationRequested)
                {
                    var segment = TryTakeWork();
                    if (segment is null)
                    {
                        // Nothing to take right now, but ranges are still in flight: stay around to steal
                        // a crawling tail later instead of leaving the endgame to one slow connection.
                        if (!AnyActive()) break;
                        await Task.Delay(500, linked.Token);
                        continue;
                    }
                    try { await DownloadSegmentAsync(segment, linked.Token); }
                    catch (ConnectionYieldException) { return; } // range stays unfinished; another worker picks it up
                    finally { lock (_item.SegmentsSync) segment.Active = false; }
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && linked.IsCancellationRequested))
            {
                Interlocked.CompareExchange(ref firstError, ex, null);
                linked.Cancel();
            }
            catch (OperationCanceledException) { }
        }

        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(Worker)));

        ct.ThrowIfCancellationRequested();
        if (firstError is not null) throw firstError;

        lock (_item.SegmentsSync)
        {
            if (_item.Segments.Any(s => !s.IsComplete))
                throw new IOException("Download ended with unfinished ranges");
        }
    }

    private static bool IsSegmentComplete(Segment s)
    {
        lock (s.Sync) return s.IsComplete;
    }

    private bool AnyActive()
    {
        lock (_item.SegmentsSync) return _item.Segments.Any(s => s.Active && !s.IsComplete);
    }

    private int _workers;
    private volatile bool _throttled;

    /// <summary>
    /// After the server has throttled us, every new range costs another rate-limited request. So fold the
    /// untouched ranges directly after <paramref name="s"/> into it and fetch them with one request.
    /// Caller holds SegmentsSync.
    /// </summary>
    private void AbsorbFollowingUntouched(Segment s)
    {
        while (true)
        {
            long nextStart;
            lock (s.Sync)
            {
                if (s.End is not long end) return;
                nextStart = end + 1;
            }
            var next = _item.Segments.FirstOrDefault(n => n.Start == nextStart);
            if (next is null || next.Active || next.Downloaded > 0) return;
            _item.Segments.Remove(next);
            lock (s.Sync) s.End = next.End;
        }
    }

    /// <summary>Atomically retires one worker, but never the last one.</summary>
    private bool TryRetireWorker()
    {
        while (true)
        {
            int w = Volatile.Read(ref _workers);
            if (w <= 1) return false;
            if (Interlocked.CompareExchange(ref _workers, w - 1, w) == w) return true;
        }
    }

    /// <summary>
    /// Endgame: ranges are too small to split, but one may sit on a crawling connection while everyone else is idle.
    /// If a fresh connection at the best speed seen would finish it in under half the time, take the whole rest.
    /// Caller holds SegmentsSync.
    /// </summary>
    private Segment? TryStealTail()
    {
        double best = _bestRate;
        if (best <= 0) return null;

        Segment? victim = null;
        double worstEta = 0;
        foreach (var s in _item.Segments)
        {
            if (!s.Active) continue;
            long remaining;
            double rate;
            lock (s.Sync) { remaining = s.Remaining; rate = s.Rate; }
            if (rate <= 0 || remaining <= 0 || remaining == long.MaxValue) continue;
            double eta = remaining / rate;
            double freshEta = remaining / best + 1.0; // +1 s for connect/TLS
            if (eta > 3 && eta > 2 * freshEta && eta > worstEta) { victim = s; worstEta = eta; }
        }
        if (victim is null) return null;

        lock (victim.Sync)
        {
            long pos = victim.Position;
            if (victim.End is not long end || end < pos) return null;
            var taken = new Segment { Start = pos, End = end, Active = true };
            victim.End = pos - 1; // nothing left for the slow connection…
            try { victim.Owner?.Cancel(); } catch (ObjectDisposedException) { } // …so don't wait for its next read
            _item.Segments.Add(taken);
            Log.Info($"{_item.FileName}: took over {Format.Bytes(end - pos + 1)} from a connection at {Format.Speed(victim.Rate)}");
            return taken;
        }
    }

    /// <summary>Next unstarted range, or split the busiest range in half and take the back half.</summary>
    private Segment? TryTakeWork()
    {
        lock (_item.SegmentsSync)
        {
            foreach (var s in _item.Segments)
            {
                if (!s.Active && !s.IsComplete)
                {
                    s.Active = true;
                    if (_throttled) AbsorbFollowingUntouched(s);
                    return s;
                }
            }

            if (!_item.SupportsRange || _item.TotalBytes <= 0 || _throttled) return null;

            Segment? best = null;
            long bestRemaining = 0;
            foreach (var s in _item.Segments)
            {
                if (!s.Active) continue;
                long r;
                lock (s.Sync) r = s.Remaining;
                if (r > bestRemaining) { best = s; bestRemaining = r; }
            }
            if (_item.Segments.Count >= 256) return null;
            if (best is null || bestRemaining < 2 * Options.MinSegmentSize) return TryStealTail();

            lock (best.Sync)
            {
                long remaining = best.Remaining;
                if (remaining < 2 * Options.MinSegmentSize) return null;
                long mid = best.Position + remaining / 2;
                var tail = new Segment { Start = mid, End = best.End, Active = true };
                best.End = mid - 1; // the owning connection stops here on its next write
                _item.Segments.Add(tail);
                return tail;
            }
        }
    }

    private async Task DownloadSegmentAsync(Segment segment, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        Interlocked.Increment(ref _item.ActiveConnectionCount);
        try
        {
            long before = 0;
            await WithRetriesAsync(
                async () =>
                {
                    lock (segment.Sync) before = segment.Downloaded;
                    try
                    {
                        await TransferAsync(segment, buffer, ct);
                    }
                    catch (Exception) when (!ct.IsCancellationRequested && IsSegmentComplete(segment))
                    {
                        // Cancelled mid-connect because another connection took the rest: not a failure.
                    }
                },
                ct,
                progressed: () => { lock (segment.Sync) return segment.Downloaded > before; },
                onThrottled: ex =>
                {
                    _throttled = true;
                    if (TryRetireWorker()) throw new ConnectionYieldException(ex);
                });
        }
        finally
        {
            Interlocked.Decrement(ref _item.ActiveConnectionCount);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task TransferAsync(Segment segment, byte[] buffer, CancellationToken ct)
    {
        long position;
        long? end;
        lock (segment.Sync)
        {
            if (segment.IsComplete) return;
            if (!_item.SupportsRange) segment.Downloaded = 0; // no ranges: can only start over
            position = segment.Position;
            end = segment.End;
        }

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(Options.StallTimeout);
        lock (segment.Sync) { segment.Owner = attempt; segment.Rate = 0; }

        // Only the range starting at 0 may consume the probe's open "bytes=0-" response.
        var handoff = position == 0 ? Interlocked.Exchange(ref _handoff, null) : null;
        using var request = handoff is null ? CreateRequest() : null;
        if (request is not null && _item.SupportsRange)
        {
            request.Headers.Range = new RangeHeaderValue(position, end);
            AddIfRange(request);
        }

        using var response = handoff ?? await SendAsync(request!, attempt, ct);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
            && _item.TotalBytes > 0 && position >= _item.TotalBytes)
            return;

        EnsureSuccess(response);
        _item.StatusDetail = null; // a connection is flowing again

        if (_item.SupportsRange)
        {
            var cr = response.Content.Headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent)
                throw new RestartRequiredException("Server ignored the resume request (file changed on the server?)");
            if (cr is not null && ((cr.HasLength && cr.Length != _item.TotalBytes) || (cr.HasRange && cr.From != position)))
                throw new RestartRequiredException("Server returned a different file than before");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(attempt.Token);
        long started = Environment.TickCount64;
        long nextSlowCheck = started + (long)Options.SlowCheckAfter.TotalMilliseconds;
        long received = 0;
        while (true)
        {
            attempt.CancelAfter(Options.StallTimeout);
            int read;
            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), attempt.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lock (segment.Sync) if (segment.IsComplete) return; // remainder was taken over by a faster connection
                throw new TimeoutException($"No data for {Options.StallTimeout.TotalSeconds:0}s");
            }

            if (read == 0)
            {
                lock (segment.Sync)
                {
                    if (segment.End is null)
                    {
                        // Unknown length: EOF is the end.
                        segment.End = segment.Position - 1;
                        _item.TotalBytes = segment.Position;
                        return;
                    }
                    if (segment.IsComplete) return;
                }
                throw new IOException("Connection closed before the range was complete");
            }

            await _manager.Limiter.WaitAsync(read, ct);

            lock (segment.Sync)
            {
                long p = segment.Position;
                int n = segment.End is long e ? (int)Math.Min(read, e - p + 1) : read;
                if (n > 0)
                {
                    Write(buffer, n, p);
                    segment.Downloaded += n;
                }
                if (segment.IsComplete)
                {
                    // Fast connections often finish in well under a second; still learn their speed.
                    long elapsed = Environment.TickCount64 - started;
                    if (elapsed >= 50)
                    {
                        double rate = (received + read) * 1000.0 / elapsed;
                        if (rate > _bestRate) _bestRate = rate;
                    }
                    return; // also hit when another connection split our range
                }
            }

            received += read;
            long now = Environment.TickCount64;
            if (now - started >= 1000)
            {
                double rate = received * 1000.0 / (now - started);
                lock (segment.Sync) segment.Rate = rate;
                if (rate > _bestRate) _bestRate = rate;
            }
            if (now >= nextSlowCheck)
            {
                nextSlowCheck = now + 5000;
                ThrowIfSlow(segment, received, now - started);
            }
        }
    }

    /// <summary>Fastest single-connection speed seen in this download; what a fresh connection can hope for.</summary>
    private double _bestRate;

    private void ThrowIfSlow(Segment segment, long received, long elapsedMs)
    {
        // Not meaningful when the server or our own limiter is the cap, or with too few peers to compare.
        if (_throttled || _manager.Limiter.BytesPerSecond > 0) return;
        int active = _item.ActiveConnections;
        if (active < 3) return;
        lock (segment.Sync) if (segment.Remaining < Options.MinSegmentSize) return;

        double average = _item.BytesPerSecond / active;
        double mine = received * 1000.0 / Math.Max(1, elapsedMs);
        if (average > 64 * 1024 && mine < average * Options.SlowConnectionRatio)
            throw new SlowConnectionException($"{Format.Speed(mine)} vs {Format.Speed(average)} average");
    }

    // ------------------------------------------------------------------ finish

    private async Task FinishAsync(CancellationToken ct)
    {
        if (_item.TotalBytes >= 0 && _file is not null)
        {
            _file.SetLength(_item.TotalBytes);
            NativeFile.TrySetSparse(_file.SafeFileHandle, false);
        }
        CloseFile();

        var part = _item.PartPath!;
        if (!File.Exists(part)) File.Create(part).Dispose(); // zero-byte download

        if (!string.IsNullOrWhiteSpace(_item.ExpectedSha256))
        {
            _item.StatusDetail = "Verifying checksum…";
            string actual;
            await using (var fs = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
            if (!actual.Equals(_item.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new DownloadException($"SHA-256 mismatch (got {actual.ToLowerInvariant()})");
        }

        var final = _manager.ReserveFinalName(_item);
        File.Move(part, Path.Combine(_item.Directory, final));
        _item.FileName = final;
        _item.StatusDetail = null;
    }

    // ------------------------------------------------------------------ http helpers

    private HttpRequestMessage CreateRequest()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, _item.Url);
        request.Headers.TryAddWithoutValidation("User-Agent", _item.UserAgent ?? Options.UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity"); // byte ranges must map 1:1 to the file
        if (!string.IsNullOrWhiteSpace(_item.Referer)) request.Headers.TryAddWithoutValidation("Referer", _item.Referer);
        if (!string.IsNullOrWhiteSpace(_item.Cookie)) request.Headers.TryAddWithoutValidation("Cookie", _item.Cookie);
        return request;
    }

    private void AddIfRange(HttpRequestMessage request)
    {
        try
        {
            if (_item.ETag is not null)
                request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(_item.ETag));
            else if (_item.LastModified is not null && DateTimeOffset.TryParse(_item.LastModified, out var lm))
                request.Headers.IfRange = new RangeConditionHeaderValue(lm);
        }
        catch (FormatException) { /* odd validator; the Content-Range check still protects us */ }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationTokenSource attempt, CancellationToken ct)
    {
        try
        {
            return await _manager.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Server did not respond within {Options.StallTimeout.TotalSeconds:0}s");
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        int code = (int)response.StatusCode;
        if (code is >= 200 and < 300) return;

        var message = $"HTTP {code} {response.ReasonPhrase}".Trim();
        if (code is 408 or 429 or >= 500)
        {
            var ra = response.Headers.RetryAfter;
            TimeSpan? retryAfter = ra?.Delta ?? (ra?.Date is { } d ? d - DateTimeOffset.UtcNow : null);
            throw new TransientHttpException(message, retryAfter, isThrottle: code is 429 or 503);
        }
        if (code is 401 or 403 or 410)
            message += " — the link may have expired or needs a login. Use \"Update URL\" with a fresh link.";
        throw new DownloadException(message);
    }

    private static bool IsTransient(Exception ex) =>
        ex is TransientHttpException or HttpRequestException or TimeoutException
        || (ex is IOException && ex is not FileNotFoundException and not DirectoryNotFoundException);

    /// <summary>Retries transient failures with exponential back-off. The counter resets whenever an attempt made progress.</summary>
    private async Task WithRetriesAsync(Func<Task> action, CancellationToken ct, Func<bool> progressed,
        Action<Exception>? onThrottled = null)
    {
        int failures = 0;
        while (true)
        {
            try
            {
                await action();
                return;
            }
            catch (SlowConnectionException ex) when (!ct.IsCancellationRequested)
            {
                // Not a failure: progress is kept, reconnect straight away.
                Log.Info($"{_item.FileName}: recycling slow connection ({ex.Message})");
                failures = 0;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex))
            {
                if (ex is TransientHttpException { IsThrottle: true }) onThrottled?.Invoke(ex);
                if (progressed()) failures = 0;
                if (++failures > Options.MaxRetries)
                    throw new DownloadException($"Connection lost ({ex.Message})", ex, retryable: true);

                var delay = TimeSpan.FromSeconds(Math.Min(Options.MaxRetryDelay.TotalSeconds, Math.Pow(2, failures - 1)));
                if (ex is TransientHttpException { RetryAfter: { } ra } && ra > delay)
                    delay = ra < TimeSpan.FromMinutes(5) ? ra : TimeSpan.FromMinutes(5);
                delay += TimeSpan.FromMilliseconds(Random.Shared.Next(0, 500));

                _item.StatusDetail = $"Retrying ({failures}): {ex.Message}";
                Log.Info($"{_item.FileName ?? _item.Url}: attempt {failures} failed: {ex.Message}");
                await _manager.DelayForRetryAsync(delay, ct); // cut short when the network comes back
            }
        }
    }

    private static void TryDelete(string? path)
    {
        try { if (path is not null && File.Exists(path)) File.Delete(path); } catch { }
    }
}
