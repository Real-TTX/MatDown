using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MatDown.Data;

namespace MatDown.Services.Library;

/// <summary>
/// The naming schemes: a template with tokens in braces becomes a folder or a file name. A token is a name and maybe a format after a colon:
/// <c>{Title}</c>, <c>{Year}</c>, <c>{Author}</c>, <c>{UploadDate:yyyy-MM-dd}</c>, <c>{SeriesIndex:00}</c>, <c>{Title:upper}</c>, <c>{Title:lower}</c>.
/// Unknown or empty tokens become nothing; brackets left empty by them go too (<c>Film ()</c> → <c>Film</c>), and so do doubled separators.
/// Each part of a path is cleaned for every file system (<see cref="FileNames.Clean"/>); a colon becomes " - ".
/// </summary>
public static partial class NamingEngine
{
    /// <summary>The tokens a template may use, with an example value (the help of the naming page and its preview).</summary>
    public static readonly IReadOnlyList<(string Token, string Example)> Tokens =
    [
        ("Title", "The Example"),
        ("Year", "2024"),
        ("Author", "Jane Doe"),
        ("Creator", "Jane Doe"),
        ("Channel", "Example Channel"),
        ("Series", "Example Saga"),
        ("SeriesIndex", "3"),
        ("Season", "1"),
        ("Episode", "5"),
        ("Isbn", "9780000000000"),
        ("Language", "de"),
        ("Quality", "1080p"),
        ("Source", "WEB-DL"),
        ("Codec", "x265"),
        ("Audio", "DD+"),
        ("Hdr", "HDR10"),
        ("Group", "GROUP"),
        ("ReleaseTitle", "The.Example.2024.1080p.WEB-DL.x265-GROUP"),
        ("Name", "The Example"),
        ("OriginalName", "the.example.2024"),
        ("Category", "movies"),
        ("Indexer", "NZBgeek"),
        ("UploadDate", "2024-05-01"),
        ("Id", "dQw4w9WgXcQ"),
        ("Format", "epub"),
        ("Publisher", "Example Press"),
    ];

    [GeneratedRegex(@"\{([A-Za-z]+)(?::([^{}]*))?\}")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"\(\s*\)|\[\s*\]|\{\s*\}")]
    private static partial Regex EmptyBracketsRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex SpacesRegex();

    [GeneratedRegex(@"(\s*[-_.]\s*){2,}")]
    private static partial Regex SeparatorsRegex();

    /// <summary>Fills a template with the values (keys case-insensitive). Answers the text before the cleaning of file names.</summary>
    public static string Fill(string template, IReadOnlyDictionary<string, string?> values)
    {
        var text = TokenRegex().Replace(template, m =>
        {
            var key = m.Groups[1].Value;
            var format = m.Groups[2].Success ? m.Groups[2].Value : null;
            var value = values.FirstOrDefault(v => string.Equals(v.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
            return string.IsNullOrWhiteSpace(value) ? string.Empty : Format(value.Trim(), format);
        });

        // brackets a missing value left empty, then doubled spaces and separators
        string before;
        do
        {
            before = text;
            text = EmptyBracketsRegex().Replace(text, string.Empty);
        }
        while (text != before);

        text = SpacesRegex().Replace(text, " ");
        text = SeparatorsRegex().Replace(text, m => m.Value.Contains('-') ? " - " : m.Value.Trim()[0].ToString());
        return text.Trim().Trim('-', '_', '.', ' ');
    }

    private static string Format(string value, string? format)
    {
        if (string.IsNullOrEmpty(format))
        {
            return value;
        }

        switch (format.ToLowerInvariant())
        {
            case "upper":
                return value.ToUpperInvariant();
            case "lower":
                return value.ToLowerInvariant();
            case "first":
                return value[..1].ToUpperInvariant();
        }

        if (DateTime.TryParseExact(value, ["yyyy-MM-dd", "yyyyMMdd", "yyyy-MM-ddTHH:mm:ss", "o"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
        {
            try
            {
                return date.ToString(format, CultureInfo.InvariantCulture);
            }
            catch (FormatException)
            {
                return value;
            }
        }

        if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) && format.All(c => c is '0' or '#' or '.'))
        {
            return number.ToString(format, CultureInfo.InvariantCulture);
        }

        return value;
    }

    /// <summary>
    /// A relative folder path from a template: each part between slashes is filled and cleaned; empty parts go. <paramref name="space"/> replaces spaces (e.g. ".").
    /// </summary>
    public static string FolderPath(string? template, IReadOnlyDictionary<string, string?> values, string? space = null, string? invalid = null)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return string.Empty;
        }

        var parts = template.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => CleanPart(Fill(p, values), space, invalid))
            .Where(p => !string.IsNullOrEmpty(p));
        return string.Join('/', parts!);
    }

    /// <summary>A file name (without the extension) from a template; null when the template is empty or leaves nothing.</summary>
    public static string? FileName(string? template, IReadOnlyDictionary<string, string?> values, string? space = null, string? invalid = null)
        => string.IsNullOrWhiteSpace(template) ? null : CleanPart(Fill(template, values), space, invalid);

    /// <summary>One part of a path, safe for every file system: a colon becomes " - ", forbidden characters become <paramref name="invalid"/> (default nothing).</summary>
    public static string? CleanPart(string text, string? space = null, string? invalid = null)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Replace(": ", " - ").Replace(":", "-"))
        {
            if (char.IsControl(c) || c is '/' or '\\' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                builder.Append(invalid ?? string.Empty);
            }
            else
            {
                builder.Append(c);
            }
        }

        var cleaned = SpacesRegex().Replace(builder.ToString(), " ").Trim();
        if (!string.IsNullOrEmpty(space))
        {
            cleaned = cleaned.Replace(" ", space);
        }

        return FileNames.Clean(cleaned);
    }

    /// <summary>A preview of a scheme with the example values of <see cref="Tokens"/>: the folder and the file name.</summary>
    public static (string Folder, string? File) Preview(NamingScheme scheme)
    {
        var values = Tokens.ToDictionary(t => t.Token, t => (string?)t.Example, StringComparer.OrdinalIgnoreCase);
        return (FolderPath(scheme.FolderTemplate, values, scheme.SpaceReplacement, scheme.InvalidReplacement),
            FileName(scheme.FileTemplate, values, scheme.SpaceReplacement, scheme.InvalidReplacement));
    }

    /// <summary>Checks a template: braces balanced and only known tokens. Answers the first unknown token, or null when it is fine.</summary>
    public static string? Check(string? template)
    {
        if (string.IsNullOrEmpty(template))
        {
            return null;
        }

        if (template.Count(c => c == '{') != template.Count(c => c == '}'))
        {
            return "{ }";
        }

        foreach (Match m in TokenRegex().Matches(template))
        {
            var key = m.Groups[1].Value;
            if (!Tokens.Any(t => string.Equals(t.Token, key, StringComparison.OrdinalIgnoreCase)))
            {
                return "{" + key + "}";
            }
        }

        return null;
    }
}
