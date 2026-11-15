using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Indexers;
using MatDown.Services.Ranking;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace MatDown.Tests;

/// <summary>The search over all indexers: order, one release once, a failing indexer named, the cache of the grab, the keys of the indexers.</summary>
public sealed partial class SearchServiceTests
{
    private static RankedRelease Ranked(string title, int score, bool rejected = false, int priority = 25, long size = 1000, DateTime? date = null, string indexer = "A")
        => new(new ReleaseInfo { Title = title, Size = size, IndexerPriority = priority, PublishDate = date, IndexerName = indexer }, new ParsedRelease { Title = title }, score, rejected, []);

    [Fact]
    public void Wanted_first_then_score_then_priority_then_newest()
    {
        var old = new DateTime(2020, 1, 1);
        var recent = new DateTime(2024, 1, 1);
        var ordered = SearchService.Order(
        [
            Ranked("refused", 500, rejected: true),
            Ranked("low", 10),
            Ranked("high but later indexer", 90, priority: 40),
            Ranked("high", 90, priority: 10, date: old),
            Ranked("high and newer", 90, priority: 10, date: recent),
        ]);
        Assert.Equal(["high and newer", "high", "high but later indexer", "low", "refused"], ordered.Select(r => r.Release.Title));
    }

    [Fact]
    public void The_same_release_of_several_indexers_is_kept_once_from_the_best()
    {
        var kept = SearchService.Dedupe(
        [
            Ranked("Film.2020.1080p-G", 85, priority: 30, indexer: "Slow"),
            Ranked("film.2020.1080p-g", 85, priority: 5, indexer: "Fast"),
            Ranked("Film.2020.1080p-G", 85, size: 2000, indexer: "Other size"),
        ]);
        Assert.Equal(2, kept.Count);
        Assert.Contains(kept, r => r.Release.IndexerName == "Fast");
        Assert.Contains(kept, r => r.Release.IndexerName == "Other size");
    }

    [Fact]
    public void Releases_are_parsed_and_ranked_with_the_profile()
    {
        var profile = new QualityProfile { Name = "Movies", MediaType = MediaType.Movie, Qualities = "1080p,720p" };
        var ranked = SearchService.Rank([new ReleaseInfo { Title = "Film.2020.720p.WEB.x264-G" }, new ReleaseInfo { Title = "Film.2020.2160p.WEB.x264-G" }], MediaType.Movie, profile, []);
        Assert.Equal(85, ranked[0].Score);
        Assert.True(ranked[1].Rejected);
        Assert.Equal("Film", ranked[0].Parsed.Title);
    }

    [Fact]
    public void Keys_of_indexers_are_protected_and_come_back()
    {
        var context = Context([]);
        var stored = context.Protect(" secret ");
        Assert.NotEqual("secret", stored);
        Assert.Equal("secret", context.Unprotect(stored));
        Assert.Null(context.Protect("  "));
        Assert.Null(context.Unprotect("not protected"));
    }

    [Fact]
    public async Task A_test_of_an_indexer_without_a_source_or_that_throws_is_worded()
    {
        var context = Context([new FakeSource(IndexerKind.Newznab, (_, _) => throw new InvalidOperationException("boom"))]);
        var missing = await SearchService.TestAsync(context, new Indexer { Name = "X", Kind = IndexerKind.YouTube }, null);
        Assert.False(missing.Ok);
        var broken = await SearchService.TestAsync(context, new Indexer { Name = "N", Kind = IndexerKind.Newznab }, null);
        Assert.False(broken.Ok);
        Assert.Equal(Text.T("Search.Error.Unexpected", "N", nameof(InvalidOperationException)), broken.Message);
    }

    [DbFact]
    public async Task All_indexers_are_asked_a_failing_one_is_named_and_the_results_are_cached()
    {
        await using var t = await TestDatabase.CreateAsync();
        var user = await t.AddUserAsync("Ada");
        var context = Context(
        [
            new FakeSource(IndexerKind.Newznab, (indexer, key) =>
            {
                Assert.Equal("the-key", key); // the stored key arrives in clear
                return
                [
                    new ReleaseInfo { Title = "Film.2020.1080p.WEB.x264-G", Size = 4000, IndexerId = indexer.Id, IndexerName = indexer.Name, IndexerPriority = indexer.Priority },
                    new ReleaseInfo { Title = "Film.2020.720p.WEB.x264-G", Size = 2000, IndexerId = indexer.Id, IndexerName = indexer.Name, IndexerPriority = indexer.Priority },
                ];
            }),
            new FakeSource(IndexerKind.InternetArchive, (indexer, _) => throw new IndexerException("down for maintenance")),
        ]);

        var geek = new Indexer { Name = "Geek", Kind = IndexerKind.Newznab, Url = "https://x", ApiKeyProtected = context.Protect("the-key"), Priority = 5 };
        var archive = new Indexer { Name = "Archive", Kind = IndexerKind.InternetArchive };
        var off = new Indexer { Name = "Off", Kind = IndexerKind.Newznab, IsEnabled = false };
        var automaticOnly = new Indexer { Name = "Auto", Kind = IndexerKind.Newznab, EnableSearch = false };
        t.Db.Indexers.AddRange(geek, archive, off, automaticOnly);
        t.Db.QualityProfiles.Add(new QualityProfile { Name = "Movies", MediaType = MediaType.Movie, Qualities = "1080p,720p", IsDefault = true });
        await t.Db.SaveChangesAsync();

        var results = await SearchService.SearchAsync(t.Db, context, Actor.Person(user.Id, false) with { CanWrite = false }, new SearchQuery("film", MediaType.Movie));
        Assert.Equal(2, results.Indexers.Count);
        Assert.Equal(2, results.Indexers.Single(i => i.Name == "Geek").Count);
        Assert.Equal("down for maintenance", results.Indexers.Single(i => i.Name == "Archive").Error);
        Assert.Equal(["Film.2020.1080p.WEB.x264-G", "Film.2020.720p.WEB.x264-G"], results.Releases.Select(r => r.Release.Title));
        Assert.Equal(85, results.Releases[1].Score);
        Assert.NotNull(results.ProfileId);
        Assert.Same(results.Releases[0].Release, SearchService.Find(context, results.Releases[0].Release.Id));

        var stored = await t.Db.Indexers.AsNoTracking().OrderBy(i => i.Id).ToListAsync();
        Assert.NotNull(stored.Single(i => i.Name == "Geek").LastCheckDate);
        Assert.Null(stored.Single(i => i.Name == "Geek").LastProblem);
        Assert.Equal("down for maintenance", stored.Single(i => i.Name == "Archive").LastProblem);
        Assert.Null(stored.Single(i => i.Name == "Off").LastCheckDate);

        // the automatic search asks the indexers of the automatic search
        var automatic = await SearchService.SearchAsync(t.Db, context, Actor.System("library"), new SearchQuery("film"), automatic: true, indexerIds: [automaticOnly.Id]);
        Assert.Equal(["Auto"], automatic.Indexers.Select(i => i.Name));
        Assert.Null(automatic.ProfileId); // no media type: no profile
    }

    [Fact]
    public void Every_key_of_the_search_and_the_ranking_is_in_the_catalog()
    {
        var root = PlatformTests.Root();
        var folders = new[] { Path.Combine(root, "src", "MatDown", "Services", "Indexers"), Path.Combine(root, "src", "MatDown", "Services", "Ranking") };
        var used = folders.SelectMany(f => Directory.EnumerateFiles(f, "*.cs"))
            .SelectMany(f => KeyRegex().Matches(File.ReadAllText(f)).Select(m => m.Groups["key"].Value))
            .Distinct().ToList();
        Assert.NotEmpty(used);
        Assert.DoesNotContain(used, k => !TextCatalog.Entries.ContainsKey(k));
    }

    [GeneratedRegex(@"Text\.T\(""(?<key>[A-Za-z0-9.]+)""")]
    private static partial Regex KeyRegex();

    private static SearchContext Context(IEnumerable<ISearchSource> sources)
        => new(sources, new MemoryCache(new MemoryCacheOptions()), new EphemeralDataProtectionProvider());

    private sealed class FakeSource(IndexerKind kind, Func<Indexer, string?, IReadOnlyList<ReleaseInfo>> search) : ISearchSource
    {
        public IndexerKind Kind => kind;

        public Task<IReadOnlyList<ReleaseInfo>> SearchAsync(Indexer indexer, string? apiKey, SearchQuery query, CancellationToken ct) => Task.FromResult(search(indexer, apiKey));

        public Task<IndexerTest> TestAsync(Indexer indexer, string? apiKey, CancellationToken ct)
        {
            search(indexer, apiKey);
            return Task.FromResult(new IndexerTest(true, "ok"));
        }
    }
}
