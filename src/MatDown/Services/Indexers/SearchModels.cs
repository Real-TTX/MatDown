using MatDown.Data;
using MatDown.Services.Ranking;

namespace MatDown.Services.Indexers;

/// <summary>
/// A search: free text, optionally narrowed by what is looked for. <see cref="Categories"/> are Newznab categories (comma separated); when empty, the categories of the
/// media type (<see cref="IndexerCategories.ForMediaType"/>) or of the indexer are used. Book fields help Anna's Archive and Newznab <c>t=book</c>.
/// </summary>
public sealed record SearchQuery(
    string Text,
    MediaType? MediaType = null,
    string? Categories = null,
    int Limit = 100,
    string? Title = null,
    string? Author = null,
    int? Year = null,
    string? Isbn = null,
    string? Language = null);

/// <summary>
/// A release an indexer found. <see cref="Source"/> is what a download needs: the address of the NZB (Newznab), the MD5 (Anna's Archive), the identifier
/// (Internet Archive) or the address of the video (yt-dlp); <see cref="DownloadKind"/> says which downloader takes it. <see cref="Id"/> is the key of the cached
/// result: a grab names it.
/// </summary>
public sealed record ReleaseInfo
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public long IndexerId { get; init; }

    public string IndexerName { get; init; } = string.Empty;

    public IndexerKind IndexerKind { get; init; }

    /// <summary>1 (first) to 50: breaks ties between equal scores.</summary>
    public int IndexerPriority { get; init; } = 25;

    public DownloadKind DownloadKind { get; init; }

    public string Title { get; init; } = string.Empty;

    /// <summary>Bytes (0 = unknown).</summary>
    public long Size { get; init; }

    public DateTime? PublishDate { get; init; }

    public string Source { get; init; } = string.Empty;

    /// <summary>JSON for the downloader (e.g. the chosen files of an item); null = none.</summary>
    public string? SourceDetail { get; init; }

    /// <summary>A page about the release for people (the details page of the indexer, the item, the video).</summary>
    public string? InfoUrl { get; init; }

    public int? Grabs { get; init; }

    /// <summary>The Newznab categories of the release (comma separated).</summary>
    public string? Categories { get; init; }

    public string? Author { get; init; }

    public int? Year { get; init; }

    /// <summary>ISO 639-1 when the indexer says it (Anna's Archive does).</summary>
    public string? Language { get; init; }

    /// <summary>The file type when the indexer says it (epub, pdf, mp4 …).</summary>
    public string? Format { get; init; }

    public string? CoverUrl { get; init; }

    public string? Publisher { get; init; }

    /// <summary>The length of a video in seconds.</summary>
    public int? Duration { get; init; }
}

/// <summary>How one indexer did in a search: how many releases, how long it took, and why it failed.</summary>
public sealed record IndexerOutcome(long IndexerId, string Name, IndexerKind Kind, int Count, TimeSpan Took, string? Error);

/// <summary>A release with its rank: the parsed title, the score, whether the profile refuses it and why (every line of points).</summary>
public sealed record RankedRelease(ReleaseInfo Release, ParsedRelease Parsed, int Score, bool Rejected, IReadOnlyList<ScoreReason> Reasons);

/// <summary>One line of the score of a release: "1080p +40", "Group FAKE −1000 (refused)".</summary>
public sealed record ScoreReason(string Text, int Points, bool Rejects = false);

/// <summary>The answer of a search: the releases best first and how each indexer did.</summary>
public sealed record SearchResults(IReadOnlyList<RankedRelease> Releases, IReadOnlyList<IndexerOutcome> Indexers, long? ProfileId);

/// <summary>The answer of the test of an indexer: worked or not, a sentence, and what it can (Newznab caps as JSON).</summary>
public sealed record IndexerTest(bool Ok, string Message, string? Capabilities = null);

/// <summary>One source of releases (one kind of indexer).</summary>
public interface ISearchSource
{
    IndexerKind Kind { get; }

    /// <summary>Searches; throws <see cref="IndexerException"/> with a sentence for a person when the indexer fails.</summary>
    Task<IReadOnlyList<ReleaseInfo>> SearchAsync(Indexer indexer, string? apiKey, SearchQuery query, CancellationToken ct);

    Task<IndexerTest> TestAsync(Indexer indexer, string? apiKey, CancellationToken ct);
}

/// <summary>An indexer failed: the message is a sentence for a person.</summary>
public sealed class IndexerException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The Newznab categories of a media type (the standard numbers every indexer knows).</summary>
public static class IndexerCategories
{
    public static string ForMediaType(MediaType? type) => type switch
    {
        MediaType.Movie => "2000",
        MediaType.Series => "5000",
        MediaType.Book => "7020",
        MediaType.Comic => "7030",
        MediaType.Magazine => "7010",
        MediaType.Audiobook => "3030",
        MediaType.Music => "3000",
        MediaType.Software => "4000",
        MediaType.Video => "2000,5000",
        _ => string.Empty,
    };
}
