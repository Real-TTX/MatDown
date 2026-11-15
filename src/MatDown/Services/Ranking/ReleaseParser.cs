using MatDown.Data;

namespace MatDown.Services.Ranking;

/// <summary>Reads the title of a release (see <see cref="ParsedRelease"/>). PLACEHOLDER: replaced by the real parser.</summary>
public static class ReleaseParser
{
    public static ParsedRelease Parse(string title, MediaType? type = null, string? format = null)
        => new() { Title = title, Quality = format };
}

/// <summary>The known quality keys per media type, best first. PLACEHOLDER: replaced by the real catalogue.</summary>
public static class QualityCatalog
{
    public static IReadOnlyList<string> For(MediaType type) => [];
}

/// <summary>Scores a release against a quality profile. PLACEHOLDER: replaced by the real ranker.</summary>
public static class ReleaseRanker
{
    public static (int Score, bool Rejected, IReadOnlyList<Indexers.ScoreReason> Reasons) Rank(
        Indexers.ReleaseInfo release, ParsedRelease parsed, QualityProfile? profile, IReadOnlyList<(CustomFormat Format, int Score)> formats)
        => (0, false, []);
}
