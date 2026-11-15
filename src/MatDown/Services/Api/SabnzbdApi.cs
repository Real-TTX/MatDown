using System.Globalization;
using MatDown.Data;
using MatDown.Services.Downloads;
using MatDown.Services.Locations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Api;

/// <summary>
/// The SABnzbd API (<c>/sabnzbd/api?mode=…&amp;apikey=…&amp;output=json</c>): what Sonarr, Radarr, Readarr, Lidarr, LazyLibrarian and NZBHydra use of a download client –
/// version, config (the complete folder and the categories), queue and history (with pause, resume, delete, priority, retry), addurl and addfile, pause and resume
/// of the whole queue, the speed limit and the categories. In those programs MatDown is added as "SABnzbd" with the URL base <c>sabnzbd</c> and an API key of
/// MatDown (a full key: they add and remove). Answers are always JSON. The ids are <c>SABnzbd_nzo_&lt;token&gt;</c>.
/// </summary>
public static class SabnzbdApi
{
    public const string Prefix = "SABnzbd_nzo_";

    /// <summary>The version programs see (they check a minimum).</summary>
    public const string Version = "4.3.3";

    public static void MapSabnzbdApi(this WebApplication app)
    {
        app.MapMethods("/sabnzbd/api", ["GET", "POST"], HandleAsync).AllowAnonymous().RequireRateLimiting("api").DisableAntiforgery();
    }

    private static async Task<IResult> HandleAsync(HttpContext http, AppDbContext db, DownloadManager manager, DownloadFolders folders, IDataProtectionProvider protection,
        DownloadQueue queue, LocationConnections connections)
    {
        var caller = ApiAuth.Caller(http)!;
        var actor = caller.Actor("sabnzbd");
        var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync(http.RequestAborted) : null;
        string? Arg(string name) => http.Request.Query.TryGetValue(name, out var q) && q.Count > 0 ? q.ToString() : form?[name].ToString() is { Length: > 0 } f ? f : null;
        var ct = http.RequestAborted;
        var mode = Arg("mode")?.ToLowerInvariant();
        var name = Arg("name")?.ToLowerInvariant();

        switch (mode)
        {
            case "version":
                return Results.Json(new { version = Version });
            case "auth":
                return Results.Json(new { auth = "apikey" });
            case "get_cats":
                return Results.Json(new { categories = new[] { "*" }.Concat((await DownloadService.CategoriesAsync(db, ct)).Select(c => c.Name)) });
            case "get_config":
                return Results.Json(new { config = await ConfigAsync(db, folders, ct) });
            case "warnings":
                return Results.Json(new { warnings = Array.Empty<string>() });
            case "fullstatus":
            case "status":
                return Results.Json(new { status = await QueueAsync(db, manager, queue, actor, 0, 1000, ct) });
            case "queue" when name is null:
                return Results.Json(new { queue = await QueueAsync(db, manager, queue, actor, Int(Arg("start")) ?? 0, Int(Arg("limit")) ?? 1000, ct) });
            case "queue" when name is "pause" or "resume" or "delete" or "priority":
                return await QueueActionAsync(db, manager, folders, actor, name, Arg("value"), Arg("value2"), Arg("del_files") == "1", ct);
            case "history" when name == "delete":
                return await HistoryDeleteAsync(db, manager, folders, actor, Arg("value"), Arg("del_files") == "1", ct);
            case "history":
                return Results.Json(new { history = await HistoryAsync(db, connections, folders, actor, Int(Arg("start")) ?? 0, Int(Arg("limit")) ?? 100, Arg("category"), Arg("nzo_ids"), Arg("failed_only") == "1", ct) });
            case "retry":
                return Status(await DownloadService.RetryAsync(db, manager, actor, await IdsAsync(db, Arg("value"), ct), ct));
            case "pause":
                return Status(await DownloadService.PauseQueueAsync(db, manager, actor, null, ct));
            case "resume":
                return Status(await DownloadService.ResumeQueueAsync(db, manager, actor, ct));
            case "config" when name == "speedlimit":
                return Status(await DownloadService.SetSpeedLimitAsync(db, manager, actor, SpeedOf(Arg("value")), ct));
            case "change_cat":
                return await ChangeCategoryAsync(db, protection, actor, Arg("value"), Arg("value2"), ct);
            case "addurl":
                return await AddAsync(db, manager, folders, protection, actor, Arg("name"), null, Arg, ct);
            case "addfile":
            case "addlocalfile":
                var file = form?.Files.GetFile("name") ?? form?.Files.GetFile("nzbfile") ?? form?.Files.FirstOrDefault();
                if (file is null)
                {
                    return Error("No file");
                }

                using (var memory = new MemoryStream())
                {
                    await file.CopyToAsync(memory, ct);
                    return await AddAsync(db, manager, folders, protection, actor, file.FileName, memory.ToArray(), Arg, ct);
                }

            default:
                return Error("not implemented");
        }
    }

    private static async Task<IResult> AddAsync(AppDbContext db, DownloadManager manager, DownloadFolders folders, IDataProtectionProvider protection, Actor actor,
        string? source, byte[]? nzb, Func<string, string?> arg, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return Error("expects one parameter");
        }

        var request = new AddDownload(source)
        {
            Kind = nzb is not null ? DownloadKind.Usenet : DownloadService.DetectKind(source) is DownloadKind.Http ? DownloadKind.Usenet : null,
            Name = arg("nzbname"),
            Category = arg("cat"),
            Priority = PriorityOf(arg("priority")),
            PostProcessing = PostOf(arg("pp")),
            Password = arg("password"),
            NzbContent = nzb,
            Paused = arg("priority") == "-2",
        };
        var result = await DownloadService.AddAsync(db, manager, folders, protection, actor, request, ct);
        return result.Ok
            ? Results.Json(new { status = true, nzo_ids = new[] { Prefix + result.Value!.Token.ToString("N") } })
            : Error(result.Error ?? "not allowed");
    }

    private static async Task<object> QueueAsync(AppDbContext db, DownloadManager manager, DownloadQueue queue, Actor actor, int start, int limit, CancellationToken ct)
    {
        var status = await queue.StatusAsync(ct);
        var rows = await DownloadService.QueueAsync(db, manager, actor, null, ct);
        var tokens = rows.ToDictionary(r => r.Id, r => r.Token);
        var left = rows.Sum(r => Math.Max(0, r.Total - r.Downloaded));
        var speed = status.Speed;
        return new
        {
            status = status.Paused ? "Paused" : status.Running > 0 ? "Downloading" : "Idle",
            paused = status.Paused,
            pause_int = status.PausedUntil is { } until ? ((int)Math.Max(0, (until - DateTime.UtcNow).TotalMinutes)).ToString(CultureInfo.InvariantCulture) : "0",
            speedlimit = status.SpeedLimitKbps > 0 ? status.SpeedLimitKbps.ToString(CultureInfo.InvariantCulture) : "100",
            speedlimit_abs = status.SpeedLimitKbps > 0 ? (status.SpeedLimitKbps * 1024L).ToString(CultureInfo.InvariantCulture) : string.Empty,
            kbpersec = (speed / 1024.0).ToString("0.00", CultureInfo.InvariantCulture),
            speed = Size(speed),
            mbleft = Mb(left),
            mb = Mb(rows.Sum(r => r.Total)),
            sizeleft = Size(left),
            size = Size(rows.Sum(r => r.Total)),
            timeleft = Time(speed > 0 ? left / speed : 0),
            noofslots = rows.Count,
            noofslots_total = rows.Count,
            limit,
            start,
            version = Version,
            slots = rows.Skip(start).Take(Math.Max(1, limit)).Select((r, i) => new
            {
                index = start + i,
                nzo_id = Prefix + tokens[r.Id].ToString("N"),
                filename = r.Name,
                status = SabStatus(r.Status),
                cat = r.Category ?? "*",
                priority = PriorityName(r.Priority),
                mb = Mb(r.Total),
                mbleft = Mb(Math.Max(0, r.Total - r.Downloaded)),
                mbmissing = Mb(r.Missing),
                size = Size(r.Total),
                sizeleft = Size(Math.Max(0, r.Total - r.Downloaded)),
                percentage = Ui.Percent(r.Downloaded, r.Total).ToString(CultureInfo.InvariantCulture),
                timeleft = Time(r.Eta ?? 0),
                avg_age = "0d",
                script = "None",
                password = string.Empty,
                unpackopts = "3",
                labels = Array.Empty<string>(),
                has_rating = false,
            }),
        };
    }

    private static async Task<object> HistoryAsync(AppDbContext db, LocationConnections connections, DownloadFolders folders, Actor actor, int start, int limit, string? category,
        string? ids, bool failedOnly, CancellationToken ct)
    {
        var query = db.DownloadJobs.AsNoTracking().Include(j => j.Category).Where(j => j.Status == DownloadStatus.Completed || j.Status == DownloadStatus.Failed);
        if (failedOnly)
        {
            query = query.Where(j => j.Status == DownloadStatus.Failed);
        }

        if (!string.IsNullOrWhiteSpace(category) && category != "*")
        {
            var name = category.ToLowerInvariant();
            query = query.Where(j => j.Category != null && j.Category.Name == name);
        }

        if (!string.IsNullOrWhiteSpace(ids))
        {
            var tokens = ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(TokenOf).OfType<Guid>().ToList();
            query = query.Where(j => tokens.Contains(j.Token));
        }

        var total = await query.CountAsync(ct);
        var jobs = await query.OrderByDescending(j => j.CompletedDate).Skip(start).Take(Math.Clamp(limit, 1, 1000)).ToListAsync(ct);
        var locations = await db.StorageLocations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);
        return new
        {
            noofslots = total,
            total_size = Size(jobs.Sum(j => j.TotalBytes)),
            slots = jobs.Select(j =>
            {
                var path = PathOf(j, locations, folders);
                return new
                {
                    nzo_id = Prefix + j.Token.ToString("N"),
                    name = j.Name,
                    nzb_name = j.ReleaseTitle ?? j.Name,
                    category = j.Category?.Name ?? "*",
                    pp = "D",
                    script = "None",
                    status = j.Status == DownloadStatus.Completed ? "Completed" : "Failed",
                    fail_message = j.Error ?? string.Empty,
                    storage = path,
                    path,
                    bytes = Math.Max(j.TotalBytes, j.DownloadedBytes),
                    downloaded = j.DownloadedBytes,
                    size = Size(Math.Max(j.TotalBytes, j.DownloadedBytes)),
                    download_time = j.DownloadSeconds,
                    postproc_time = 0,
                    completed = j.CompletedDate is { } c ? new DateTimeOffset(DateTime.SpecifyKind(c, DateTimeKind.Utc)).ToUnixTimeSeconds() : 0,
                    completeness = (int?)null,
                    report = string.Empty,
                    url = string.Empty,
                    stage_log = Array.Empty<object>(),
                    loaded = false,
                    retry = j.Status == DownloadStatus.Failed ? 1 : 0,
                };
            }),
        };
    }

    /// <summary>Where the files of a finished download are, as a path the programs can use: a local storage its folder on the server, a share its address, else the complete folder.</summary>
    public static string PathOf(DownloadJob job, IReadOnlyDictionary<long, StorageLocation> locations, DownloadFolders folders)
    {
        var relative = (job.StoragePath ?? string.Empty).Trim('/');
        if (job.StorageLocationId is { } id && locations.TryGetValue(id, out var location))
        {
            return location.Kind switch
            {
                LocationKind.Local => Path.Combine(location.RootPath, relative).Replace('\\', '/'),
                LocationKind.Smb => $"//{location.Host}/{location.Share}/{CombineRemote(location.RootPath, relative)}".Replace("//" + "/", "//"),
                LocationKind.WebDav => $"{location.Url?.TrimEnd('/')}/{CombineRemote(location.RootPath, relative)}",
                _ => $"{location.Kind.ToString().ToLowerInvariant()}://{location.Host}/{CombineRemote(location.RootPath, relative)}",
            };
        }

        return Path.Combine(folders.Complete, relative).Replace('\\', '/');
    }

    private static string CombineRemote(string? root, string relative) => string.Join('/', new[] { (root ?? string.Empty).Trim('/'), relative }.Where(p => p.Length > 0));

    private static async Task<object> ConfigAsync(AppDbContext db, DownloadFolders folders, CancellationToken ct)
    {
        var categories = await db.Categories.AsNoTracking().Include(c => c.StorageLocation).OrderBy(c => c.SortOrder).ToListAsync(ct);
        return new
        {
            misc = new
            {
                complete_dir = folders.Complete.Replace('\\', '/'),
                download_dir = folders.Incomplete.Replace('\\', '/'),
                enable_tv_sorting = false,
                enable_movie_sorting = false,
                enable_date_sorting = false,
                pre_check = false,
                history_retention = string.Empty,
                history_retention_option = "all",
                api_key = string.Empty,
                nzb_key = string.Empty,
                version = Version,
            },
            categories = new[] { new { name = "*", order = 0, pp = "3", script = "Default", dir = string.Empty, priority = -100 } }
                .Concat(categories.Select((c, i) => new
                {
                    name = c.Name,
                    order = i + 1,
                    pp = ((int)c.PostProcessing).ToString(CultureInfo.InvariantCulture),
                    script = "Default",
                    dir = c.StorageLocation is { Kind: LocationKind.Local } l ? Path.Combine(l.RootPath, c.Folder ?? string.Empty).Replace('\\', '/') : c.Folder ?? string.Empty,
                    priority = (int)c.Priority,
                })),
            sorters = Array.Empty<object>(),
            servers = Array.Empty<object>(),
        };
    }

    private static async Task<IResult> QueueActionAsync(AppDbContext db, DownloadManager manager, DownloadFolders folders, Actor actor, string name, string? value, string? value2,
        bool deleteFiles, CancellationToken ct)
    {
        var ids = await IdsAsync(db, value, ct);
        var result = name switch
        {
            "pause" => await DownloadService.PauseAsync(db, manager, actor, ids, ct),
            "resume" => await DownloadService.ResumeAsync(db, manager, actor, ids, ct),
            "delete" => await DownloadService.DeleteAsync(db, manager, folders, actor, ids, deleteFiles, ct),
            _ => await DownloadService.SetPriorityAsync(db, manager, actor, ids, PriorityOf(value2) ?? DownloadPriority.Normal, ct),
        };
        return result.Ok ? Results.Json(new { status = true, nzo_ids = (value ?? string.Empty).Split(',') }) : Error(result.Error ?? "not allowed");
    }

    private static async Task<IResult> HistoryDeleteAsync(AppDbContext db, DownloadManager manager, DownloadFolders folders, Actor actor, string? value, bool deleteFiles, CancellationToken ct)
    {
        if (value is "all" or "completed" or "failed")
        {
            return Status(await DownloadService.ClearHistoryAsync(db, actor, value switch { "completed" => DownloadStatus.Completed, "failed" => DownloadStatus.Failed, _ => null }, ct));
        }

        return Status(await DownloadService.DeleteAsync(db, manager, folders, actor, await IdsAsync(db, value, ct), deleteFiles, ct));
    }

    private static async Task<IResult> ChangeCategoryAsync(AppDbContext db, IDataProtectionProvider protection, Actor actor, string? value, string? category, CancellationToken ct)
    {
        var ids = await IdsAsync(db, value, ct);
        var name = (category ?? string.Empty).ToLowerInvariant();
        var categoryId = name is "" or "*" ? 0 : await db.Categories.Where(c => c.Name == name).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct) ?? 0;
        foreach (var id in ids)
        {
            var job = await db.DownloadJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct);
            if (job is null)
            {
                continue;
            }

            var result = await DownloadService.UpdateAsync(db, protection, actor, id, null, categoryId, job.PostProcessing, null, ct);
            if (!result.Ok)
            {
                return Error("not allowed");
            }
        }

        return Results.Json(new { status = true });
    }

    private static async Task<IReadOnlyCollection<long>> IdsAsync(AppDbContext db, string? value, CancellationToken ct)
    {
        var tokens = (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(TokenOf).OfType<Guid>().ToList();
        return tokens.Count == 0 ? [] : await db.DownloadJobs.Where(j => tokens.Contains(j.Token)).Select(j => j.Id).ToListAsync(ct);
    }

    public static Guid? TokenOf(string id)
    {
        var text = id.Trim();
        if (text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[Prefix.Length..];
        }

        return Guid.TryParse(text, out var token) ? token : null;
    }

    private static IResult Status<T>(Outcome<T> result) => result.Ok ? Results.Json(new { status = true }) : Error(result.Error ?? "not allowed");

    private static IResult Error(string message) => Results.Json(new { status = false, error = message });

    private static int? Int(string? text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>The priorities of SABnzbd: -100 default, -2 paused, -1 low, 0 normal, 1 high, 2 force.</summary>
    public static DownloadPriority? PriorityOf(string? text) => Int(text) switch
    {
        -1 => DownloadPriority.Low,
        0 => DownloadPriority.Normal,
        1 => DownloadPriority.High,
        2 => DownloadPriority.Force,
        _ => null,
    };

    private static PostProcessing? PostOf(string? text) => Int(text) switch
    {
        0 => PostProcessing.None,
        1 => PostProcessing.Repair,
        2 => PostProcessing.Unpack,
        3 => PostProcessing.Delete,
        _ => null,
    };

    /// <summary>A speed limit as SABnzbd takes it: <c>500K</c>, <c>5M</c>, a plain number in KB/s; 0 or empty = none.</summary>
    public static int SpeedOf(string? text)
    {
        var value = (text ?? string.Empty).Trim().ToUpperInvariant();
        if (value.Length == 0)
        {
            return 0;
        }

        var factor = value[^1] switch { 'K' => 1.0, 'M' => 1024.0, 'G' => 1024.0 * 1024, _ => 1.0 };
        var number = char.IsLetter(value[^1]) ? value[..^1] : value;
        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? (int)Math.Clamp(n * factor, 0, 10_000_000) : 0;
    }

    private static string SabStatus(DownloadStatus status) => status switch
    {
        DownloadStatus.Queued => "Queued",
        DownloadStatus.Paused => "Paused",
        DownloadStatus.Fetching => "Fetching",
        DownloadStatus.Downloading => "Downloading",
        DownloadStatus.Verifying => "Verifying",
        DownloadStatus.Extracting => "Extracting",
        DownloadStatus.Moving => "Moving",
        DownloadStatus.Completed => "Completed",
        _ => "Failed",
    };

    private static string PriorityName(DownloadPriority priority) => priority switch
    {
        DownloadPriority.Force => "Force",
        DownloadPriority.High => "High",
        DownloadPriority.Low => "Low",
        _ => "Normal",
    };

    private static string Mb(long bytes) => (bytes / 1024.0 / 1024.0).ToString("0.00", CultureInfo.InvariantCulture);

    private static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private static string Time(long seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);
}
