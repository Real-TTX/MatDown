using System.Text.Json;
using System.Text.Json.Serialization;
using MatDown.Data;
using MatDown.Services.Downloads;
using MatDown.Services.Indexers;
using MatDown.Services.Library;
using Microsoft.AspNetCore.DataProtection;

namespace MatDown.Services.Api;

public sealed record ApiAddRequest(string Source, string? Kind, string? Name, string? Category, string? Priority, string? Password, bool Paused = false);

public sealed record ApiGrabRequest(Guid ReleaseId, string? Category, long? LibraryItemId);

public sealed record ApiPauseRequest(int? Minutes);

public sealed record ApiSpeedRequest(int Kbps);

public sealed record ApiLibraryRequest(string Title, string? MediaType, string? Creator, int? Year, string? Isbn, string? Language, string? SubscriptionUrl, long? CategoryId,
    long? QualityProfileId, bool Monitored = true);

/// <summary>
/// The API of MatDown (<c>/api/v1</c>, JSON, an API key): the state, the queue and the history, adding, pausing, resuming, retrying and removing downloads, the queue
/// as a whole and the speed limit, the search over the indexers with grab, the library and the categories. A read-only key may only read (and search). Everything
/// goes through the business layer as the person of the key.
/// </summary>
public static class RestApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void MapRestApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").AllowAnonymous().RequireRateLimiting("api").DisableAntiforgery();

        api.MapGet("/status", async (HttpContext http, DownloadQueue queue) =>
        {
            var status = await queue.StatusAsync(http.RequestAborted);
            return Results.Json(new { version = AppInfo.Version, status.Paused, status.PausedUntil, status.SpeedLimitKbps, status.LimitInForceKbps, status.Speed, status.Queued, status.Running }, Json);
        });

        api.MapGet("/queue", async (HttpContext http, AppDbContext db, DownloadManager manager) =>
            Results.Json(await DownloadService.QueueAsync(db, manager, Actor(http), null, http.RequestAborted), Json));

        api.MapGet("/history", async (HttpContext http, AppDbContext db, int? page, string? state, string? q) =>
        {
            DownloadStatus? status = state switch { "completed" => DownloadStatus.Completed, "failed" => DownloadStatus.Failed, _ => null };
            var (rows, total) = await DownloadService.HistoryAsync(db, Actor(http), q, status, null, page ?? 1, 50, http.RequestAborted);
            return Results.Json(new { total, rows }, Json);
        });

        api.MapGet("/downloads/{id:long}", async (long id, HttpContext http, AppDbContext db) =>
            await DownloadService.FindAsync(db, Actor(http), id, http.RequestAborted) is { } job ? Results.Json(View(job), Json) : Results.NotFound());

        api.MapPost("/downloads", async (ApiAddRequest body, HttpContext http, AppDbContext db, DownloadManager manager, DownloadFolders folders, IDataProtectionProvider protection) =>
        {
            var result = await DownloadService.AddAsync(db, manager, folders, protection, Actor(http), new AddDownload(body.Source)
            {
                Kind = Enum.TryParse<DownloadKind>(body.Kind, true, out var kind) ? kind : null,
                Name = body.Name,
                Category = body.Category,
                Priority = Enum.TryParse<DownloadPriority>(body.Priority, true, out var priority) ? priority : null,
                Password = body.Password,
                Paused = body.Paused,
            }, http.RequestAborted);
            return Answer(result, job => View(job));
        });

        api.MapPost("/downloads/{id:long}/{action}", async (long id, string action, HttpContext http, AppDbContext db, DownloadManager manager) =>
        {
            var actor = Actor(http);
            var ct = http.RequestAborted;
            Outcome<int> result = action switch
            {
                "pause" => await DownloadService.PauseAsync(db, manager, actor, [id], ct),
                "resume" => await DownloadService.ResumeAsync(db, manager, actor, [id], ct),
                "retry" => await DownloadService.RetryAsync(db, manager, actor, [id], ct),
                _ => Outcome<int>.Denied(),
            };
            return Answer(result, n => new { count = n });
        });

        api.MapDelete("/downloads/{id:long}", async (long id, bool? files, HttpContext http, AppDbContext db, DownloadManager manager, DownloadFolders folders) =>
            Answer(await DownloadService.DeleteAsync(db, manager, folders, Actor(http), [id], files == true, http.RequestAborted), n => new { count = n }));

        api.MapPost("/queue/pause", async (ApiPauseRequest? body, HttpContext http, AppDbContext db, DownloadManager manager) =>
            Answer(await DownloadService.PauseQueueAsync(db, manager, Actor(http), body?.Minutes, http.RequestAborted), ok => new { ok }));

        api.MapPost("/queue/resume", async (HttpContext http, AppDbContext db, DownloadManager manager) =>
            Answer(await DownloadService.ResumeQueueAsync(db, manager, Actor(http), http.RequestAborted), ok => new { ok }));

        api.MapPut("/queue/speed", async (ApiSpeedRequest body, HttpContext http, AppDbContext db, DownloadManager manager) =>
            Answer(await DownloadService.SetSpeedLimitAsync(db, manager, Actor(http), body.Kbps, http.RequestAborted), ok => new { ok }));

        api.MapGet("/search", async (string q, string? type, long? profile, HttpContext http, AppDbContext db, SearchContext search) =>
        {
            MediaType? mediaType = Enum.TryParse<MediaType>(type, true, out var t) ? t : null;
            var results = await SearchService.SearchAsync(db, search, Actor(http), new SearchQuery(q, mediaType), profile, null, false, http.RequestAborted);
            return Results.Json(new
            {
                indexers = results.Indexers,
                releases = results.Releases.Select(r => new
                {
                    id = r.Release.Id,
                    r.Release.Title,
                    r.Release.IndexerName,
                    kind = r.Release.DownloadKind,
                    r.Release.Size,
                    r.Release.PublishDate,
                    r.Release.Format,
                    r.Release.Language,
                    r.Release.Author,
                    r.Release.Year,
                    quality = r.Parsed.Quality,
                    r.Score,
                    r.Rejected,
                    reasons = r.Reasons,
                }),
            }, Json);
        });

        api.MapPost("/grab", async (ApiGrabRequest body, HttpContext http, AppDbContext db, DownloadManager manager, DownloadFolders folders, IDataProtectionProvider protection, SearchContext search) =>
        {
            long? category = null;
            if (!string.IsNullOrWhiteSpace(body.Category))
            {
                category = (await DownloadService.CategoriesAsync(db, http.RequestAborted)).FirstOrDefault(c => c.Name == body.Category.ToLowerInvariant())?.Id;
            }

            var result = await GrabService.GrabAsync(new GrabContext(db, manager, folders, protection, search), Actor(http), body.ReleaseId, category, body.LibraryItemId, null, http.RequestAborted);
            return Answer(result, job => View(job));
        });

        api.MapGet("/library", async (string? q, string? type, string? status, int? page, HttpContext http, AppDbContext db) =>
        {
            MediaType? mediaType = Enum.TryParse<MediaType>(type, true, out var t) ? t : null;
            LibraryStatus? libraryStatus = Enum.TryParse<LibraryStatus>(status, true, out var s) ? s : null;
            var list = await LibraryService.ListAsync(db, Actor(http), new LibraryCriteria(q, mediaType, libraryStatus, null, "title", false, page ?? 1, 100), http.RequestAborted);
            return Results.Json(list, Json);
        });

        api.MapPost("/library", async (ApiLibraryRequest body, HttpContext http, AppDbContext db) =>
        {
            var type = Enum.TryParse<MediaType>(body.MediaType, true, out var t) ? t : body.SubscriptionUrl is null ? MediaType.Book : MediaType.Video;
            var input = new LibraryInput(type, body.Title, body.Creator, body.Year, null, null, body.Isbn, body.Language, null, null, null, body.Monitored, body.QualityProfileId,
                body.CategoryId, null, body.SubscriptionUrl, 30, 0, null);
            var result = await LibraryService.SaveAsync(db, Actor(http), null, input, http.RequestAborted);
            return Answer(result, item => new { item.Id, item.Title, item.MediaType, item.Status });
        });

        api.MapGet("/categories", async (HttpContext http, AppDbContext db) => Results.Json(await DownloadService.CategoriesAsync(db, http.RequestAborted), Json));
    }

    private static Actor Actor(HttpContext http) => ApiAuth.Caller(http)!.Actor("api");

    private static object View(DownloadJob j) => new
    {
        j.Id,
        token = j.Token,
        j.Name,
        j.Kind,
        j.Status,
        j.Priority,
        category = j.Category?.Name,
        source = GrabService.Display(j.Source),
        j.TotalBytes,
        j.DownloadedBytes,
        j.MissingBytes,
        j.Error,
        j.StoragePath,
        j.ReleaseTitle,
        j.Quality,
        j.Score,
        j.CreateDate,
        j.CompletedDate,
    };

    private static IResult Answer<T>(Outcome<T> result, Func<T, object> view)
        => result.NotAllowed ? Results.NotFound() : result.Ok ? Results.Json(view(result.Value!), Json) : Results.BadRequest(new { error = result.Error, field = result.Field });
}
