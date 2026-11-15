using System.Diagnostics;
using System.Security.Cryptography;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Ranking;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace MatDown.Services.Indexers;

/// <summary>What the search needs from the app: the sources (one per kind of indexer), the cache of the results (a grab names a release by its id) and the keys of the indexers.</summary>
public sealed class SearchContext(IEnumerable<ISearchSource> sources, IMemoryCache cache, IDataProtectionProvider protection)
{
    /// <summary>The purpose the API keys of the indexers are protected with (the admin page protects, the search unprotects).</summary>
    public const string Purpose = "MatDown.Indexers";

    public IReadOnlyDictionary<IndexerKind, ISearchSource> Sources { get; } = sources.ToDictionary(s => s.Kind);

    public IMemoryCache Cache { get; } = cache;

    public IDataProtector Protector { get; } = protection.CreateProtector(Purpose);

    /// <summary>A key as it is stored (encrypted); null for an empty key.</summary>
    public string? Protect(string? key) => string.IsNullOrWhiteSpace(key) ? null : Protector.Protect(key.Trim());

    /// <summary>The stored key in clear; null when there is none or it cannot be read any more (other keys of the volume).</summary>
    public string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        try
        {
            return Protector.Unprotect(stored);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>
/// The manual and the automatic search over every enabled indexer (business layer, static). All indexers are asked at the same time, each at most
/// <see cref="Timeout"/>; one that fails is named with its reason and the others still answer. Every release is parsed and ranked by the quality profile (the one
/// asked for, else the default of the media type), cached for <see cref="CacheTime"/> (a grab names it by its id), the same release of several indexers is kept
/// once (the best indexer), and the list is ordered: wanted first, then score, then the priority of the indexer, then the newest.
/// </summary>
public static class SearchService
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan CacheTime = TimeSpan.FromHours(6);

    public static async Task<SearchResults> SearchAsync(AppDbContext db, SearchContext context, Actor actor, SearchQuery query, long? profileId = null,
        IReadOnlyCollection<long>? indexerIds = null, bool automatic = false, CancellationToken ct = default)
    {
        // a person (any role) or MatDown itself may search; a search changes nothing, so a read-only key may too
        if (actor.UserId is null && !actor.IsAdmin)
        {
            return new SearchResults([], [], profileId);
        }

        var indexers = await db.Indexers.AsNoTracking()
            .Where(i => i.IsEnabled && (automatic ? i.EnableAutomatic : i.EnableSearch))
            .OrderBy(i => i.Priority).ThenBy(i => i.Name)
            .ToListAsync(ct);
        if (indexerIds is { Count: > 0 })
        {
            indexers = indexers.Where(i => indexerIds.Contains(i.Id)).ToList();
        }

        // an indexer that cannot have the media type is not asked (no video for an e-book, no book of Anna's Archive for a movie)
        indexers = indexers.Where(i => Fits(i.Kind, query.MediaType)).ToList();

        var domain = await db.SystemSettings.AsNoTracking().Where(s => s.Id == 1).Select(s => s.AnnasArchiveDomain).FirstOrDefaultAsync(ct);
        var runs = await Task.WhenAll(indexers.Select(i => RunAsync(context, WithDomain(i, domain), query, ct)));

        var now = DateTime.UtcNow;
        foreach (var (outcome, _) in runs)
        {
            var problem = outcome.Error is { } error ? error.Length > 500 ? error[..500] : error : null;
            await db.Indexers.Where(i => i.Id == outcome.IndexerId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.LastCheckDate, now).SetProperty(i => i.LastProblem, problem), ct);
        }

        var profile = await ProfileAsync(db, profileId, query.MediaType, ct);
        var formats = FormatsOf(profile);
        var ranked = Rank(runs.SelectMany(r => r.Releases), query.MediaType, profile, formats);
        foreach (var release in ranked)
        {
            Remember(context, release.Release);
        }

        return new SearchResults(Order(Dedupe(ranked)), runs.Select(r => r.Outcome).ToList(), profile?.Id);
    }

    /// <summary>A release of a search of the last hours, by its id; null when it is gone from the cache.</summary>
    public static ReleaseInfo? Find(SearchContext context, Guid id) => context.Cache.TryGetValue(CacheKey(id), out ReleaseInfo? release) ? release : null;

    /// <summary>Keeps a release for a later grab.</summary>
    public static void Remember(SearchContext context, ReleaseInfo release) => context.Cache.Set(CacheKey(release.Id), release, CacheTime);

    /// <summary>
    /// Tests an indexer (also one not saved yet: the page passes the form's values and the key in clear). <paramref name="annasArchiveDomain"/> is the domain of the
    /// settings for an Anna's Archive indexer without an address.
    /// </summary>
    public static async Task<IndexerTest> TestAsync(SearchContext context, Indexer indexer, string? apiKey, CancellationToken ct = default, string? annasArchiveDomain = null)
    {
        if (!context.Sources.TryGetValue(indexer.Kind, out var source))
        {
            return new IndexerTest(false, Text.T("Search.Error.NoSource", indexer.Kind));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            return await source.TestAsync(WithDomain(indexer, annasArchiveDomain), apiKey, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new IndexerTest(false, Text.T("Search.Error.Timeout", indexer.Name));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new IndexerTest(false, Text.T("Search.Error.Unexpected", indexer.Name, ex.GetType().Name));
        }
    }

    public static string CacheKey(Guid id) => "release:" + id.ToString("N");

    /// <summary>
    /// Can an indexer of this kind have the media type? YouTube (yt-dlp) has videos, music and audiobooks; Anna's Archive has books, comics and magazines; Newznab
    /// and the Internet Archive have everything. Without a media type every indexer is asked.
    /// </summary>
    public static bool Fits(IndexerKind kind, MediaType? type) => type is null or MediaType.Other || kind switch
    {
        IndexerKind.YouTube => type is MediaType.Video or MediaType.Music or MediaType.Audiobook,
        IndexerKind.AnnasArchive => type is MediaType.Book or MediaType.Comic or MediaType.Magazine,
        _ => true,
    };

    /// <summary>The profile of a search: the one asked for, else the default of the media type (marked default, else the first); none without a media type.</summary>
    public static async Task<QualityProfile?> ProfileAsync(AppDbContext db, long? profileId, MediaType? type, CancellationToken ct = default)
    {
        var profiles = db.QualityProfiles.AsNoTracking().Include(p => p.Formats).ThenInclude(f => f.CustomFormat);
        if (profileId is { } id)
        {
            return await profiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        }

        return type is { } t
            ? await profiles.Where(p => p.MediaType == t).OrderByDescending(p => p.IsDefault).ThenBy(p => p.Id).FirstOrDefaultAsync(ct)
            : null;
    }

    /// <summary>The custom formats of a profile with their points (deleted formats left out).</summary>
    public static IReadOnlyList<(CustomFormat Format, int Score)> FormatsOf(QualityProfile? profile)
        => profile?.Formats.Where(f => f.CustomFormat is { UpdateState: not SoftEntity.Deleted }).Select(f => (f.CustomFormat!, f.Score)).ToList() ?? [];

    /// <summary>Parses and ranks releases (no order yet).</summary>
    public static IReadOnlyList<RankedRelease> Rank(IEnumerable<ReleaseInfo> releases, MediaType? type, QualityProfile? profile, IReadOnlyList<(CustomFormat Format, int Score)> formats)
        => releases.Select(r =>
        {
            var parsed = ReleaseParser.Parse(r.Title, type ?? profile?.MediaType, r.Format);
            var (score, rejected, reasons) = ReleaseRanker.Rank(r, parsed, profile, formats);
            return new RankedRelease(r, parsed, score, rejected, reasons);
        }).ToList();

    /// <summary>Wanted first, then the score, then the priority of the indexer (smaller first), then the newest.</summary>
    public static IReadOnlyList<RankedRelease> Order(IEnumerable<RankedRelease> releases)
        => releases.OrderBy(r => r.Rejected)
            .ThenByDescending(r => r.Score)
            .ThenBy(r => r.Release.IndexerPriority)
            .ThenByDescending(r => r.Release.PublishDate ?? DateTime.MinValue)
            .ThenBy(r => r.Release.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The same release (title and size) of several indexers once: the best of them (<see cref="Order"/>).</summary>
    public static IReadOnlyList<RankedRelease> Dedupe(IEnumerable<RankedRelease> releases)
        => releases.GroupBy(r => (Title: r.Release.Title.Trim().ToLowerInvariant(), r.Release.Size, r.Release.DownloadKind))
            .Select(g => Order(g)[0])
            .ToList();

    private static async Task<(IndexerOutcome Outcome, IReadOnlyList<ReleaseInfo> Releases)> RunAsync(SearchContext context, Indexer indexer, SearchQuery query, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        IndexerOutcome Outcome(int count, string? error) => new(indexer.Id, indexer.Name, indexer.Kind, count, watch.Elapsed, error);
        if (!context.Sources.TryGetValue(indexer.Kind, out var source))
        {
            return (Outcome(0, Text.T("Search.Error.NoSource", indexer.Kind)), []);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            var releases = await source.SearchAsync(indexer, context.Unprotect(indexer.ApiKeyProtected), query, timeout.Token);
            return (Outcome(releases.Count, null), releases);
        }
        catch (IndexerException ex)
        {
            return (Outcome(0, ex.Message), []);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (Outcome(0, Text.T("Search.Error.Timeout", indexer.Name)), []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (Outcome(0, Text.T("Search.Error.Unexpected", indexer.Name, ex.GetType().Name)), []);
        }
    }

    /// <summary>An Anna's Archive indexer without an address searches at the domain of the settings (a copy: the indexer itself stays as it is).</summary>
    private static Indexer WithDomain(Indexer indexer, string? domain)
    {
        if (indexer.Kind != IndexerKind.AnnasArchive || !string.IsNullOrWhiteSpace(indexer.Url) || string.IsNullOrWhiteSpace(domain))
        {
            return indexer;
        }

        return new Indexer
        {
            Id = indexer.Id,
            Name = indexer.Name,
            Kind = indexer.Kind,
            Url = "https://" + domain.Trim().TrimEnd('/'),
            ApiPath = indexer.ApiPath,
            ApiKeyProtected = indexer.ApiKeyProtected,
            Categories = indexer.Categories,
            Priority = indexer.Priority,
            IsEnabled = indexer.IsEnabled,
            EnableSearch = indexer.EnableSearch,
            EnableAutomatic = indexer.EnableAutomatic,
            Capabilities = indexer.Capabilities,
        };
    }
}
