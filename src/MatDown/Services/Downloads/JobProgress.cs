using MatDown.Data;

namespace MatDown.Services.Downloads;

/// <summary>
/// The live state of a running job, in memory (the database gets it every few seconds): bytes, the speed of the last seconds, the stage and a line of what happens.
/// Downloaders call <see cref="Add"/> for every block they write; it is thread-safe (Usenet writes from many connections at once).
/// </summary>
public sealed class JobProgress
{
    private readonly object _gate = new();
    private readonly Queue<(long Ticks, long Bytes)> _window = new();
    private long _downloaded;
    private long _total;
    private long _missing;

    public JobProgress(long jobId, long downloaded = 0, long total = 0)
    {
        JobId = jobId;
        _downloaded = downloaded;
        _total = total;
    }

    public long JobId { get; }

    public long Downloaded => Interlocked.Read(ref _downloaded);

    public long Total => Interlocked.Read(ref _total);

    /// <summary>Usenet: the bytes of articles no server had.</summary>
    public long Missing => Interlocked.Read(ref _missing);

    public DownloadStatus Stage { get; set; } = DownloadStatus.Downloading;

    /// <summary>A short line of what happens now ("Repairing 3 blocks", "Unpacking part 2 of 5", "Merging video and audio").</summary>
    public string? Detail { get; set; }

    /// <summary>The share of the post-processing step (par2, unpacking), 0..1; null while it is not known.</summary>
    public double? StageShare { get; set; }

    public void SetTotal(long total) => Interlocked.Exchange(ref _total, Math.Max(0, total));

    /// <summary>Sets the bytes already there (a resumed download, or a downloader that reports absolute numbers like yt-dlp).</summary>
    public void SetDownloaded(long downloaded)
    {
        var before = Interlocked.Exchange(ref _downloaded, Math.Max(0, downloaded));
        var delta = downloaded - before;
        if (delta > 0)
        {
            Remember(delta);
        }
    }

    public void Add(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        Interlocked.Add(ref _downloaded, bytes);
        Remember(bytes);
    }

    public void AddMissing(long bytes) => Interlocked.Add(ref _missing, bytes);

    /// <summary>Bytes per second over the last 5 seconds.</summary>
    public long Speed
    {
        get
        {
            lock (_gate)
            {
                Trim(DateTime.UtcNow.Ticks);
                if (_window.Count == 0)
                {
                    return 0;
                }

                var sum = _window.Sum(w => w.Bytes);
                return (long)(sum / WindowSeconds);
            }
        }
    }

    /// <summary>Seconds until done at the current speed; null when unknown.</summary>
    public long? Eta
    {
        get
        {
            var speed = Speed;
            var left = Total - Downloaded;
            return speed > 0 && left > 0 ? left / speed : null;
        }
    }

    private const double WindowSeconds = 5;

    private void Remember(long bytes)
    {
        var now = DateTime.UtcNow.Ticks;
        lock (_gate)
        {
            _window.Enqueue((now, bytes));
            Trim(now);
        }
    }

    private void Trim(long now)
    {
        var limit = now - TimeSpan.FromSeconds(WindowSeconds).Ticks;
        while (_window.Count > 0 && _window.Peek().Ticks < limit)
        {
            _window.Dequeue();
        }
    }
}
