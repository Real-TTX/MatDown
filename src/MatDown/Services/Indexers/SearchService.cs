using MatDown.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;

namespace MatDown.Services.Indexers;

/// <summary>What the search needs from the app: the sources (one per kind of indexer), the cache of the results (a grab names a release by its id) and the keys of the indexers.</summary>
public sealed class SearchContext(IEnumerable<ISearchSource> sources, IMemoryCache cache, IDataProtectionProvider protection)
{
    public IReadOnlyDictionary<IndexerKind, ISearchSource> Sources { get; } = sources.ToDictionary(s => s.Kind);

    public IMemoryCache Cache { get; } = cache;

    public IDataProtector Protector { get; } = protection.CreateProtector("MatDown.Indexers");
}

/// <summary>The manual and the automatic search over every enabled indexer. PLACEHOLDER: replaced by the real search.</summary>
public static class SearchService
{
    public static Task<SearchResults> SearchAsync(AppDbContext db, SearchContext context, Actor actor, SearchQuery query, long? profileId = null,
        IReadOnlyCollection<long>? indexerIds = null, bool automatic = false, CancellationToken ct = default)
        => Task.FromResult(new SearchResults([], [], profileId));

    /// <summary>A release of a search of the last hours, by its id; null when it is gone from the cache.</summary>
    public static ReleaseInfo? Find(SearchContext context, Guid id) => context.Cache.TryGetValue(CacheKey(id), out ReleaseInfo? release) ? release : null;

    public static Task<IndexerTest> TestAsync(SearchContext context, Indexer indexer, string? apiKey, CancellationToken ct = default)
        => Task.FromResult(new IndexerTest(false, "Not implemented yet."));

    public static string CacheKey(Guid id) => "release:" + id.ToString("N");
}
