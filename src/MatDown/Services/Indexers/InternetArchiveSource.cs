using System.Globalization;
using System.Text.Json;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Ranking;

namespace MatDown.Services.Indexers;

/// <summary>
/// The Internet Archive (archive.org): the advanced search API (JSON), narrowed to the media type of the search (texts for books, movies for videos, audio for
/// music and audiobooks, software), most downloaded first. A release is an item: the downloader takes its files (<c>/metadata/{identifier}</c>).
/// </summary>
public sealed class InternetArchiveSource(IHttpClientFactory clients) : ISearchSource
{
    public const string DefaultUrl = "https://archive.org";

    public IndexerKind Kind => IndexerKind.InternetArchive;

    public async Task<IReadOnlyList<ReleaseInfo>> SearchAsync(Indexer indexer, string? apiKey, SearchQuery query, CancellationToken ct)
    {
        var json = await GetAsync(indexer, SearchUrl(indexer, query), ct);
        return Parse(json, indexer, query.MediaType);
    }

    public async Task<IndexerTest> TestAsync(Indexer indexer, string? apiKey, CancellationToken ct)
    {
        try
        {
            var json = await GetAsync(indexer, SearchUrl(indexer, new SearchQuery("test", Limit: 1)), ct);
            Parse(json, indexer, null);
            return new IndexerTest(true, Text.T("Indexers.Test.ArchiveOk"));
        }
        catch (IndexerException ex)
        {
            return new IndexerTest(false, ex.Message);
        }
    }

    /// <summary>The characters of the query syntax of the archive (Lucene).</summary>
    private const string QuerySyntax = "+-&|!(){}[]^\"~*?:\\/";

    /// <summary>Every word must be there (the search of the archive joins words with OR otherwise); the characters of its query syntax are escaped.</summary>
    public static string AllWords(string text)
        => string.Join(" AND ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => string.Concat(w.Select(c => QuerySyntax.Contains(c) ? "\\" + c : c.ToString()))));

    /// <summary>The address of a search: the text (or title and creator), the media type, the fields, most downloaded first.</summary>
    public static string SearchUrl(Indexer indexer, SearchQuery query)
    {
        var baseUrl = string.IsNullOrWhiteSpace(indexer.Url) ? DefaultUrl : indexer.Url.Trim().TrimEnd('/');
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            parts.Add("(" + AllWords(query.Text) + ")");
        }

        if (!string.IsNullOrWhiteSpace(query.Title))
        {
            parts.Add($"title:({AllWords(query.Title)})");
        }

        if (!string.IsNullOrWhiteSpace(query.Author))
        {
            parts.Add($"creator:({AllWords(query.Author)})");
        }

        if (MediaTypeOf(query.MediaType) is { } mediatype)
        {
            parts.Add($"mediatype:({mediatype})");
        }

        var q = string.Join(" AND ", parts.Count == 0 ? ["*"] : parts);
        var fields = new[] { "identifier", "title", "creator", "year", "mediatype", "downloads", "item_size", "format", "language", "publicdate" };
        var fl = string.Concat(fields.Select(f => "&fl[]=" + f));
        var rows = Math.Clamp(query.Limit, 1, 200).ToString(CultureInfo.InvariantCulture);
        return $"{baseUrl}/advancedsearch.php?q={Uri.EscapeDataString(q)}{fl}&sort[]=downloads+desc&rows={rows}&page=1&output=json";
    }

    /// <summary>The mediatype of the archive for a media type; null = all.</summary>
    public static string? MediaTypeOf(MediaType? type) => type switch
    {
        MediaType.Book or MediaType.Magazine or MediaType.Comic => "texts",
        MediaType.Movie or MediaType.Video or MediaType.Series => "movies",
        MediaType.Music or MediaType.Audiobook => "audio",
        MediaType.Software => "software",
        _ => null,
    };

    private async Task<string> GetAsync(Indexer indexer, string url, CancellationToken ct)
    {
        var http = clients.CreateClient("indexers");
        try
        {
            using var response = await http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new IndexerException(Text.T("Search.Error.Status", indexer.Name, (int)response.StatusCode));
            }

            return await response.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException ex)
        {
            throw new IndexerException(Text.T("Search.Error.Unreachable", indexer.Name), ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new IndexerException(Text.T("Search.Error.Timeout", indexer.Name), ex);
        }
    }

    /// <summary>Reads the answer of the advanced search.</summary>
    public static IReadOnlyList<ReleaseInfo> Parse(string json, Indexer indexer, MediaType? type)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new IndexerException(Text.T("Search.Error.Format", indexer.Name), ex);
        }

        using (document)
        {
            if (!document.RootElement.TryGetProperty("response", out var response) || !response.TryGetProperty("docs", out var docs) || docs.ValueKind != JsonValueKind.Array)
            {
                throw new IndexerException(Text.T("Search.Error.Format", indexer.Name));
            }

            var releases = new List<ReleaseInfo>();
            foreach (var doc in docs.EnumerateArray())
            {
                var id = First(doc, "identifier");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var formats = All(doc, "format");
                var format = FormatOf(formats, type);
                var title = First(doc, "title") ?? id;
                var escaped = Uri.EscapeDataString(id);
                releases.Add(new ReleaseInfo
                {
                    IndexerId = indexer.Id,
                    IndexerName = indexer.Name,
                    IndexerKind = IndexerKind.InternetArchive,
                    IndexerPriority = indexer.Priority,
                    DownloadKind = DownloadKind.InternetArchive,
                    Title = format is null ? title : $"{title} [{format}]",
                    Source = id,
                    InfoUrl = $"https://archive.org/details/{escaped}",
                    CoverUrl = $"https://archive.org/services/img/{escaped}",
                    Author = First(doc, "creator"),
                    Year = YearOf(First(doc, "year")),
                    Size = long.TryParse(First(doc, "item_size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : 0,
                    Grabs = int.TryParse(First(doc, "downloads"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var downloads) ? downloads : null,
                    Language = ReleaseRanker.LanguageCode(First(doc, "language")),
                    Format = format,
                    PublishDate = DateTime.TryParse(First(doc, "publicdate"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date)
                        ? date : null,
                });
            }

            return releases;
        }
    }

    /// <summary>The best format of an item for the media type (EPUB before PDF for books, MP4 for videos, FLAC before MP3 for audio).</summary>
    public static string? FormatOf(IReadOnlyList<string> formats, MediaType? type)
    {
        bool Has(string word) => formats.Any(f => f.Contains(word, StringComparison.OrdinalIgnoreCase));
        string[] order = type switch
        {
            MediaType.Movie or MediaType.Video or MediaType.Series => ["mp4", "mkv"],
            MediaType.Music or MediaType.Audiobook => ["flac", "mp3"],
            _ => ["epub", "pdf", "djvu", "mobi", "cbz", "cbr", "mp4", "flac", "mp3"],
        };
        foreach (var format in order)
        {
            var word = format switch
            {
                "mp4" => "MPEG4",
                "mp3" => "MP3",
                "flac" => "Flac",
                "mkv" => "Matroska",
                "cbz" => "Comic Book ZIP",
                "cbr" => "Comic Book RAR",
                _ => format,
            };
            if (Has(word))
            {
                return format;
            }
        }

        return null;
    }

    /// <summary>The year of a field ("1999", "1999-05-01", "c1999"); null when it has none.</summary>
    private static int? YearOf(string? value)
    {
        var digits = new string((value ?? string.Empty).SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
        return digits.Length == 4 && int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) ? year : null;
    }

    /// <summary>A field that is a string, a number or an array (its first entry).</summary>
    private static string? First(JsonElement doc, string name)
    {
        if (!doc.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.Array => value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()).FirstOrDefault(),
            _ => null,
        };
    }

    private static IReadOnlyList<string> All(JsonElement doc, string name)
    {
        if (!doc.TryGetProperty(name, out var value))
        {
            return [];
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array => value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList(),
            _ => [],
        };
    }
}
