using System.ComponentModel;
using MatDown.Data;
using MatDown.Services.Downloads;
using MatDown.Services.Indexers;
using MatDown.Services.Library;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MatDown.Services.Mcp;

/// <summary>The indexers and the library: search releases, grab one, the library with its wanted items and subscriptions.</summary>
[McpServerToolType]
public static class SearchTools
{
    [McpServerTool(Name = "search_releases", ReadOnly = true), Description("Searches every enabled indexer at once (Newznab, Anna's Archive, archive.org, YouTube). Each release has an id for grab_release, its score by the quality profile and the reasons, and whether the profile refuses it. Best first.")]
    public static async Task<object> Search(AppDbContext db, SearchContext search, IHttpContextAccessor http,
        [Description("What to search for.")] string query,
        [Description("movie, series, book, audiobook, music, video, software, comic, magazine; empty = anything.")] string? media_type = null,
        [Description("At most this many releases (default 25).")] int? limit = null, CancellationToken ct = default)
    {
        MediaType? type = Enum.TryParse<MediaType>(media_type, true, out var t) ? t : null;
        var results = await SearchService.SearchAsync(db, search, McpSetup.ActorOf(http), new SearchQuery(query, type), null, null, false, ct);
        return new
        {
            indexers = results.Indexers.Select(i => new { i.Name, i.Count, i.Error }),
            releases = results.Releases.Take(Math.Clamp(limit ?? 25, 1, 100)).Select(r => new
            {
                id = r.Release.Id,
                title = r.Release.Title,
                indexer = r.Release.IndexerName,
                kind = r.Release.DownloadKind,
                size = r.Release.Size > 0 ? Ui.Bytes(r.Release.Size) : null,
                published = r.Release.PublishDate,
                quality = r.Parsed.Quality,
                format = r.Release.Format,
                language = r.Release.Language,
                author = r.Release.Author,
                score = r.Score,
                refused = r.Rejected,
                reasons = r.Reasons.Select(x => $"{x.Text} {(x.Points > 0 ? "+" : "")}{x.Points}{(x.Rejects ? " (refused)" : "")}"),
            }),
        };
    }

    [McpServerTool(Name = "grab_release"), Description("Downloads a release of search_releases by its id (valid for six hours after the search) into a category (empty = by its media type).")]
    public static async Task<object> Grab(AppDbContext db, DownloadManager manager, DownloadFolders folders, IDataProtectionProvider protection, SearchContext search, IHttpContextAccessor http,
        [Description("The id of the release.")] Guid id,
        [Description("The category by name; empty = automatic.")] string? category = null,
        [Description("The library item it is for, if any.")] long? library_item_id = null, CancellationToken ct = default)
    {
        long? categoryId = null;
        if (!string.IsNullOrWhiteSpace(category))
        {
            categoryId = (await DownloadService.CategoriesAsync(db, ct)).FirstOrDefault(c => c.Name == category.Trim().ToLowerInvariant())?.Id
                ?? throw new McpException($"Category '{category}' not found.");
        }

        var result = await GrabService.GrabAsync(new GrabContext(db, manager, folders, protection, search), McpSetup.ActorOf(http), id, categoryId, library_item_id, null, ct);
        return result.Ok ? new { result.Value!.Id, result.Value.Name, kind = result.Value.Kind } : throw new McpException(result.Error ?? "Not allowed.");
    }

    [McpServerTool(Name = "list_library", ReadOnly = true), Description("The library: books, movies, series, music, videos and subscriptions with their state (wanted, downloading, available, ignored) and files.")]
    public static async Task<object> ListLibrary(AppDbContext db, IHttpContextAccessor http,
        [Description("Only titles, creators, series or ISBNs containing this text.")] string? search = null,
        [Description("wanted, downloading, available or ignored; empty = all.")] string? status = null,
        [Description("A media type; empty = all.")] string? media_type = null,
        [Description("Page (100 per page, default 1).")] int? page = null, CancellationToken ct = default)
    {
        MediaType? type = Enum.TryParse<MediaType>(media_type, true, out var t) ? t : null;
        LibraryStatus? state = Enum.TryParse<LibraryStatus>(status, true, out var s) ? s : null;
        var list = await LibraryService.ListAsync(db, McpSetup.ActorOf(http), new LibraryCriteria(search, type, state, null, "title", false, page ?? 1, 100), ct);
        return new
        {
            total = list.Matching,
            items = list.Items.Select(i => new { i.Id, i.Title, i.Creator, i.Year, mediaType = i.MediaType, status = i.Status, i.Monitored, subscription = i.Subscription, files = i.Files, size = Ui.Bytes(i.Bytes) }),
        };
    }

    [McpServerTool(Name = "add_library_item"), Description("Adds something wanted to the library (it is searched by itself while monitored), or a subscription when subscription_url is a channel or playlist (its new videos are downloaded).")]
    public static async Task<object> AddLibraryItem(AppDbContext db, IHttpContextAccessor http,
        [Description("The title (for a subscription it may be empty).")] string? title = null,
        [Description("movie, series, book, audiobook, music, video, software, comic, magazine.")] string? media_type = null,
        [Description("The author, artist, director or channel.")] string? creator = null,
        [Description("The year.")] int? year = null,
        [Description("The ISBN of a book.")] string? isbn = null,
        [Description("The language (de, en …).")] string? language = null,
        [Description("A channel or playlist address for a subscription.")] string? subscription_url = null, CancellationToken ct = default)
    {
        var type = Enum.TryParse<MediaType>(media_type, true, out var t) ? t : subscription_url is null ? MediaType.Book : MediaType.Video;
        var input = new LibraryInput(type, title ?? string.Empty, creator, year, null, null, isbn, language, null, null, null, true, null, null, null, subscription_url, 30, 0, null);
        var result = await LibraryService.SaveAsync(db, McpSetup.ActorOf(http), null, input, ct);
        return result.Ok ? new { result.Value!.Id, result.Value.Title, status = result.Value.Status } : throw new McpException(result.Error ?? "Not allowed.");
    }

    [McpServerTool(Name = "search_library_item"), Description("Runs the automatic search for one library item now and grabs the best release that fits its profile; for a subscription it checks for new videos.")]
    public static async Task<object> SearchLibraryItem(AppDbContext db, IServiceProvider services, IHttpContextAccessor http, [Description("The id of the library item.")] long id, CancellationToken ct = default)
    {
        var actor = McpSetup.ActorOf(http);
        var isSubscription = await db.LibraryItems.AnyAsync(i => i.Id == id && i.SubscriptionUrl != null, ct);
        if (isSubscription)
        {
            var checkedItem = await SubscriptionMonitor.CheckAsync(services, actor, id, ct);
            return checkedItem.Ok ? new { added = checkedItem.Value } : throw new McpException(checkedItem.Error ?? "Not found.");
        }

        var result = await AutomaticSearch.SearchItemAsync(services, actor, id, ct);
        if (result.NotAllowed)
        {
            throw new McpException("Not found.");
        }

        return result.Value is { } job ? new { grabbed = true, job.Id, job.Name } : new { grabbed = false, reason = result.Error ?? "Nothing that fits the profile was found." };
    }

    [McpServerTool(Name = "list_indexers", ReadOnly = true), Description("The indexers searched: name, kind, enabled, in the manual and the automatic search, priority, the last problem.")]
    public static async Task<object> ListIndexers(AppDbContext db, CancellationToken ct = default)
        => await db.Indexers.AsNoTracking().OrderBy(i => i.Priority).Select(i => new { i.Name, kind = i.Kind, i.IsEnabled, i.EnableSearch, i.EnableAutomatic, i.Priority, i.LastProblem }).ToListAsync(ct);
}
