using System.ComponentModel;
using MatDown.Data;
using MatDown.Services.Downloads;
using Microsoft.AspNetCore.DataProtection;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MatDown.Services.Mcp;

/// <summary>The downloads: the state, the queue, the history, one download; adding, pausing, resuming, retrying, removing; the queue as a whole and the speed limit.</summary>
[McpServerToolType]
public static class DownloadTools
{
    private const string IdsHelp = "The ids of the downloads (from list_queue or list_history).";

    [McpServerTool(Name = "get_status", ReadOnly = true), Description("The state of MatDown: the queue paused or running, the speed now, the speed limit in force, how many downloads wait and run, the version.")]
    public static async Task<object> GetStatus(DownloadQueue queue, CancellationToken ct = default)
    {
        var s = await queue.StatusAsync(ct);
        return new { version = AppInfo.Version, paused = s.Paused, pausedUntil = s.PausedUntil, speed = Ui.Speed(s.Speed), limitKbps = s.LimitInForceKbps, queued = s.Queued, running = s.Running };
    }

    [McpServerTool(Name = "list_queue", ReadOnly = true), Description("The queue in the order it is worked on: id, name, kind, state, priority, category, size, downloaded, speed, time left, what happens now.")]
    public static async Task<object> ListQueue(AppDbContext db, DownloadManager manager, IHttpContextAccessor http,
        [Description("Only names containing this text.")] string? search = null, CancellationToken ct = default)
    {
        var rows = await DownloadService.QueueAsync(db, manager, McpSetup.ActorOf(http), search, ct);
        return rows.Select(r => new
        {
            r.Id, r.Name, kind = r.Kind, status = r.Status, priority = r.Priority, category = r.Category, size = Ui.Bytes(r.Total), downloaded = Ui.Bytes(r.Downloaded),
            percent = Ui.Percent(r.Downloaded, r.Total), speed = r.Speed > 0 ? Ui.Speed(r.Speed) : null, eta = r.Eta is { } e ? Ui.Duration(e) : null, detail = r.Detail, error = r.Error,
        });
    }

    [McpServerTool(Name = "list_history", ReadOnly = true), Description("Finished and failed downloads, newest first: id, name, state, category, size, when, where the files went, why it failed.")]
    public static async Task<object> ListHistory(AppDbContext db, IHttpContextAccessor http,
        [Description("completed, failed or empty for both.")] string? state = null,
        [Description("Only names containing this text.")] string? search = null,
        [Description("Page (50 per page, default 1).")] int? page = null, CancellationToken ct = default)
    {
        DownloadStatus? status = state switch { "completed" => DownloadStatus.Completed, "failed" => DownloadStatus.Failed, _ => null };
        var (rows, total) = await DownloadService.HistoryAsync(db, McpSetup.ActorOf(http), search, status, null, page ?? 1, 50, ct);
        return new { total, rows = rows.Select(r => new { r.Id, r.Name, kind = r.Kind, status = r.Status, r.Category, size = Ui.Bytes(r.Size), completed = r.Completed, where = r.StoragePath, error = r.Error }) };
    }

    [McpServerTool(Name = "get_download", ReadOnly = true), Description("One download with its details and the last lines of its log (the steps: download, repair, unpack, move).")]
    public static async Task<object> GetDownload(AppDbContext db, IHttpContextAccessor http, [Description("The id of the download.")] long id, CancellationToken ct = default)
    {
        var job = await DownloadService.FindAsync(db, McpSetup.ActorOf(http), id, ct) ?? throw new McpException($"Download {id} not found.");
        return new
        {
            job.Id, job.Name, kind = job.Kind, status = job.Status, priority = job.Priority, category = job.Category?.Name, source = GrabService.Display(job.Source),
            size = Ui.Bytes(job.TotalBytes), downloaded = Ui.Bytes(job.DownloadedBytes), missing = job.MissingBytes > 0 ? Ui.Bytes(job.MissingBytes) : null,
            job.Error, where = job.StoragePath, job.ReleaseTitle, job.Quality, job.Score, added = job.CreateDate, completed = job.CompletedDate,
            log = (job.StageLog ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(30),
        };
    }

    [McpServerTool(Name = "add_download"), Description("Adds a download from any source: an address (http/https), an NZB link of an indexer, the 32-digit MD5 of Anna's Archive, an identifier or page of archive.org, or a video, playlist or channel address (yt-dlp). The kind is found by itself unless given.")]
    public static async Task<object> AddDownload(AppDbContext db, DownloadManager manager, DownloadFolders folders, IDataProtectionProvider protection, IHttpContextAccessor http,
        [Description("The source.")] string source,
        [Description("The category by name (list_categories); empty = the default.")] string? category = null,
        [Description("usenet, http, internetArchive, annasArchive or youTube; empty = found by itself.")] string? kind = null,
        [Description("A name for the download; empty = from the source.")] string? name = null,
        [Description("low, normal, high or force.")] string? priority = null,
        [Description("The password of the archives, if known.")] string? password = null, CancellationToken ct = default)
    {
        var result = await DownloadService.AddAsync(db, manager, folders, protection, McpSetup.ActorOf(http), new Downloads.AddDownload(source)
        {
            Kind = Enum.TryParse<DownloadKind>(kind, true, out var k) ? k : null,
            Category = category,
            Name = name,
            Priority = Enum.TryParse<DownloadPriority>(priority, true, out var p) ? p : null,
            Password = password,
        }, ct);
        return result.Ok ? new { result.Value!.Id, result.Value.Name, kind = result.Value.Kind, status = result.Value.Status } : throw new McpException(result.Error ?? "Not allowed.");
    }

    [McpServerTool(Name = "pause_downloads"), Description("Pauses downloads; a running one stops and keeps what it has.")]
    public static async Task<object> Pause(AppDbContext db, DownloadManager manager, IHttpContextAccessor http, [Description(IdsHelp)] long[] ids, CancellationToken ct = default)
        => Count(await DownloadService.PauseAsync(db, manager, McpSetup.ActorOf(http), ids, ct));

    [McpServerTool(Name = "resume_downloads"), Description("Lets paused downloads go on.")]
    public static async Task<object> Resume(AppDbContext db, DownloadManager manager, IHttpContextAccessor http, [Description(IdsHelp)] long[] ids, CancellationToken ct = default)
        => Count(await DownloadService.ResumeAsync(db, manager, McpSetup.ActorOf(http), ids, ct));

    [McpServerTool(Name = "retry_downloads"), Description("Puts failed downloads back into the queue.")]
    public static async Task<object> Retry(AppDbContext db, DownloadManager manager, IHttpContextAccessor http, [Description(IdsHelp)] long[] ids, CancellationToken ct = default)
        => Count(await DownloadService.RetryAsync(db, manager, McpSetup.ActorOf(http), ids, ct));

    [McpServerTool(Name = "delete_downloads", Destructive = true), Description("Removes downloads from the queue or the history. With delete_files the files a finished download put into its storage are deleted too (cannot be undone).")]
    public static async Task<object> Delete(AppDbContext db, DownloadManager manager, DownloadFolders folders, IHttpContextAccessor http, [Description(IdsHelp)] long[] ids,
        [Description("Also delete the files in the storage.")] bool delete_files = false, CancellationToken ct = default)
        => Count(await DownloadService.DeleteAsync(db, manager, folders, McpSetup.ActorOf(http), ids, delete_files, ct));

    [McpServerTool(Name = "pause_queue"), Description("Pauses the whole queue (Force downloads go on), for some minutes or until resumed. Administrators only.")]
    public static async Task<object> PauseQueue(AppDbContext db, DownloadManager manager, IHttpContextAccessor http,
        [Description("Minutes; empty = until resume_queue.")] int? minutes = null, CancellationToken ct = default)
        => Ok(await DownloadService.PauseQueueAsync(db, manager, McpSetup.ActorOf(http), minutes, ct));

    [McpServerTool(Name = "resume_queue"), Description("Lets the whole queue go on. Administrators only.")]
    public static async Task<object> ResumeQueue(AppDbContext db, DownloadManager manager, IHttpContextAccessor http, CancellationToken ct = default)
        => Ok(await DownloadService.ResumeQueueAsync(db, manager, McpSetup.ActorOf(http), ct));

    [McpServerTool(Name = "set_speed_limit"), Description("Sets the speed limit of all downloads in KB/s (0 = no limit). Administrators only.")]
    public static async Task<object> SetSpeedLimit(AppDbContext db, DownloadManager manager, IHttpContextAccessor http, [Description("KB/s, 0 = no limit.")] int kbps, CancellationToken ct = default)
        => Ok(await DownloadService.SetSpeedLimitAsync(db, manager, McpSetup.ActorOf(http), kbps, ct));

    [McpServerTool(Name = "list_categories", ReadOnly = true), Description("The categories (where a download goes and how it is named): name, media type, priority, post-processing; one is the default.")]
    public static async Task<object> ListCategories(AppDbContext db, CancellationToken ct = default)
        => (await DownloadService.CategoriesAsync(db, ct)).Select(c => new { c.Name, mediaType = c.MediaType, c.IsDefault, priority = c.Priority, postProcessing = c.PostProcessing });

    private static object Count(Outcome<int> result)
        => result.NotAllowed ? throw new McpException("Not found, or you may not change these downloads.") : result.Ok ? new { count = result.Value } : throw new McpException(result.Error!);

    private static object Ok(Outcome<bool> result)
        => result.NotAllowed ? throw new McpException("Only an administrator may change the queue as a whole.") : new { ok = true };
}
