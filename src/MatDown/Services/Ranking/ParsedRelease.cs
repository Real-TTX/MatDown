using MatDown.Data;

namespace MatDown.Services.Ranking;

/// <summary>
/// What the title of a release says (<see cref="ReleaseParser"/>): <c>Some.Movie.2024.2160p.UHD.BluRay.x265.HDR.DTS-HD.MA-GROUP</c> becomes title "Some Movie",
/// year 2024, quality <c>2160p</c>, source <c>BluRay</c>, codec <c>x265</c>, HDR, audio <c>DTS-HD MA</c>, group <c>GROUP</c>. For books and audio the quality is
/// the format (<c>epub</c>, <c>pdf</c>, <c>m4b</c>, <c>flac</c>).
/// </summary>
public sealed record ParsedRelease
{
    /// <summary>The title without the technical words (dots and underscores as spaces).</summary>
    public string Title { get; init; } = string.Empty;

    public int? Year { get; init; }

    public int? Season { get; init; }

    public int? Episode { get; init; }

    /// <summary>The quality key (<see cref="QualityCatalog"/>): 2160p, 1080p, 720p, 480p, sd; epub, azw3, mobi, pdf …; flac, mp3-320, mp3, m4b …; null = unknown.</summary>
    public string? Quality { get; init; }

    /// <summary>BluRay, Remux, WEB-DL, WEBRip, HDTV, DVD …</summary>
    public string? Source { get; init; }

    /// <summary>x265, x264, AV1, VC-1, MPEG2 …</summary>
    public string? Codec { get; init; }

    /// <summary>DTS-HD MA, TrueHD, Atmos, DD+, DD, AAC, FLAC …</summary>
    public string? Audio { get; init; }

    /// <summary>HDR, HDR10+, DV (Dolby Vision).</summary>
    public string? Hdr { get; init; }

    /// <summary>The release group (after the last dash).</summary>
    public string? Group { get; init; }

    public bool Proper { get; init; }

    public bool Repack { get; init; }

    /// <summary>ISO 639-1 codes the title names (GERMAN → de, MULTi → several).</summary>
    public IReadOnlyList<string> Languages { get; init; } = [];

    /// <summary>Words that suggest a fake, a password or something else than it says (<c>passworded</c>, <c>.exe</c>, <c>sample</c> …).</summary>
    public IReadOnlyList<string> Suspicious { get; init; } = [];

    /// <summary>The media type the title looks like when the search named none.</summary>
    public MediaType? GuessedType { get; init; }
}
