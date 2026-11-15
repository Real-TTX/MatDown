using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Indexers;

namespace MatDown.Services.Ranking;

/// <summary>
/// Scores a release against a quality profile. Every contribution is a line of <see cref="ScoreReason"/>: the quality by its place in the profile (first 100, then
/// 15 less each, at least 10), the wanted languages (first +20, second +10, others +5; a language not wanted −50 unless the release has several), every custom format
/// that matches with its score in the profile, PROPER/REPACK +5 (when no custom format is about it). Refused: a known quality the profile does not want, a size
/// outside its limits, suspicious words (when the profile says so) and a score below its minimum. Without a profile only the quality order of the media type counts
/// and nothing is refused.
/// </summary>
public static class ReleaseRanker
{
    /// <summary>The time one custom format may take on one title (a pattern that backtracks forever is stopped).</summary>
    public static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly ConcurrentDictionary<string, Regex?> Patterns = new(StringComparer.Ordinal);

    public static (int Score, bool Rejected, IReadOnlyList<ScoreReason> Reasons) Rank(
        ReleaseInfo release, ParsedRelease parsed, QualityProfile? profile, IReadOnlyList<(CustomFormat Format, int Score)> formats)
    {
        var reasons = new List<ScoreReason>();
        var type = profile?.MediaType ?? parsed.GuessedType ?? MediaType.Other;

        Quality(parsed, profile, type, reasons);
        if (profile is not null)
        {
            Languages(release, parsed, profile, reasons);
        }

        var coversProper = false;
        foreach (var (format, score) in formats)
        {
            coversProper |= format.Pattern.Contains("proper", StringComparison.OrdinalIgnoreCase) || format.Pattern.Contains("repack", StringComparison.OrdinalIgnoreCase);
            Custom(release.Title, format, score, reasons);
        }

        if ((parsed.Proper || parsed.Repack) && !coversProper)
        {
            reasons.Add(new ScoreReason(parsed.Repack ? "REPACK" : "PROPER", 5));
        }

        if (profile is not null)
        {
            Size(release.Size, profile, reasons);
        }

        if (parsed.Suspicious.Count > 0)
        {
            reasons.Add(new ScoreReason(Text.T("Ranking.Suspicious", string.Join(", ", parsed.Suspicious)), 0, profile is { RejectSuspicious: true }));
        }

        var total = reasons.Sum(r => r.Points);
        if (profile is not null && total < profile.MinScore)
        {
            reasons.Add(new ScoreReason(Text.T("Ranking.BelowMinimum", total, profile.MinScore), 0, true));
        }

        return (total, reasons.Any(r => r.Rejects), reasons);
    }

    /// <summary>The points of a place in a list of qualities: first 100, then 15 less each, at least 10.</summary>
    public static int PointsOf(int index) => Math.Max(10, 100 - (15 * index));

    private static void Quality(ParsedRelease parsed, QualityProfile? profile, MediaType type, List<ScoreReason> reasons)
    {
        var quality = parsed.Quality;
        if (quality is null)
        {
            reasons.Add(new ScoreReason(Text.T("Ranking.QualityUnknown"), 0));
            return;
        }

        var wanted = QualityCatalog.Split(profile?.Qualities);
        var list = wanted.Count > 0 ? wanted : QualityCatalog.For(type);
        var index = IndexOf(list, quality);
        if (index >= 0)
        {
            reasons.Add(new ScoreReason(QualityCatalog.NameOf(quality), PointsOf(index)));
        }
        else if (wanted.Count > 0 && QualityCatalog.IsKnown(quality))
        {
            reasons.Add(new ScoreReason(Text.T("Ranking.QualityNotWanted", QualityCatalog.NameOf(quality)), 0, true));
        }
        else
        {
            reasons.Add(new ScoreReason(QualityCatalog.NameOf(quality), 0));
        }
    }

    /// <summary>The place of a quality in a list; "mp3-320" and "mp3-v0" count as "mp3" when the list has only that.</summary>
    private static int IndexOf(IReadOnlyList<string> list, string quality)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], quality, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return quality.StartsWith("mp3-", StringComparison.OrdinalIgnoreCase) ? IndexOf(list, "mp3") : -1;
    }

    private static void Languages(ReleaseInfo release, ParsedRelease parsed, QualityProfile profile, List<ScoreReason> reasons)
    {
        var wanted = QualityCatalog.Split(profile.Languages);
        if (wanted.Count == 0)
        {
            return;
        }

        var languages = parsed.Languages.ToList();
        if (LanguageCode(release.Language) is { } own && !languages.Contains(own))
        {
            languages.Add(own);
        }

        if (languages.Count == 0)
        {
            return; // nothing said: no points, no penalty
        }

        var best = wanted.Select((code, i) => (code, i)).Where(w => languages.Contains(w.code)).Select(w => (int?)w.i).FirstOrDefault();
        if (best is { } index)
        {
            var points = index == 0 ? 20 : index == 1 ? 10 : 5;
            reasons.Add(new ScoreReason(Text.T("Ranking.Language", wanted[index]), points));
        }
        else if (languages.Contains("mul"))
        {
            reasons.Add(new ScoreReason(Text.T("Ranking.Multi"), 0));
        }
        else
        {
            reasons.Add(new ScoreReason(Text.T("Ranking.LanguageNotWanted", string.Join(", ", languages)), -50));
        }
    }

    private static void Custom(string title, CustomFormat format, int score, List<ScoreReason> reasons)
    {
        var regex = Patterns.GetOrAdd(format.Pattern, Compile);
        if (regex is null)
        {
            reasons.Add(new ScoreReason(Text.T("Ranking.PatternBroken", format.Name), 0));
            return;
        }

        bool matches;
        try
        {
            matches = regex.IsMatch(title) != format.Negate;
        }
        catch (RegexMatchTimeoutException)
        {
            reasons.Add(new ScoreReason(Text.T("Ranking.PatternSlow", format.Name), 0));
            return;
        }

        if (matches && score != 0)
        {
            reasons.Add(new ScoreReason(format.Name, score));
        }
    }

    private static Regex? Compile(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return null;
        }

        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static void Size(long bytes, QualityProfile profile, List<ScoreReason> reasons)
    {
        if (bytes <= 0)
        {
            return;
        }

        const long Mb = 1024L * 1024;
        if (profile.MaxSizeMb > 0 && bytes > profile.MaxSizeMb * Mb)
        {
            reasons.Add(new ScoreReason(Text.T("Ranking.TooLarge", Bytes(bytes), Bytes(profile.MaxSizeMb * Mb)), 0, true));
        }
        else if (profile.MinSizeMb > 0 && bytes < profile.MinSizeMb * Mb)
        {
            reasons.Add(new ScoreReason(Text.T("Ranking.TooSmall", Bytes(bytes), Bytes(profile.MinSizeMb * Mb)), 0, true));
        }
    }

    /// <summary>A two-letter code of a language as indexers write it (en, eng, English, [de] …); null when unknown.</summary>
    public static string? LanguageCode(string? language)
    {
        var l = (language ?? string.Empty).Trim().Trim('[', ']').ToLowerInvariant();
        return l switch
        {
            "" => null,
            "eng" or "english" => "en",
            "ger" or "deu" or "german" or "deutsch" => "de",
            "fre" or "fra" or "french" => "fr",
            "spa" or "spanish" => "es",
            "ita" or "italian" => "it",
            "dut" or "nld" or "dutch" => "nl",
            "rus" or "russian" => "ru",
            "jpn" or "japanese" => "ja",
            "mul" or "multi" or "multiple" => "mul",
            _ when l.Length == 2 => l,
            _ => null,
        };
    }

    /// <summary>A size like "12.3 GB" (the same in every language, for the lines of a score).</summary>
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : value.ToString(value < 10 ? "0.0" : "0.#", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}
