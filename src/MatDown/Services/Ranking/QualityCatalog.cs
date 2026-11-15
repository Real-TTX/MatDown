using MatDown.Data;

namespace MatDown.Services.Ranking;

/// <summary>A quality key and its name for people (<c>mp3-320</c> → "MP3 320 kbit/s").</summary>
public sealed record QualityInfo(string Key, string Name);

/// <summary>
/// The known qualities per media type, best first: the resolution of a video, the format of a book or of audio. A quality profile lists the keys it wants
/// (<see cref="QualityProfile.Qualities"/>); <see cref="ReleaseParser"/> finds the key of a release.
/// </summary>
public static class QualityCatalog
{
    private static readonly QualityInfo[] Video =
    [
        new("2160p", "2160p (4K)"), new("1080p", "1080p"), new("720p", "720p"), new("576p", "576p"), new("480p", "480p"), new("sd", "SD"),
    ];

    private static readonly QualityInfo[] Books =
    [
        new("epub", "EPUB"), new("azw3", "AZW3 (Kindle)"), new("mobi", "MOBI"), new("pdf", "PDF"), new("djvu", "DjVu"), new("fb2", "FB2"), new("txt", "TXT"),
    ];

    private static readonly QualityInfo[] Comics = [new("cbz", "CBZ"), new("cbr", "CBR"), new("pdf", "PDF")];

    private static readonly QualityInfo[] Audiobooks = [new("m4b", "M4B"), new("mp3", "MP3"), new("flac", "FLAC"), new("aac", "AAC")];

    private static readonly QualityInfo[] Music =
    [
        new("flac", "FLAC"), new("alac", "ALAC"), new("mp3-320", "MP3 320 kbit/s"), new("mp3-v0", "MP3 V0"), new("mp3", "MP3"), new("aac", "AAC"), new("ogg", "Ogg Vorbis"),
    ];

    private static readonly IReadOnlyDictionary<string, string> Names = Video.Concat(Books).Concat(Comics).Concat(Audiobooks).Concat(Music)
        .GroupBy(q => q.Key).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>The keys of a media type, best first (software: none).</summary>
    public static IReadOnlyList<string> For(MediaType type) => Describe(type).Select(q => q.Key).ToList();

    /// <summary>The keys of a media type with their names, best first.</summary>
    public static IReadOnlyList<QualityInfo> Describe(MediaType type) => type switch
    {
        MediaType.Movie or MediaType.Series or MediaType.Video or MediaType.Other => Video,
        MediaType.Book or MediaType.Magazine => Books,
        MediaType.Comic => Comics,
        MediaType.Audiobook => Audiobooks,
        MediaType.Music => Music,
        _ => [],
    };

    /// <summary>Is the key known for any media type?</summary>
    public static bool IsKnown(string? key) => key is not null && Names.ContainsKey(key);

    /// <summary>The name of a key for people; an unknown key stays as it is.</summary>
    public static string NameOf(string key) => Names.TryGetValue(key, out var name) ? name : key;

    /// <summary>The keys of a profile's list (comma separated, trimmed, lower case, without empty entries).</summary>
    public static IReadOnlyList<string> Split(string? list)
        => (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => k.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
}
