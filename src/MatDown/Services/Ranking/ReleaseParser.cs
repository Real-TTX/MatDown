using System.Globalization;
using System.Text.RegularExpressions;
using MatDown.Data;

namespace MatDown.Services.Ranking;

/// <summary>
/// Reads the title of a release (see <see cref="ParsedRelease"/>). Words are separated by dots, spaces, underscores, brackets or dashes; every pattern matches only
/// whole words (<c>(?&lt;![a-z0-9])…(?![a-z0-9])</c>), so "Dune" never becomes a "DV" release. The title is the part before the first technical word (the year,
/// the season, the resolution, the source …).
/// </summary>
public static partial class ReleaseParser
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"(?<![a-z0-9])(?:(?<r2160>2160p|4k|uhd)|(?<r1080>1080[pi])|(?<r720>720p)|(?<r576>576[pi])|(?<r480>480[pi]))(?![a-z0-9])", Options)]
    private static partial Regex ResolutionRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:(?<remux>(?:bd)?remux)|(?<bluray>blu-?ray|bdrip|brrip|bd25|bd50|bdmv)|(?<webdl>web-?dl|webdl|web)|(?<webrip>web-?rip)|(?<hdtv>hdtv|pdtv|sdtv|dsr)|(?<dvd>dvd-?rip|dvdr|dvd9|dvd5|dvdscr|dvd)|(?<cam>cam|camrip|hdcam)|(?<ts>ts|telesync|hdts)|(?<tc>tc|telecine))(?![a-z0-9])", Options)]
    private static partial Regex SourceRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:(?<x265>x\.?265|h\.?265|hevc)|(?<x264>x\.?264|h\.?264|avc)|(?<av1>av1)|(?<xvid>xvid|divx)|(?<vc1>vc-?1)|(?<mpeg2>mpeg-?2))(?![a-z0-9])", Options)]
    private static partial Regex CodecRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:(?<dtshdma>dts-?hd[ ._-]?ma)|(?<dtsx>dts-?x)|(?<truehd>truehd)|(?<atmos>atmos)|(?<ddp>dd\+|ddp|e-?ac-?3)|(?<dd>dd|ac-?3)|(?<dts>dts)|(?<aac>aac)|(?<flac>flac)|(?<opus>opus))(?![a-z])", Options)]
    private static partial Regex AudioRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:(?<dv>dv|dovi|dolby[ ._-]?vision)|(?<hdr10p>hdr10\+|hdr10plus)|(?<hdr10>hdr10)|(?<hdr>hdr))(?![a-z0-9])", Options)]
    private static partial Regex HdrRegex();

    [GeneratedRegex(@"(?<![0-9])(19\d{2}|20\d{2})(?![0-9])")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"(?<![a-z0-9])s(?<s>\d{1,2})[ ._-]?e(?<e>\d{1,3})(?![0-9])|(?<![a-z0-9])(?<s>\d{1,2})x(?<e>\d{2,3})(?![0-9])", Options)]
    private static partial Regex EpisodeRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:s(?<s>\d{1,2})|season[ ._-]?(?<s>\d{1,2})|staffel[ ._-]?(?<s>\d{1,2}))(?![0-9e])", Options)]
    private static partial Regex SeasonRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?<proper>proper)|(?<![a-z0-9])(?<repack>repack|rerip)(?![a-z0-9])", Options)]
    private static partial Regex ProperRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:(?<de>german|deutsch|ger)|(?<en>english|eng)|(?<fr>french|truefrench|vff)|(?<es>spanish|castellano|esp)|(?<it>italian|ita)|(?<nl>dutch)|(?<ru>russian|rus)|(?<ja>japanese|jap)|(?<multi>multi|multi-?subs?)|(?<dl>dl))(?![a-z0-9])", Options)]
    private static partial Regex LanguageRegex();

    // "DE" alone only in capitals (a scene tag), never "de" (a word of a title)
    [GeneratedRegex(@"(?<![A-Za-z0-9])DE(?![A-Za-z0-9])")]
    private static partial Regex GermanTagRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?<fmt>epub|azw3|azw|mobi|pdf|djvu|fb2|txt|cbz|cbr|m4b|mp3|flac|alac|aac|ogg|m4a)(?![a-z0-9])", Options)]
    private static partial Regex FormatRegex();

    [GeneratedRegex(@"(?<![a-z0-9])320(?:kbps|k)?(?![0-9])", Options)]
    private static partial Regex Mp3HighRegex();

    [GeneratedRegex(@"(?<![a-z0-9])v0(?![a-z0-9])", Options)]
    private static partial Regex Mp3V0Regex();

    [GeneratedRegex(@"(?<![a-z0-9])(?<w>password(?:ed)?|passwort|sample|fake|virus|keygen|crack(?:ed)?)(?![a-z0-9])|\.(?<w>exe|scr|lnk|bat|cmd|vbs|com)(?![a-z0-9])", Options)]
    private static partial Regex SuspiciousRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:audiobook|hörbuch|hoerbuch|unabridged|ungekürzt|ungekuerzt)(?![a-z0-9])", Options)]
    private static partial Regex AudiobookRegex();

    [GeneratedRegex(@"(?<![a-z0-9])(?:x64|x86|win(?:dows)?|macos|linux|portable|setup|multilingual|incl[ ._-]?keygen)(?![a-z0-9])", Options)]
    private static partial Regex SoftwareRegex();

    // the group: the word after the last dash that has no space before it (Title-GROUP, Title.x265-GROUP[rarbg])
    [GeneratedRegex(@"(?<! )-(?<g>[A-Za-z0-9][A-Za-z0-9_]{1,30})(?:\[[^\]]*\])?(?:\.(?:nzb|mkv|mp4|avi|rar|zip))?\s*$")]
    private static partial Regex GroupRegex();

    [GeneratedRegex(@"[\s._]+")]
    private static partial Regex SeparatorRegex();

    /// <summary>Words after a dash that are no group (a codec, a source, a part of an audio name).</summary>
    private static readonly HashSet<string> NotGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "hd", "dl", "ma", "rip", "web", "x264", "x265", "h264", "h265", "hevc", "avc", "av1", "dts", "ac3", "aac", "flac", "mp3", "epub", "pdf", "mobi", "azw3",
        "dvd", "bluray", "remux", "hdr", "dv", "sd", "uhd", "1080p", "720p", "2160p", "480p", "eac3", "ddp", "atmos", "truehd", "subs", "sub",
    };

    public static ParsedRelease Parse(string title, MediaType? type = null, string? format = null)
    {
        var text = (title ?? string.Empty).Trim();
        var cuts = new List<int>();

        var resolution = Resolution(text, cuts);
        var source = Source(text, cuts);
        var codec = Codec(text, cuts);
        var audio = Audio(text);
        var hdr = Hdr(text, cuts);
        var (season, episode) = SeasonEpisode(text, cuts);
        var year = Year(text, cuts);
        var languages = Languages(text, cuts);
        var proper = ProperRegex().Matches(text).Any(m => m.Groups["proper"].Success);
        var repack = ProperRegex().Matches(text).Any(m => m.Groups["repack"].Success);
        var fileFormat = Format(text, format, type);
        var group = Group(text, cuts);
        var guessed = Guess(text, type, resolution, source, season, episode, fileFormat);
        var suspicious = SuspiciousRegex().Matches(text).Select(m => m.Groups["w"].Value.ToLowerInvariant())
            .Where(w => guessed != MediaType.Software || w is not ("keygen" or "crack" or "cracked"))
            .Distinct(StringComparer.Ordinal).ToList();

        // the quality: a resolution for videos, a format for books and audio
        var isMedia = guessed is MediaType.Book or MediaType.Comic or MediaType.Magazine or MediaType.Audiobook or MediaType.Music;
        var quality = isMedia ? fileFormat ?? resolution : resolution ?? (IsVideo(guessed) && (source is "DVD" or "HDTV" || codec == "XviD") ? "sd" : fileFormat);

        return new ParsedRelease
        {
            Title = CleanTitle(text, cuts),
            Year = year,
            Season = season,
            Episode = episode,
            Quality = quality,
            Source = source,
            Codec = codec,
            Audio = audio,
            Hdr = hdr,
            Group = group,
            Proper = proper,
            Repack = repack,
            Languages = languages,
            Suspicious = suspicious,
            GuessedType = guessed,
        };
    }

    private static bool IsVideo(MediaType? type) => type is null or MediaType.Movie or MediaType.Series or MediaType.Video or MediaType.Other;

    private static string? Resolution(string text, List<int> cuts)
    {
        var m = ResolutionRegex().Match(text);
        if (!m.Success)
        {
            return null;
        }

        cuts.Add(m.Index);
        return m.Groups["r2160"].Success ? "2160p" : m.Groups["r1080"].Success ? "1080p" : m.Groups["r720"].Success ? "720p" : m.Groups["r576"].Success ? "576p" : "480p";
    }

    private static string? Source(string text, List<int> cuts)
    {
        var matches = SourceRegex().Matches(text);
        if (matches.Count == 0)
        {
            return null;
        }

        cuts.Add(matches[0].Index);
        bool Has(string g) => matches.Any(m => m.Groups[g].Success);
        if (Has("remux"))
        {
            return "Remux";
        }

        if (Has("bluray"))
        {
            return "BluRay";
        }

        if (Has("webrip"))
        {
            return "WEBRip";
        }

        if (Has("webdl"))
        {
            return "WEB-DL";
        }

        if (Has("hdtv"))
        {
            return "HDTV";
        }

        if (Has("dvd"))
        {
            return "DVD";
        }

        return Has("cam") ? "CAM" : Has("ts") ? "Telesync" : "Telecine";
    }

    private static string? Codec(string text, List<int> cuts)
    {
        var m = CodecRegex().Match(text);
        if (!m.Success)
        {
            return null;
        }

        cuts.Add(m.Index);
        return m.Groups["x265"].Success ? "x265" : m.Groups["x264"].Success ? "x264" : m.Groups["av1"].Success ? "AV1" : m.Groups["xvid"].Success ? "XviD"
            : m.Groups["vc1"].Success ? "VC-1" : "MPEG2";
    }

    private static string? Audio(string text)
    {
        var matches = AudioRegex().Matches(text);
        bool Has(string g) => matches.Any(m => m.Groups[g].Success);
        if (Has("dtshdma"))
        {
            return "DTS-HD MA";
        }

        if (Has("dtsx"))
        {
            return "DTS:X";
        }

        if (Has("truehd"))
        {
            return Has("atmos") ? "TrueHD Atmos" : "TrueHD";
        }

        if (Has("ddp"))
        {
            return Has("atmos") ? "DD+ Atmos" : "DD+";
        }

        if (Has("atmos"))
        {
            return "Atmos";
        }

        if (Has("dts"))
        {
            return "DTS";
        }

        if (Has("dd"))
        {
            return "DD";
        }

        return Has("flac") ? "FLAC" : Has("aac") ? "AAC" : Has("opus") ? "Opus" : null;
    }

    private static string? Hdr(string text, List<int> cuts)
    {
        var matches = HdrRegex().Matches(text);
        if (matches.Count == 0)
        {
            return null;
        }

        cuts.Add(matches[0].Index);
        bool Has(string g) => matches.Any(m => m.Groups[g].Success);
        var hdr = Has("hdr10p") ? "HDR10+" : Has("hdr10") ? "HDR10" : Has("hdr") ? "HDR" : null;
        return Has("dv") ? hdr is null ? "DV" : "DV " + hdr : hdr;
    }

    private static (int? Season, int? Episode) SeasonEpisode(string text, List<int> cuts)
    {
        var m = EpisodeRegex().Match(text);
        if (m.Success)
        {
            cuts.Add(m.Index);
            return (int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture));
        }

        var pack = SeasonRegex().Match(text);
        if (pack.Success)
        {
            cuts.Add(pack.Index);
            return (int.Parse(pack.Groups["s"].Value, CultureInfo.InvariantCulture), null);
        }

        return (null, null);
    }

    /// <summary>The last plausible year (not after next year): "2001.A.Space.Odyssey.1968" is 1968, "Blade.Runner.2049.2017" is 2017.</summary>
    private static int? Year(string text, List<int> cuts)
    {
        var latest = DateTime.UtcNow.Year + 1;
        var m = YearRegex().Matches(text).Where(y => int.Parse(y.Value, CultureInfo.InvariantCulture) <= latest && y.Index > 0).LastOrDefault();
        if (m is null)
        {
            return null;
        }

        cuts.Add(m.Index);
        return int.Parse(m.Value, CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<string> Languages(string text, List<int> cuts)
    {
        var found = new List<string>();
        foreach (Match m in LanguageRegex().Matches(text))
        {
            var code = new[] { "de", "en", "fr", "es", "it", "nl", "ru", "ja", "multi", "dl" }.First(g => m.Groups[g].Success);
            if (m.Index > 0)
            {
                cuts.Add(m.Index);
            }

            found.Add(code);
        }

        if (GermanTagRegex().Match(text) is { Success: true } tag && tag.Index > 0)
        {
            cuts.Add(tag.Index);
            found.Add("de");
        }

        var result = new List<string>();
        foreach (var code in found)
        {
            switch (code)
            {
                case "multi":
                    result.Add("mul");
                    break;
                case "dl":
                    // dual language: the language named beside it and the original (English)
                    result.Add("en");
                    break;
                default:
                    result.Add(code);
                    break;
            }
        }

        if (found.Contains("dl") && !found.Any(c => c is not ("dl" or "en" or "multi")))
        {
            result.Add("de"); // a lone "DL" is the German scene's dual language
        }

        return result.Distinct(StringComparer.Ordinal).ToList();
    }

    private static string? Format(string text, string? given, MediaType? type)
    {
        var format = Normalize(given) ?? Normalize(FormatRegex().Matches(text).LastOrDefault()?.Groups["fmt"].Value);
        if (format is "mp3" && type != MediaType.Audiobook)
        {
            if (Mp3HighRegex().IsMatch(text))
            {
                return "mp3-320";
            }

            if (Mp3V0Regex().IsMatch(text))
            {
                return "mp3-v0";
            }
        }

        return format;
    }

    private static string? Normalize(string? format)
    {
        var f = (format ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        return f switch
        {
            "" => null,
            "azw" => "azw3",
            "m4a" => "aac",
            _ => f,
        };
    }

    private static string? Group(string text, List<int> cuts)
    {
        var m = GroupRegex().Match(text);
        if (!m.Success || NotGroups.Contains(m.Groups["g"].Value) || m.Groups["g"].Value.All(char.IsDigit))
        {
            return null;
        }

        cuts.Add(m.Index);
        return m.Groups["g"].Value;
    }

    private static MediaType? Guess(string text, MediaType? type, string? resolution, string? source, int? season, int? episode, string? format)
    {
        if (type is not null)
        {
            return type;
        }

        if (season is not null || episode is not null)
        {
            return MediaType.Series;
        }

        if (resolution is not null || source is not null)
        {
            return MediaType.Movie;
        }

        if (AudiobookRegex().IsMatch(text) || format == "m4b")
        {
            return MediaType.Audiobook;
        }

        return format switch
        {
            "epub" or "azw3" or "mobi" or "pdf" or "djvu" or "fb2" or "txt" => MediaType.Book,
            "cbz" or "cbr" => MediaType.Comic,
            "flac" or "alac" or "mp3" or "mp3-320" or "mp3-v0" or "aac" or "ogg" => MediaType.Music,
            _ => SoftwareRegex().IsMatch(text) ? MediaType.Software : null,
        };
    }

    /// <summary>The part before the first technical word, dots and underscores as spaces; the whole title when nothing is left.</summary>
    private static string CleanTitle(string text, List<int> cuts)
    {
        var brackets = text.IndexOfAny(['[', '(']);
        if (brackets > 0)
        {
            cuts.Add(brackets);
        }

        var end = cuts.Where(c => c > 0).DefaultIfEmpty(text.Length).Min();
        var title = Tidy(text[..end]);
        return title.Length > 0 ? title : Tidy(text);
    }

    private static string Tidy(string text) => SeparatorRegex().Replace(text, " ").Trim().Trim('-', '(', '[', ' ', '.').Trim();
}
