using System.Collections.Concurrent;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using MatDown.Services.Downloads.Usenet;
using MatDown.Services.Mail;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Downloads;

/// <summary>Why a running download is stopped.</summary>
public enum StopReason
{
    Pause,
    Delete,
}

/// <summary>
/// The engine of the downloader (like the downloader thread of SABnzbd): it takes the next downloads of the queue (priority, then position), runs them with the
/// downloader of their kind, then the post-processing and the import into the storage, and keeps their live progress. Usenet downloads run one at a time with every
/// connection of the servers (the next one starts while the last one is still being repaired and unpacked); the other kinds run side by side up to
/// <see cref="SystemSetting.MaxParallelDownloads"/>. A paused queue starts only Force downloads. Everything is async: one task per running download, one loop
/// that wakes up every second or when something changed (<see cref="Wake"/>).
/// </summary>
public sealed class DownloadManager(
    IServiceScopeFactory scopes,
    IEnumerable<IDownloader> downloaders,
    DownloadFolders folders,
    IDataProtectionProvider protection,
    IHttpClientFactory clients,
    ILogger<DownloadManager> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<long, RunningJob> _running = new();
    private readonly IReadOnlyDictionary<DownloadKind, IDownloader> _downloaders = downloaders.ToDictionary(d => d.Kind);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private SystemSetting _settings = new() { Id = 1 };
    private DateTime _settingsLoaded = DateTime.MinValue;
    private CancellationToken _stopping;

    /// <summary>The speed limit every downloader draws from.</summary>
    public SpeedLimiter Limiter { get; } = new();

    /// <summary>The limit in force now (KB/s; the window of the day may differ from the normal limit).</summary>
    public int LimitInForceKbps { get; private set; }

    /// <summary>Bytes per second of every running download together.</summary>
    public long TotalSpeed => _running.Values.Sum(r => r.Progress.Speed);

    public int RunningCount => _running.Count;

    /// <summary>The live progress of a running download; null when it does not run.</summary>
    public JobProgress? ProgressOf(long jobId) => _running.TryGetValue(jobId, out var r) ? r.Progress : null;

    /// <summary>Something changed (a new download, a resumed one, a setting): look at the queue now.</summary>
    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // already awake
        }
    }

    /// <summary>Takes the settings at once (speed limit, pause, parallel downloads).</summary>
    public void ApplySettings(SystemSetting settings)
    {
        _settings = Copy(settings);
        _settingsLoaded = DateTime.UtcNow;
        ApplyLimit();
    }

    /// <summary>Stops a running download (it keeps what it has when paused).</summary>
    public void Stop(long jobId, StopReason reason)
    {
        if (_running.TryGetValue(jobId, out var r))
        {
            r.Reason = reason;
            r.Cancel.Cancel();
        }
    }

    /// <summary>Stops a running download and waits until its task has ended (so its folder can be deleted).</summary>
    public async Task StopAndWaitAsync(long jobId, StopReason reason)
    {
        if (!_running.TryGetValue(jobId, out var r))
        {
            return;
        }

        r.Reason = reason;
        await r.Cancel.CancelAsync();
        await Task.WhenAny(r.Task, Task.Delay(TimeSpan.FromSeconds(30)));
    }

    /// <summary>Deletes the files a finished download put into its storage.</summary>
    public async Task DeleteImportedAsync(DownloadJob job, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        try
        {
            await Importer.DeleteAsync(scope.ServiceProvider, job, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Deleting the files of download {Job} failed.", job.Id);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        await StartUpAsync(stoppingToken);
        var lastSave = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await TickAsync(stoppingToken);
                if (DateTime.UtcNow - lastSave > TimeSpan.FromSeconds(3))
                {
                    await SaveProgressAsync(stoppingToken);
                    lastSave = DateTime.UtcNow;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The download loop failed; it goes on.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
            }
        }

        // the app stops: every running download goes back into the queue (it resumes with the next start)
        foreach (var r in _running.Values)
        {
            await r.Cancel.CancelAsync();
        }

        await Task.WhenAny(Task.WhenAll(_running.Values.Select(r => r.Task)), Task.Delay(TimeSpan.FromSeconds(10)));
    }

    /// <summary>Downloads that were running when the app stopped go back into the queue; they find their work folder again.</summary>
    private async Task StartUpAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 30 && !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var reset = await db.DownloadJobs.Where(j => j.Status > DownloadStatus.Paused && j.Status < DownloadStatus.Completed)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, DownloadStatus.Queued), ct);
                if (reset > 0)
                {
                    logger.LogInformation("{Count} downloads that were running go back into the queue.", reset);
                }

                ApplySettings(await DownloadService.SettingsAsync(db, ct));
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "The database is not ready for the downloader yet.");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (DateTime.UtcNow - _settingsLoaded > TimeSpan.FromSeconds(15))
        {
            ApplySettings(await DownloadService.SettingsAsync(db, ct));
        }
        else
        {
            ApplyLimit();
        }

        // a pause for a while ends by itself
        if (_settings.QueuePaused && _settings.QueuePausedUntil is { } until && until <= DateTime.UtcNow)
        {
            var s = await DownloadService.SettingsAsync(db, ct);
            s.QueuePaused = false;
            s.QueuePausedUntil = null;
            await db.SaveChangesAsync(ct);
            ApplySettings(s);
            logger.LogInformation("The pause of the queue is over.");
        }

        await RetryFailedAsync(db, ct);

        var candidates = await db.DownloadJobs.AsNoTracking()
            .Where(j => j.Status == DownloadStatus.Queued)
            .OrderByDescending(j => j.Priority).ThenBy(j => j.QueuePosition).ThenBy(j => j.Id)
            .Take(50).ToListAsync(ct);
        foreach (var job in candidates)
        {
            if (_running.ContainsKey(job.Id) || (_settings.QueuePaused && job.Priority != DownloadPriority.Force) || !HasSlot(job))
            {
                continue;
            }

            Start(job);
        }
    }

    /// <summary>
    /// Is there room for the job? Usenet: one download at a time (it takes every connection); a Force download takes a place even when all are taken. The
    /// others: up to the parallel downloads. Downloads in their post-processing take no place.
    /// </summary>
    private bool HasSlot(DownloadJob job)
    {
        var downloading = _running.Values.Where(r => !r.InPost).ToList();
        if (job.Kind == DownloadKind.Usenet)
        {
            return job.Priority == DownloadPriority.Force ? downloading.Count(r => r.Kind == DownloadKind.Usenet && r.Force) == 0 : downloading.All(r => r.Kind != DownloadKind.Usenet);
        }

        var others = downloading.Count(r => r.Kind != DownloadKind.Usenet);
        return job.Priority == DownloadPriority.Force || others < Math.Max(1, _settings.MaxParallelDownloads);
    }

    private void Start(DownloadJob job)
    {
        var progress = new JobProgress(job.Id, job.DownloadedBytes, job.TotalBytes)
        {
            Stage = job.Kind is DownloadKind.Usenet or DownloadKind.AnnasArchive or DownloadKind.InternetArchive ? DownloadStatus.Fetching : DownloadStatus.Downloading,
        };
        var running = new RunningJob(job.Id, job.Kind, job.Priority == DownloadPriority.Force, progress, CancellationTokenSource.CreateLinkedTokenSource(_stopping));
        if (!_running.TryAdd(job.Id, running))
        {
            return;
        }

        running.Task = Task.Run(() => RunAsync(job, running), CancellationToken.None);
    }

    private async Task RunAsync(DownloadJob snapshot, RunningJob running)
    {
        var ct = running.Cancel.Token;
        var started = DateTime.UtcNow;
        try
        {
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<AppDbContext>();
            var job = await db.DownloadJobs.Include(j => j.Category).FirstOrDefaultAsync(j => j.Id == snapshot.Id, ct);
            if (job is null)
            {
                return;
            }

            job.Status = running.Progress.Stage;
            job.StartedDate ??= DateTime.UtcNow;
            job.Error = null;
            DownloadService.AppendLog(job, "start", Text.T("Downloads.Log.Start", job.Kind));
            await db.SaveChangesAsync(ct);

            var password = job.PasswordProtected is { } p ? Unprotect(p) : null;
            var source = job.Source;
            if (job.Kind == DownloadKind.Usenet)
            {
                (source, password) = await PrepareNzbAsync(db, job, running, password, ct);
            }

            var settings = Copy(_settings);
            var context = new JobContext
            {
                JobId = job.Id,
                Token = job.Token,
                Name = job.Name,
                Kind = job.Kind,
                Source = source,
                SourceDetail = job.SourceDetail,
                Password = password,
                WorkFolder = folders.WorkFolder(job.Token),
                Progress = running.Progress,
                Limiter = Limiter,
                Services = services,
                Settings = settings,
                Cancellation = ct,
                Log = running.Log,
            };

            if (!_downloaders.TryGetValue(job.Kind, out var downloader))
            {
                throw new DownloadException(Text.T("Downloads.Error.NoDownloader", job.Kind));
            }

            running.Progress.Stage = DownloadStatus.Downloading;
            var result = await downloader.RunAsync(context);
            running.Seconds += (int)(DateTime.UtcNow - started).TotalSeconds;

            // the download is done: the slot is free for the next one while this one is repaired, unpacked and moved
            running.InPost = true;
            Wake();
            if (!string.IsNullOrWhiteSpace(result.Name))
            {
                job.Name = result.Name.Length > DownloadService.MaxNameLength ? result.Name[..DownloadService.MaxNameLength] : result.Name;
            }

            job.DownloadedBytes = running.Progress.Downloaded;
            job.TotalBytes = Math.Max(job.TotalBytes, running.Progress.Total);
            job.MissingBytes = running.Progress.Missing;
            FlushLog(job, running);
            await db.SaveChangesAsync(CancellationToken.None);

            var mode = job.PostProcessing ?? job.Category?.PostProcessing ?? PostProcessing.Delete;
            running.Progress.Stage = DownloadStatus.Verifying;
            job.Status = DownloadStatus.Verifying;
            await db.SaveChangesAsync(CancellationToken.None);
            var post = context.Password is null && result.Password is { } found ? WithPassword(context, found) : context;
            await PostProcessor.RunAsync(post, mode, result.NeedsRepair);

            running.Progress.Stage = DownloadStatus.Moving;
            running.Progress.Detail = null;
            running.Progress.StageShare = null;
            job.Status = DownloadStatus.Moving;
            FlushLog(job, running);
            await db.SaveChangesAsync(CancellationToken.None);
            var imported = await Importer.ImportAsync(services, job, context, result, ct);

            job.Status = DownloadStatus.Completed;
            job.CompletedDate = DateTime.UtcNow;
            job.StoragePath = imported.Path;
            job.StorageLocationId = imported.LocationId;
            job.DownloadSeconds += running.Seconds;
            FlushLog(job, running);
            DownloadService.AppendLog(job, "done", Text.T("Downloads.Log.Done", imported.Display));
            ActivityLog.Add(db, job.CreateUserId, "complete", job.Name, imported.Display, job.Id);
            await db.SaveChangesAsync(CancellationToken.None);
            DownloadService.TryDelete(context.WorkFolder);
            DownloadService.TryDeleteFile(folders.NzbFile(job.Token));
            await NotifyAsync(services, job, failed: false);
            logger.LogInformation("Download {Job} ({Name}) is complete: {Path}", job.Id, job.Name, imported.Display);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await StoppedAsync(snapshot.Id, running);
        }
        catch (Exception ex)
        {
            await FailedAsync(snapshot.Id, running, ex);
        }
        finally
        {
            _running.TryRemove(snapshot.Id, out _);
            running.Cancel.Dispose();
            Wake();
        }
    }

    /// <summary>
    /// Usenet: the NZB of a download that came as an address is fetched now (an indexer link), stored and read; its size, name and password go to the job. Answers
    /// the path of the stored NZB and the password.
    /// </summary>
    private async Task<(string Path, string? Password)> PrepareNzbAsync(AppDbContext db, DownloadJob job, RunningJob running, string? password, CancellationToken ct)
    {
        var file = folders.NzbFile(job.Token);
        if (!File.Exists(file))
        {
            running.Progress.Detail = Text.T("Downloads.Detail.FetchingNzb");
            var http = clients.CreateClient("downloads");
            byte[] bytes;
            try
            {
                using var response = await http.GetAsync(job.Source, ct);
                if (!response.IsSuccessStatusCode)
                {
                    throw new DownloadException(Text.T("Downloads.Error.NzbFetch", (int)response.StatusCode), retry: (int)response.StatusCode >= 500);
                }

                bytes = await response.Content.ReadAsByteArrayAsync(ct);
            }
            catch (HttpRequestException ex)
            {
                throw new DownloadException(Text.T("Downloads.Error.NzbFetch", ex.Message), retry: true, ex);
            }

            await File.WriteAllBytesAsync(file, bytes, ct);
        }

        NzbDocument nzb;
        try
        {
            await using var stream = File.OpenRead(file);
            nzb = NzbParser.Parse(stream);
        }
        catch (FormatException ex)
        {
            throw new DownloadException(Text.T("Downloads.Error.Nzb", ex.Message));
        }

        job.TotalBytes = nzb.TotalBytes;
        running.Progress.SetTotal(nzb.TotalBytes);
        if (nzb.Meta.GetValueOrDefault("title") is { Length: > 0 } title && (job.Name == job.Source || job.Name.StartsWith("http", StringComparison.OrdinalIgnoreCase)))
        {
            job.Name = title.Length > DownloadService.MaxNameLength ? title[..DownloadService.MaxNameLength] : title;
        }

        if (password is null && nzb.Meta.GetValueOrDefault("password") is { Length: > 0 } found)
        {
            password = found;
            job.PasswordProtected = protection.CreateProtector(DownloadService.PasswordPurpose).Protect(found);
        }

        running.Progress.Detail = null;
        await db.SaveChangesAsync(ct);
        return (file, password);
    }

    private async Task StoppedAsync(long jobId, RunningJob running)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = await db.DownloadJobs.FirstOrDefaultAsync(j => j.Id == jobId);
            if (job is null || running.Reason == StopReason.Delete)
            {
                return;
            }

            job.DownloadedBytes = running.Progress.Downloaded;
            job.TotalBytes = Math.Max(job.TotalBytes, running.Progress.Total);
            job.DownloadSeconds += running.Seconds;
            job.Status = running.Reason == StopReason.Pause ? DownloadStatus.Paused : DownloadStatus.Queued;
            FlushLog(job, running);
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Saving the stopped download {Job} failed.", jobId);
        }
    }

    private async Task FailedAsync(long jobId, RunningJob running, Exception ex)
    {
        var message = ex is DownloadException d ? d.Message : Text.T("Downloads.Error.Unexpected", ex.Message);
        if (ex is not DownloadException)
        {
            logger.LogError(ex, "Download {Job} failed.", jobId);
        }
        else
        {
            logger.LogInformation("Download {Job} failed: {Message}", jobId, message);
        }

        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = await db.DownloadJobs.FirstOrDefaultAsync(j => j.Id == jobId);
            if (job is null)
            {
                return;
            }

            job.DownloadedBytes = running.Progress.Downloaded;
            job.TotalBytes = Math.Max(job.TotalBytes, running.Progress.Total);
            job.MissingBytes = running.Progress.Missing;
            job.DownloadSeconds += running.Seconds;
            job.Status = DownloadStatus.Failed;
            job.CompletedDate = DateTime.UtcNow;
            job.Error = message.Length > 2000 ? message[..2000] : message;
            FlushLog(job, running);
            DownloadService.AppendLog(job, "failed", message);
            ActivityLog.Add(db, job.CreateUserId, "failed", job.Name, message, job.Id);
            if (job.LibraryItemId is { } itemId)
            {
                await db.LibraryItems.Where(i => i.Id == itemId && i.Status == LibraryStatus.Downloading)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, LibraryStatus.Wanted));
            }

            await db.SaveChangesAsync();
            await NotifyAsync(scope.ServiceProvider, job, failed: true);
        }
        catch (Exception inner)
        {
            logger.LogWarning(inner, "Saving the failed download {Job} failed.", jobId);
        }
    }

    /// <summary>Failed downloads are tried again once, after the minutes of the settings (0 = never).</summary>
    private async Task RetryFailedAsync(AppDbContext db, CancellationToken ct)
    {
        if (_settings.RetryFailedMinutes <= 0)
        {
            return;
        }

        var limit = DateTime.UtcNow.AddMinutes(-_settings.RetryFailedMinutes);
        var due = await db.DownloadJobs
            .Where(j => j.Status == DownloadStatus.Failed && j.CompletedDate < limit && j.CompletedDate > limit.AddDays(-1) && (j.StageLog == null || !j.StageLog.Contains("[retry]")))
            .Take(10).ToListAsync(ct);
        foreach (var job in due)
        {
            job.Status = DownloadStatus.Queued;
            job.Error = null;
            job.CompletedDate = null;
            DownloadService.AppendLog(job, "retry", Text.T("Downloads.Log.AutoRetry"));
        }

        if (due.Count > 0)
        {
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Writes the bytes and the stage of every running download to the database (the history and a restart see them).</summary>
    private async Task SaveProgressAsync(CancellationToken ct)
    {
        if (_running.IsEmpty)
        {
            return;
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var r in _running.Values.Where(r => !r.InPost))
        {
            var downloaded = r.Progress.Downloaded;
            var total = r.Progress.Total;
            var missing = r.Progress.Missing;
            var stage = r.Progress.Stage;
            await db.DownloadJobs.Where(j => j.Id == r.JobId && j.Status < DownloadStatus.Completed)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.DownloadedBytes, downloaded)
                    .SetProperty(j => j.TotalBytes, j => total > j.TotalBytes ? total : j.TotalBytes)
                    .SetProperty(j => j.MissingBytes, missing)
                    .SetProperty(j => j.Status, stage), ct);
        }
    }

    private async Task NotifyAsync(IServiceProvider services, DownloadJob job, bool failed)
    {
        var mail = services.GetRequiredService<MailService>();
        if (!mail.IsConfigured || job.CreateUserId is not { } userId)
        {
            return;
        }

        var db = services.GetRequiredService<AppDbContext>();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId && u.IsActive);
        if (user is null || (failed ? !user.MailOnFailure : !user.MailOnComplete))
        {
            return;
        }

        Languages.In(user.Language, () =>
        {
            var subject = failed ? Text.T("Mail.Failed.Subject", job.Name) : Text.T("Mail.Complete.Subject", job.Name);
            var text = failed
                ? Text.T("Mail.Failed.Text", user.DisplayName, job.Name, job.Error ?? string.Empty)
                : Text.T("Mail.Complete.Text", user.DisplayName, job.Name, job.StoragePath ?? string.Empty);
            mail.Enqueue(new OutgoingMail(user.Email, user.DisplayName, subject, text));
            return 0;
        });
    }

    private void ApplyLimit()
    {
        var kbps = SpeedLimiter.LimitAt(DateTime.UtcNow, _settings.SpeedLimitKbps, _settings.ScheduledSpeedLimitKbps, _settings.ScheduledFrom, _settings.ScheduledTo, _settings.TimeZone);
        LimitInForceKbps = kbps;
        Limiter.SetLimit(kbps * 1024L);
    }

    private string? Unprotect(string value)
    {
        try
        {
            return protection.CreateProtector(DownloadService.PasswordPurpose).Unprotect(value);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static JobContext WithPassword(JobContext c, string password) => new()
    {
        JobId = c.JobId, Token = c.Token, Name = c.Name, Kind = c.Kind, Source = c.Source, SourceDetail = c.SourceDetail, Password = password, WorkFolder = c.WorkFolder,
        Progress = c.Progress, Limiter = c.Limiter, Services = c.Services, Settings = c.Settings, Cancellation = c.Cancellation, Log = c.Log,
    };

    private static void FlushLog(DownloadJob job, RunningJob running)
    {
        while (running.Lines.TryDequeue(out var line))
        {
            DownloadService.AppendLog(job, line.Stage, line.Text);
        }
    }

    private static SystemSetting Copy(SystemSetting s) => new()
    {
        Id = s.Id, QueuePaused = s.QueuePaused, QueuePausedUntil = s.QueuePausedUntil, SpeedLimitKbps = s.SpeedLimitKbps, ScheduledSpeedLimitKbps = s.ScheduledSpeedLimitKbps,
        ScheduledFrom = s.ScheduledFrom, ScheduledTo = s.ScheduledTo, TimeZone = s.TimeZone, MaxParallelDownloads = s.MaxParallelDownloads, Retries = s.Retries,
        RetryFailedMinutes = s.RetryFailedMinutes, AbortMissingPercent = s.AbortMissingPercent, HistoryDays = s.HistoryDays, AnnasArchiveDomain = s.AnnasArchiveDomain,
        YtDlpFormat = s.YtDlpFormat, YtDlpMergeFormat = s.YtDlpMergeFormat, YtDlpSubtitles = s.YtDlpSubtitles, YtDlpCookiesProtected = s.YtDlpCookiesProtected,
        AutomaticSearchHours = s.AutomaticSearchHours, SubscriptionCheckHours = s.SubscriptionCheckHours, AutomaticMinScore = s.AutomaticMinScore,
        RegistrationOpen = s.RegistrationOpen, PublicUrl = s.PublicUrl,
    };

    /// <summary>A download that runs: its progress, its cancellation, its task, whether it is in its post-processing and the lines of its log not saved yet.</summary>
    private sealed class RunningJob(long jobId, DownloadKind kind, bool force, JobProgress progress, CancellationTokenSource cancel)
    {
        public long JobId { get; } = jobId;

        public DownloadKind Kind { get; } = kind;

        public bool Force { get; } = force;

        public JobProgress Progress { get; } = progress;

        public CancellationTokenSource Cancel { get; } = cancel;

        public Task Task { get; set; } = Task.CompletedTask;

        public volatile bool InPost;

        public StopReason? Reason { get; set; }

        public int Seconds { get; set; }

        public ConcurrentQueue<(string Stage, string Text)> Lines { get; } = new();

        public void Log(string stage, string text) => Lines.Enqueue((stage, text));
    }
}
