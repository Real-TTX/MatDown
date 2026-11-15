using MatDown.Data;
using MatDown.Services.Downloads;
using MatDown.Services.Indexers;
using MatDown.Services.Ranking;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Library;

/// <summary>
/// The automatic search of the library (like the arrs): every <see cref="SystemSetting.AutomaticSearchHours"/> the monitored wanted items are searched in the indexers
/// that take part in the automatic search, ranked by the profile of the item, and the best release that the profile does not refuse (and that reaches
/// <see cref="SystemSetting.AutomaticMinScore"/>) is grabbed. An item is searched at most once per interval; a few items at a time, so the indexers are not flooded.
/// </summary>
public sealed class AutomaticSearch(IServiceScopeFactory scopes, ILogger<AutomaticSearch> logger) : BackgroundService
{
    /// <summary>At most this many items per round (the next round takes the next ones).</summary>
    public const int ItemsPerRound = 10;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "The automatic search failed; it tries again later.");
                }

                await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // the app stops
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var settings = await DownloadService.SettingsAsync(db, ct);
        if (settings.AutomaticSearchHours <= 0)
        {
            return 0;
        }

        var due = DateTime.UtcNow.AddHours(-settings.AutomaticSearchHours);
        var items = await db.LibraryItems
            .Where(i => i.Monitored && i.Status == LibraryStatus.Wanted && i.SubscriptionUrl == null && (i.LastSearchDate == null || i.LastSearchDate < due))
            .OrderBy(i => i.LastSearchDate ?? DateTime.MinValue)
            .Take(ItemsPerRound)
            .ToListAsync(ct);
        var grabbed = 0;
        foreach (var item in items)
        {
            if (await SearchItemAsync(services, Actor.System("library"), item.Id, ct) is { Ok: true, Value: not null })
            {
                grabbed++;
            }
        }

        if (items.Count > 0)
        {
            logger.LogInformation("Automatic search: {Items} wanted items searched, {Grabbed} grabbed.", items.Count, grabbed);
        }

        return grabbed;
    }

    /// <summary>
    /// Searches one item now and grabs the best release; answers the download, null when nothing fitted (the item stays wanted), or denied. Used by the round and by
    /// "Search now" of the library.
    /// </summary>
    public static async Task<Outcome<DownloadJob?>> SearchItemAsync(IServiceProvider services, Actor actor, long itemId, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var item = await db.LibraryItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null || !actor.CanWrite)
        {
            return Outcome<DownloadJob?>.Denied();
        }

        var settings = await DownloadService.SettingsAsync(db, ct);
        var search = services.GetRequiredService<SearchContext>();
        var query = new SearchQuery(LibraryService.QueryOf(item), item.MediaType, Title: item.Title, Author: item.Creator, Year: item.Year, Isbn: item.Isbn, Language: item.Language);
        var results = await SearchService.SearchAsync(db, search, actor, query, item.QualityProfileId, null, automatic: actor.Source == "library", ct);
        item.LastSearchDate = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        // grabbed by itself only what the profile knows: with wanted qualities a release of an unknown quality (a video for a book) is never taken
        var profile = await SearchService.ProfileAsync(db, item.QualityProfileId, item.MediaType, ct);
        var qualities = QualityCatalog.Split(profile?.Qualities);
        var best = results.Releases.FirstOrDefault(r => !r.Rejected && r.Score >= settings.AutomaticMinScore
            && (qualities.Count == 0 || (r.Parsed.Quality is { } q && qualities.Contains(q, StringComparer.OrdinalIgnoreCase))));
        if (best is null)
        {
            return Outcome<DownloadJob?>.Success(null);
        }

        var context = new GrabContext(db, services.GetRequiredService<DownloadManager>(), services.GetRequiredService<DownloadFolders>(),
            services.GetRequiredService<IDataProtectionProvider>(), search);
        var grabbed = await GrabService.GrabRankedAsync(context, actor, best, item.CategoryId, item.Id, item.MediaType, ct);
        return grabbed.Ok ? Outcome<DownloadJob?>.Success(grabbed.Value) : Outcome<DownloadJob?>.Fail(grabbed.Error ?? string.Empty);
    }
}
