namespace MatDown.Services.Downloads;

/// <summary>
/// The speed limit of the whole downloader: one token bucket that every downloader (every Usenet connection, every http stream, yt-dlp through its own option) draws
/// from before it writes a block. The limit can change at any time (the queue page, the API, the window of the day); 0 = no limit. A bucket holds at most a quarter of
/// a second of the limit, so a burst after a pause stays small.
/// </summary>
public sealed class SpeedLimiter
{
    private readonly object _gate = new();
    private long _bytesPerSecond;
    private double _tokens;
    private long _lastTicks = DateTime.UtcNow.Ticks;

    /// <summary>The limit in bytes per second in force now (0 = none).</summary>
    public long BytesPerSecond => Interlocked.Read(ref _bytesPerSecond);

    public void SetLimit(long bytesPerSecond)
    {
        lock (_gate)
        {
            Interlocked.Exchange(ref _bytesPerSecond, Math.Max(0, bytesPerSecond));
            _tokens = Math.Min(_tokens, Capacity);
            _lastTicks = DateTime.UtcNow.Ticks;
        }
    }

    /// <summary>Waits until <paramref name="bytes"/> may be written. Large blocks are taken in parts, so other connections get their turn.</summary>
    public async ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        var left = (long)bytes;
        while (left > 0)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan delay;
            lock (_gate)
            {
                var limit = BytesPerSecond;
                if (limit <= 0)
                {
                    return;
                }

                Refill(limit);
                var chunk = Math.Min(left, Math.Max(1, (long)Capacity));
                if (_tokens >= chunk)
                {
                    _tokens -= chunk;
                    left -= chunk;
                    continue;
                }

                var missing = chunk - _tokens;
                delay = TimeSpan.FromSeconds(Math.Clamp(missing / limit, 0.005, 0.5));
            }

            await Task.Delay(delay, ct);
        }
    }

    private double Capacity => Math.Max(16 * 1024, BytesPerSecond / 4.0);

    private void Refill(long limit)
    {
        var now = DateTime.UtcNow.Ticks;
        var seconds = (now - _lastTicks) / (double)TimeSpan.TicksPerSecond;
        _lastTicks = now;
        _tokens = Math.Min(Capacity, _tokens + (seconds * limit));
    }

    /// <summary>
    /// The limit in KB/s in force at <paramref name="utcNow"/>: the window of the day (<paramref name="from"/>–<paramref name="to"/>, <c>HH:mm</c> in
    /// <paramref name="timeZone"/>, across midnight when from is after to) with its own limit, else the normal one.
    /// </summary>
    public static int LimitAt(DateTime utcNow, int normalKbps, int scheduledKbps, string? from, string? to, string? timeZone)
    {
        if (scheduledKbps <= 0 || !TimeOnly.TryParse(from, out var start) || !TimeOnly.TryParse(to, out var end) || start == end)
        {
            return normalKbps;
        }

        var zone = Dates.Zone(timeZone);
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), zone));
        var inside = start < end ? local >= start && local < end : local >= start || local < end;
        return inside ? scheduledKbps : normalKbps;
    }
}
