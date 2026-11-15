using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using MatDown.Services.Downloads.Usenet;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Downloads;

/// <summary>What a new download needs. <see cref="Kind"/> null = guessed from <see cref="Source"/> (<see cref="DownloadService.DetectKind"/>).</summary>
public sealed record AddDownload(string Source)
{
    public DownloadKind? Kind { get; init; }

    public string? Name { get; init; }

    /// <summary>The category by its name (as programs send it) or by its id; neither = the default category.</summary>
    public string? Category { get; init; }

    public long? CategoryId { get; init; }

    public DownloadPriority? Priority { get; init; }

    public PostProcessing? PostProcessing { get; init; }

    public string? Password { get; init; }

    public string? SourceDetail { get; init; }

    /// <summary>The content of an uploaded NZB (then <see cref="Source"/> is its file name).</summary>
    public byte[]? NzbContent { get; init; }

    public long? LibraryItemId { get; init; }

    public long? IndexerId { get; init; }

    public string? ReleaseTitle { get; init; }

    public string? Quality { get; init; }

    public int? Score { get; init; }

    /// <summary>Start paused.</summary>
    public bool Paused { get; init; }
}

/// <summary>A row of the queue with its live progress.</summary>
public sealed record QueueRow(
    long Id,
    Guid Token,
    string Name,
    DownloadKind Kind,
    DownloadStatus Status,
    DownloadPriority Priority,
    string? Category,
    long Total,
    long Downloaded,
    long Missing,
    long Speed,
    long? Eta,
    string? Detail,
    double? StageShare,
    DateTime Added,
    string? AddedBy,
    long? OwnerId,
    string? Error);

/// <summary>A category as a choice.</summary>
public sealed record CategoryChoice(long Id, string Name, MediaType MediaType, bool IsDefault, DownloadPriority Priority, PostProcessing PostProcessing);

/// <summary>A row of the history.</summary>
public sealed record HistoryRow(
    long Id,
    Guid Token,
    string Name,
    DownloadKind Kind,
    DownloadStatus Status,
    string? Category,
    long Size,
    int Seconds,
    DateTime? Completed,
    string? StoragePath,
    string? Error,
    string? AddedBy,
    long? OwnerId);

/// <summary>
/// THE business layer of the downloads (static, like every business class of MatDown): add, pause, resume, delete, priorities and order, retry, the queue as a
/// whole (pause, speed limit) and the lists of the queue and the history. Every function checks the actor: a person changes only their own downloads, an
/// administrator (and MatDown itself) every one and the queue as a whole; a read-only key changes nothing. The engine (<see cref="DownloadManager"/>) is told what
/// changed and does the work.
/// </summary>
public static partial class DownloadService
{
    public const int MaxNameLength = 500;

    [GeneratedRegex("^[a-fA-F0-9]{32}$")]
    private static partial Regex Md5Regex();

    [GeneratedRegex(@"/md5/([a-fA-F0-9]{32})")]
    private static partial Regex Md5InUrlRegex();

    [GeneratedRegex(@"archive\.org/(?:details|download)/([^/?#]+)")]
    private static partial Regex ArchiveItemRegex();

    /// <summary>Hosts yt-dlp is meant for (others may work too: choose "Video" by hand).</summary>
    private static readonly string[] VideoHosts =
    [
        "youtube.com", "youtu.be", "youtube-nocookie.com", "vimeo.com", "dailymotion.com", "twitch.tv", "soundcloud.com", "bandcamp.com", "rumble.com", "odysee.com",
        "peertube", "bilibili.com", "nebula.tv", "ted.com", "arte.tv", "ardmediathek.de", "zdf.de", "mixcloud.com", "tiktok.com", "instagram.com", "x.com", "twitter.com",
    ];

    // ---- settings ---------------------------------------------------------------------------------------------------------------

    /// <summary>The one row of the settings (created when missing).</summary>
    public static async Task<SystemSetting> SettingsAsync(AppDbContext db, CancellationToken ct = default)
    {
        var s = await db.SystemSettings.FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (s is null)
        {
            s = new SystemSetting { Id = 1 };
            db.SystemSettings.Add(s);
            await db.SaveChangesAsync(ct);
        }

        return s;
    }

    // ---- what a source is -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The kind of a source: a 32-digit MD5 or an address of Anna's Archive → Anna's Archive; archive.org/details/… → Internet Archive; an address of a video site →
    /// yt-dlp; an address ending in .nzb (or an indexer's getnzb link) → Usenet; another address → http. Null: not a source.
    /// </summary>
    public static DownloadKind? DetectKind(string? source)
    {
        var text = (source ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (Md5Regex().IsMatch(text))
        {
            return DownloadKind.AnnasArchive;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            // an identifier of the Internet Archive is a bare word (letters, digits, - _ .)
            return ArchiveIdRegex().IsMatch(text) ? DownloadKind.InternetArchive : null;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("annas-archive", StringComparison.Ordinal) && Md5InUrlRegex().IsMatch(uri.AbsolutePath))
        {
            return DownloadKind.AnnasArchive;
        }

        if ((host == "archive.org" || host.EndsWith(".archive.org", StringComparison.Ordinal)) && ArchiveItemRegex().IsMatch(text) && !uri.AbsolutePath.StartsWith("/download/", StringComparison.Ordinal))
        {
            return DownloadKind.InternetArchive;
        }

        if (VideoHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal) || host.Contains(h, StringComparison.Ordinal) && h == "peertube"))
        {
            return DownloadKind.YouTube;
        }

        var path = uri.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith(".nzb", StringComparison.Ordinal) || path.Contains("/getnzb", StringComparison.Ordinal) || uri.Query.Contains("t=get", StringComparison.OrdinalIgnoreCase))
        {
            return DownloadKind.Usenet;
        }

        return DownloadKind.Http;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.\-]{2,99}$")]
    private static partial Regex ArchiveIdRegex();

    /// <summary>The MD5 of a source of Anna's Archive (the bare MD5 or its page); null when it has none.</summary>
    public static string? Md5Of(string source)
    {
        var text = source.Trim();
        if (Md5Regex().IsMatch(text))
        {
            return text.ToLowerInvariant();
        }

        var m = Md5InUrlRegex().Match(text);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>The identifier of a source of the Internet Archive (the bare identifier or its page).</summary>
    public static string? ArchiveIdOf(string source)
    {
        var text = source.Trim();
        var m = ArchiveItemRegex().Match(text);
        if (m.Success)
        {
            return Uri.UnescapeDataString(m.Groups[1].Value);
        }

        return ArchiveIdRegex().IsMatch(text) ? text : null;
    }

    // ---- adding -----------------------------------------------------------------------------------------------------------------

    /// <summary>Adds a download. Answers the job, or the field and message of what is wrong.</summary>
    public static async Task<Outcome<DownloadJob>> AddAsync(AppDbContext db, DownloadManager manager, DownloadFolders folders, IDataProtectionProvider protection, Actor actor,
        AddDownload request, CancellationToken ct = default)
    {
        if (!actor.CanWrite)
        {
            return Outcome<DownloadJob>.Denied();
        }

        var source = (request.Source ?? string.Empty).Trim();
        var kind = request.NzbContent is not null ? DownloadKind.Usenet : request.Kind ?? DetectKind(source);
        if (kind is null || source.Length == 0)
        {
            return Outcome<DownloadJob>.Fail(Text.T("Downloads.Error.Source"), "Source");
        }

        if (source.Length > 4000)
        {
            return Outcome<DownloadJob>.Fail(Text.T("Downloads.Error.Source"), "Source");
        }

        Category? category = null;
        if (request.CategoryId is { } cid)
        {
            category = await db.Categories.FirstOrDefaultAsync(c => c.Id == cid, ct);
        }
        else if (!string.IsNullOrWhiteSpace(request.Category) && request.Category is not ("*" or "Default" or "default"))
        {
            var name = request.Category.Trim().ToLowerInvariant();
            category = await db.Categories.FirstOrDefaultAsync(c => c.Name == name, ct);
        }

        category ??= await db.Categories.Where(c => c.IsDefault).FirstOrDefaultAsync(ct);

        var job = new DownloadJob
        {
            Kind = kind.Value,
            Source = source,
            SourceDetail = request.SourceDetail,
            CategoryId = category?.Id,
            Priority = request.Priority ?? category?.Priority ?? DownloadPriority.Normal,
            PostProcessing = request.PostProcessing,
            Status = request.Paused ? DownloadStatus.Paused : DownloadStatus.Queued,
            LibraryItemId = request.LibraryItemId,
            IndexerId = request.IndexerId,
            ReleaseTitle = Cut(request.ReleaseTitle, 500),
            Quality = Cut(request.Quality, 40),
            Score = request.Score,
            AddedBy = actor.Source,
            CreateUserId = actor.UserId,
        };

        // the kind decides what is checked now: an NZB is read at once (a broken one is refused here, not in the queue)
        string? password = request.Password;
        switch (kind.Value)
        {
            case DownloadKind.Usenet when request.NzbContent is not null:
                NzbDocument nzb;
                try
                {
                    using var stream = new MemoryStream(request.NzbContent);
                    nzb = NzbParser.Parse(stream);
                }
                catch (FormatException ex)
                {
                    return Outcome<DownloadJob>.Fail(Text.T("Downloads.Error.Nzb", ex.Message), "Source");
                }

                if (nzb.Files.Count == 0)
                {
                    return Outcome<DownloadJob>.Fail(Text.T("Downloads.Error.NzbEmpty"), "Source");
                }

                job.TotalBytes = nzb.TotalBytes;
                job.Name = request.Name ?? nzb.Meta.GetValueOrDefault("title") ?? NameFromFile(source);
                password ??= nzb.Meta.GetValueOrDefault("password");
                await File.WriteAllBytesAsync(folders.NzbFile(job.Token), request.NzbContent, ct);
                break;
            case DownloadKind.Usenet:
            case DownloadKind.Http:
                if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                {
                    return Outcome<DownloadJob>.Fail(Text.T("Downloads.Error.Url"), "Source");
                }

                job.Name = request.Name ?? NameFromUrl(uri);
                break;
            case DownloadKind.AnnasArchive:
                if (Md5Of(source) is not { } md5)
                {
                    return Outcome<DownloadJob>.Fail(Text.T("Downloads.Error.Md5"), "Source");
                }

                job.Source = md5;
                job.Name = request.Name ?? md5;
                break;
            case DownloadKind.InternetArchive:
                if (ArchiveIdOf(source) is not { } identifier)
                {
                    return Outcome<DownloadJob>.Fail(Text.T("Downloads.Error.Archive"), "Source");
                }

                job.Source = identifier;
                job.Name = request.Name ?? identifier;
                break;
            case DownloadKind.YouTube:
                if (!Uri.TryCreate(source, UriKind.Absolute, out var video) || video.Scheme is not ("http" or "https"))
                {
                    return Outcome<DownloadJob>.Fail(Text.T("Downloads.Error.Url"), "Source");
                }

                job.Name = request.Name ?? video.ToString();
                break;
        }

        job.Name = Cut(string.IsNullOrWhiteSpace(job.Name) ? source : job.Name.Trim(), MaxNameLength)!;
        if (!string.IsNullOrEmpty(password))
        {
            job.PasswordProtected = protection.CreateProtector(PasswordPurpose).Protect(password);
        }

        job.QueuePosition = (await db.DownloadJobs.Where(j => j.Status < DownloadStatus.Completed).MaxAsync(j => (int?)j.QueuePosition, ct) ?? 0) + 1;
        db.DownloadJobs.Add(job);
        await db.SaveChangesAsync(ct);
        ActivityLog.Add(db, actor.UserId, "download", job.Name, $"{job.Kind} · {category?.Name ?? "-"} · {actor.Source}", job.Id);
        await db.SaveChangesAsync(ct);
        manager.Wake();
        return Outcome<DownloadJob>.Success(job);
    }

    public const string PasswordPurpose = "MatDown.Downloads.Password";

    private static string NameFromFile(string fileName)
    {
        var name = Path.GetFileName(fileName);
        return name.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static string NameFromUrl(Uri uri)
    {
        var last = Uri.UnescapeDataString(uri.Segments.LastOrDefault()?.Trim('/') ?? string.Empty);
        return string.IsNullOrWhiteSpace(last) ? uri.Host : NameFromFile(last);
    }

    // ---- changing one download --------------------------------------------------------------------------------------------------

    /// <summary>Pauses downloads (a running one stops and keeps what it has). Answers how many.</summary>
    public static async Task<Outcome<int>> PauseAsync(AppDbContext db, DownloadManager manager, Actor actor, IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var jobs = await ChangeableAsync(db, actor, ids, ct);
        if (jobs is null)
        {
            return Outcome<int>.Denied();
        }

        var count = 0;
        foreach (var job in jobs.Where(j => j.Status is DownloadStatus.Queued or DownloadStatus.Fetching or DownloadStatus.Downloading))
        {
            manager.Stop(job.Id, StopReason.Pause);
            job.Status = DownloadStatus.Paused;
            count++;
        }

        await db.SaveChangesAsync(ct);
        return Outcome<int>.Success(count);
    }

    /// <summary>Lets paused downloads go on. Answers how many.</summary>
    public static async Task<Outcome<int>> ResumeAsync(AppDbContext db, DownloadManager manager, Actor actor, IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var jobs = await ChangeableAsync(db, actor, ids, ct);
        if (jobs is null)
        {
            return Outcome<int>.Denied();
        }

        var count = 0;
        foreach (var job in jobs.Where(j => j.Status == DownloadStatus.Paused))
        {
            job.Status = DownloadStatus.Queued;
            count++;
        }

        await db.SaveChangesAsync(ct);
        manager.Wake();
        return Outcome<int>.Success(count);
    }

    /// <summary>
    /// Removes downloads from the queue or the history. A running one stops; its work folder goes. <paramref name="deleteFiles"/>: the files a finished download put
    /// into its storage go too (only the folder of that download).
    /// </summary>
    public static async Task<Outcome<int>> DeleteAsync(AppDbContext db, DownloadManager manager, DownloadFolders folders, Actor actor, IReadOnlyCollection<long> ids, bool deleteFiles,
        CancellationToken ct = default)
    {
        var jobs = await ChangeableAsync(db, actor, ids, ct);
        if (jobs is null)
        {
            return Outcome<int>.Denied();
        }

        foreach (var job in jobs)
        {
            if (job.Status < DownloadStatus.Completed)
            {
                await manager.StopAndWaitAsync(job.Id, StopReason.Delete);
            }

            TryDelete(Path.Combine(folders.Incomplete, job.Token.ToString("N")));
            TryDeleteFile(folders.NzbFile(job.Token));
            if (deleteFiles && job.Status == DownloadStatus.Completed && !string.IsNullOrEmpty(job.StoragePath))
            {
                await manager.DeleteImportedAsync(job, ct);
            }

            ActivityLog.Add(db, actor.UserId, "delete", job.Name, deleteFiles ? "files" : null, job.Id);
            db.DownloadJobs.Remove(job);
        }

        await db.SaveChangesAsync(ct);
        manager.Wake();
        return Outcome<int>.Success(jobs.Count);
    }

    /// <summary>Puts failed downloads back into the queue (they keep what they downloaded).</summary>
    public static async Task<Outcome<int>> RetryAsync(AppDbContext db, DownloadManager manager, Actor actor, IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var jobs = await ChangeableAsync(db, actor, ids, ct);
        if (jobs is null)
        {
            return Outcome<int>.Denied();
        }

        var top = (await db.DownloadJobs.Where(j => j.Status < DownloadStatus.Completed).MaxAsync(j => (int?)j.QueuePosition, ct) ?? 0) + 1;
        var count = 0;
        foreach (var job in jobs.Where(j => j.Status == DownloadStatus.Failed))
        {
            job.Status = DownloadStatus.Queued;
            job.Error = null;
            job.CompletedDate = null;
            job.QueuePosition = top++;
            AppendLog(job, "retry", Text.T("Downloads.Log.Retry"));
            count++;
        }

        await db.SaveChangesAsync(ct);
        manager.Wake();
        return Outcome<int>.Success(count);
    }

    public static async Task<Outcome<int>> SetPriorityAsync(AppDbContext db, DownloadManager manager, Actor actor, IReadOnlyCollection<long> ids, DownloadPriority priority,
        CancellationToken ct = default)
    {
        var jobs = await ChangeableAsync(db, actor, ids, ct);
        if (jobs is null)
        {
            return Outcome<int>.Denied();
        }

        foreach (var job in jobs.Where(j => j.Status < DownloadStatus.Completed))
        {
            job.Priority = priority;
        }

        await db.SaveChangesAsync(ct);
        manager.Wake();
        return Outcome<int>.Success(jobs.Count);
    }

    /// <summary>Moves a download in the queue: top, up, down or bottom (inside its priority).</summary>
    public static async Task<Outcome<bool>> MoveAsync(AppDbContext db, Actor actor, long id, string where, CancellationToken ct = default)
    {
        var jobs = await ChangeableAsync(db, actor, [id], ct);
        if (jobs is not [var job] || job.Status >= DownloadStatus.Completed)
        {
            return Outcome<bool>.Denied();
        }

        var queue = await db.DownloadJobs.Where(j => j.Status < DownloadStatus.Completed)
            .OrderByDescending(j => j.Priority).ThenBy(j => j.QueuePosition).ThenBy(j => j.Id).ToListAsync(ct);
        var index = queue.FindIndex(j => j.Id == job.Id);
        queue.RemoveAt(index);
        var target = where switch
        {
            "top" => 0,
            "up" => Math.Max(0, index - 1),
            "down" => Math.Min(queue.Count, index + 1),
            "bottom" => queue.Count,
            _ => index,
        };
        queue.Insert(target, job);
        for (var i = 0; i < queue.Count; i++)
        {
            queue[i].QueuePosition = i + 1;
        }

        await db.SaveChangesAsync(ct);
        return Outcome<bool>.Success(true);
    }

    /// <summary>Changes the name, the category, the post-processing or the password of a download that has not finished.</summary>
    public static async Task<Outcome<DownloadJob>> UpdateAsync(AppDbContext db, IDataProtectionProvider protection, Actor actor, long id, string? name, long? categoryId,
        PostProcessing? postProcessing, string? password, CancellationToken ct = default)
    {
        var jobs = await ChangeableAsync(db, actor, [id], ct);
        if (jobs is not [var job])
        {
            return Outcome<DownloadJob>.Denied();
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            job.Name = Cut(name.Trim(), MaxNameLength)!;
        }

        if (categoryId is not null && (categoryId == 0 || await db.Categories.AnyAsync(c => c.Id == categoryId, ct)))
        {
            job.CategoryId = categoryId == 0 ? null : categoryId;
        }

        job.PostProcessing = postProcessing;
        if (password is not null)
        {
            job.PasswordProtected = password.Length == 0 ? null : protection.CreateProtector(PasswordPurpose).Protect(password);
        }

        await db.SaveChangesAsync(ct);
        return Outcome<DownloadJob>.Success(job);
    }

    // ---- the queue as a whole ---------------------------------------------------------------------------------------------------

    /// <summary>Pauses the whole queue (Force downloads go on), for <paramref name="minutes"/> or until resumed.</summary>
    public static async Task<Outcome<bool>> PauseQueueAsync(AppDbContext db, DownloadManager manager, Actor actor, int? minutes, CancellationToken ct = default)
    {
        if (!actor.MayAdminister)
        {
            return Outcome<bool>.Denied();
        }

        var s = await SettingsAsync(db, ct);
        s.QueuePaused = true;
        s.QueuePausedUntil = minutes is > 0 ? DateTime.UtcNow.AddMinutes(minutes.Value) : null;
        ActivityLog.Add(db, actor.UserId, "queue", Text.T("Queue.Paused"), minutes is > 0 ? $"{minutes} min" : null);
        await db.SaveChangesAsync(ct);
        manager.ApplySettings(s);
        return Outcome<bool>.Success(true);
    }

    public static async Task<Outcome<bool>> ResumeQueueAsync(AppDbContext db, DownloadManager manager, Actor actor, CancellationToken ct = default)
    {
        if (!actor.MayAdminister)
        {
            return Outcome<bool>.Denied();
        }

        var s = await SettingsAsync(db, ct);
        s.QueuePaused = false;
        s.QueuePausedUntil = null;
        ActivityLog.Add(db, actor.UserId, "queue", Text.T("Queue.Resumed"));
        await db.SaveChangesAsync(ct);
        manager.ApplySettings(s);
        manager.Wake();
        return Outcome<bool>.Success(true);
    }

    /// <summary>Sets the speed limit in KB/s (0 = none); it applies at once to every running download.</summary>
    public static async Task<Outcome<bool>> SetSpeedLimitAsync(AppDbContext db, DownloadManager manager, Actor actor, int kbps, CancellationToken ct = default)
    {
        if (!actor.MayAdminister || kbps is < 0 or > 10_000_000)
        {
            return Outcome<bool>.Denied();
        }

        var s = await SettingsAsync(db, ct);
        s.SpeedLimitKbps = kbps;
        ActivityLog.Add(db, actor.UserId, "speed", kbps == 0 ? Text.T("Queue.NoLimit") : $"{kbps} KB/s");
        await db.SaveChangesAsync(ct);
        manager.ApplySettings(s);
        return Outcome<bool>.Success(true);
    }

    public static async Task<Outcome<bool>> SetParallelAsync(AppDbContext db, DownloadManager manager, Actor actor, int parallel, CancellationToken ct = default)
    {
        if (!actor.MayAdminister || parallel is < 1 or > 20)
        {
            return Outcome<bool>.Denied();
        }

        var s = await SettingsAsync(db, ct);
        s.MaxParallelDownloads = parallel;
        await db.SaveChangesAsync(ct);
        manager.ApplySettings(s);
        manager.Wake();
        return Outcome<bool>.Success(true);
    }

    // ---- lists ------------------------------------------------------------------------------------------------------------------

    /// <summary>The queue in the order it is worked on, with the live progress of the running downloads. Every person sees the whole queue.</summary>
    public static async Task<IReadOnlyList<QueueRow>> QueueAsync(AppDbContext db, DownloadManager manager, Actor actor, string? search = null, CancellationToken ct = default)
    {
        var query = db.DownloadJobs.AsNoTracking().Where(j => j.Status < DownloadStatus.Completed);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = Like(search);
            query = query.Where(j => EF.Functions.ILike(j.Name, pattern));
        }

        var jobs = await query.OrderByDescending(j => j.Priority).ThenBy(j => j.QueuePosition).ThenBy(j => j.Id)
            .Select(j => new { Job = j, Category = j.Category != null ? j.Category.Name : null })
            .ToListAsync(ct);
        return jobs.Select(x =>
        {
            var j = x.Job;
            var p = manager.ProgressOf(j.Id);
            return new QueueRow(j.Id, j.Token, j.Name, j.Kind, p?.Stage ?? j.Status, j.Priority, x.Category,
                Math.Max(p?.Total ?? 0, j.TotalBytes), p?.Downloaded ?? j.DownloadedBytes, p?.Missing ?? j.MissingBytes, p?.Speed ?? 0, p?.Eta, p?.Detail, p?.StageShare,
                j.CreateDate, j.AddedBy, j.CreateUserId, j.Error);
        }).ToList();
    }

    /// <summary>The history (finished and failed downloads), newest first, a page of it.</summary>
    public static async Task<(IReadOnlyList<HistoryRow> Rows, int Total)> HistoryAsync(AppDbContext db, Actor actor, string? search, DownloadStatus? status, long? categoryId,
        int page, int pageSize, CancellationToken ct = default)
    {
        var query = db.DownloadJobs.AsNoTracking().Where(j => j.Status == DownloadStatus.Completed || j.Status == DownloadStatus.Failed);
        if (status is DownloadStatus.Completed or DownloadStatus.Failed)
        {
            query = query.Where(j => j.Status == status);
        }

        if (categoryId is { } cid)
        {
            query = query.Where(j => j.CategoryId == cid);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = Like(search);
            query = query.Where(j => EF.Functions.ILike(j.Name, pattern) || EF.Functions.ILike(j.ReleaseTitle ?? string.Empty, pattern));
        }

        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(j => j.CompletedDate).ThenByDescending(j => j.Id)
            .Skip((Math.Max(1, page) - 1) * pageSize).Take(pageSize)
            .Select(j => new HistoryRow(j.Id, j.Token, j.Name, j.Kind, j.Status, j.Category != null ? j.Category.Name : null, Math.Max(j.TotalBytes, j.DownloadedBytes),
                j.DownloadSeconds, j.CompletedDate, j.StoragePath, j.Error, j.AddedBy, j.CreateUserId))
            .ToListAsync(ct);
        return (rows, total);
    }

    /// <summary>One download (queue or history) for its page; null when it does not exist.</summary>
    public static Task<DownloadJob?> FindAsync(AppDbContext db, Actor actor, long id, CancellationToken ct = default)
        => db.DownloadJobs.AsNoTracking().Include(j => j.Category).FirstOrDefaultAsync(j => j.Id == id, ct);

    /// <summary>Remembers the score a release had in the search it was grabbed from.</summary>
    public static Task SetScoreAsync(AppDbContext db, long jobId, int score, CancellationToken ct = default)
        => db.DownloadJobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s.SetProperty(j => j.Score, score), ct);

    /// <summary>The names around a download for its page: the indexer it came from, the library item it is for, the storage it went to.</summary>
    public static async Task<(string? Indexer, string? LibraryItem, string? Storage)> DetailsAsync(AppDbContext db, DownloadJob job, CancellationToken ct = default)
    {
        var indexer = job.IndexerId is { } i ? await db.Indexers.IgnoreQueryFilters().Where(x => x.Id == i).Select(x => x.Name).FirstOrDefaultAsync(ct) : null;
        var item = job.LibraryItemId is { } l ? await db.LibraryItems.IgnoreQueryFilters().Where(x => x.Id == l).Select(x => x.Title).FirstOrDefaultAsync(ct) : null;
        var storage = job.StorageLocationId is { } s ? await db.StorageLocations.IgnoreQueryFilters().Where(x => x.Id == s).Select(x => x.Name).FirstOrDefaultAsync(ct) : null;
        return (indexer, item, storage);
    }

    /// <summary>Removes the history entries of a state (completed, failed or both) the actor may change. The files stay.</summary>
    public static async Task<Outcome<int>> ClearHistoryAsync(AppDbContext db, Actor actor, DownloadStatus? status, CancellationToken ct = default)
    {
        if (!actor.CanWrite)
        {
            return Outcome<int>.Denied();
        }

        var query = db.DownloadJobs.Where(j => j.Status == DownloadStatus.Completed || j.Status == DownloadStatus.Failed);
        if (status is DownloadStatus.Completed or DownloadStatus.Failed)
        {
            query = query.Where(j => j.Status == status);
        }

        if (!actor.IsAdmin)
        {
            query = query.Where(j => j.CreateUserId == actor.UserId);
        }

        var count = await query.ExecuteDeleteAsync(ct);
        ActivityLog.Add(db, actor.UserId, "history", Text.T("History.Cleared"), count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await db.SaveChangesAsync(ct);
        return Outcome<int>.Success(count);
    }

    /// <summary>The categories for a choice (forms, the SABnzbd API, MCP): every person may see them.</summary>
    public static async Task<IReadOnlyList<CategoryChoice>> CategoriesAsync(AppDbContext db, CancellationToken ct = default)
        => await db.Categories.AsNoTracking().OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
            .Select(c => new CategoryChoice(c.Id, c.Name, c.MediaType, c.IsDefault, c.Priority, c.PostProcessing)).ToListAsync(ct);

    // ---- helpers ----------------------------------------------------------------------------------------------------------------

    /// <summary>The jobs of <paramref name="ids"/> the actor may change; null when one of them may not be changed (or none exists).</summary>
    private static async Task<List<DownloadJob>?> ChangeableAsync(AppDbContext db, Actor actor, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (!actor.CanWrite || ids.Count == 0)
        {
            return null;
        }

        var jobs = await db.DownloadJobs.Where(j => ids.Contains(j.Id)).ToListAsync(ct);
        return jobs.Count == 0 || jobs.Any(j => !actor.MayChange(j.CreateUserId)) ? null : jobs;
    }

    /// <summary>Adds a line to the steps of a job (kept to the last 20 000 characters).</summary>
    public static void AppendLog(DownloadJob job, string stage, string text)
    {
        var line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} [{stage}] {text}";
        var log = string.IsNullOrEmpty(job.StageLog) ? line : job.StageLog + "\n" + line;
        job.StageLog = log.Length > 20000 ? log[^20000..] : log;
    }

    private static string Like(string search) => "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    private static string? Cut(string? text, int max) => text is null ? null : text.Length > max ? text[..max] : text;

    internal static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the housekeeping takes it later
        }
    }

    internal static void TryDeleteFile(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the housekeeping takes it later
        }
    }
}
