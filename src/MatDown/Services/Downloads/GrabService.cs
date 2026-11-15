using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using MatDown.Services.Indexers;
using MatDown.Services.Ranking;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Downloads;

/// <summary>The services a grab needs (scoped: it brings the database).</summary>
public sealed record GrabContext(AppDbContext Db, DownloadManager Manager, DownloadFolders Folders, IDataProtectionProvider Protection, SearchContext Search);

/// <summary>
/// A release of a search becomes a download ("grab", like Prowlarr and the arrs): the release is taken from the cache of the search by its id, its kind decides the
/// downloader, its category is the one asked for, else the category of its media type, else the default; the parsed quality and the score go along, and a library
/// item it is for goes to Downloading.
/// </summary>
public static class GrabService
{
    public static async Task<Outcome<DownloadJob>> GrabAsync(GrabContext context, Actor actor, Guid releaseId, long? categoryId = null, long? libraryItemId = null,
        MediaType? mediaType = null, CancellationToken ct = default)
    {
        if (!actor.CanWrite)
        {
            return Outcome<DownloadJob>.Denied();
        }

        if (SearchService.Find(context.Search, releaseId) is not { } release)
        {
            return Outcome<DownloadJob>.Fail(Text.T("Search.Grab.Gone"));
        }

        var parsed = ReleaseParser.Parse(release.Title, mediaType, release.Format);
        var type = mediaType ?? parsed.GuessedType;
        var db = context.Db;
        if (categoryId is null && libraryItemId is { } itemId)
        {
            categoryId = await db.LibraryItems.Where(i => i.Id == itemId).Select(i => i.CategoryId).FirstOrDefaultAsync(ct);
        }

        if (categoryId is null && type is { } t)
        {
            categoryId = await db.Categories.Where(c => c.MediaType == t).OrderBy(c => c.SortOrder).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct);
        }

        var result = await DownloadService.AddAsync(db, context.Manager, context.Folders, context.Protection, actor, new AddDownload(release.Source)
        {
            Kind = release.DownloadKind,
            Name = release.Title,
            CategoryId = categoryId,
            SourceDetail = release.SourceDetail,
            LibraryItemId = libraryItemId,
            IndexerId = release.IndexerId > 0 ? release.IndexerId : null,
            ReleaseTitle = release.Title,
            Quality = parsed.Quality,
        }, ct);
        if (!result.Ok)
        {
            return result;
        }

        var job = result.Value!;
        if (libraryItemId is { } id)
        {
            await db.LibraryItems.Where(i => i.Id == id && i.Status != LibraryStatus.Available)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, LibraryStatus.Downloading), ct);
        }

        ActivityLog.Add(db, actor.UserId, "grab", release.Title, $"{release.IndexerName} · {actor.Source}", job.Id);
        await db.SaveChangesAsync(ct);
        return result;
    }

    /// <summary>Grabs with the score of the ranking (the search page knows it).</summary>
    public static async Task<Outcome<DownloadJob>> GrabRankedAsync(GrabContext context, Actor actor, RankedRelease ranked, long? categoryId = null, long? libraryItemId = null,
        MediaType? mediaType = null, CancellationToken ct = default)
    {
        var result = await GrabAsync(context, actor, ranked.Release.Id, categoryId, libraryItemId, mediaType, ct);
        if (result.Ok)
        {
            await context.Db.DownloadJobs.Where(j => j.Id == result.Value!.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Score, ranked.Score), ct);
        }

        return result;
    }

    /// <summary>A source for people: the address of an indexer without its key (the NZB link of Newznab carries it).</summary>
    public static string Display(string source)
        => source.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? NewznabSource.StripKey(source) : source;
}
