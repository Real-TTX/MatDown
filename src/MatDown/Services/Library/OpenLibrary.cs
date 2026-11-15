using System.Text.Json;

namespace MatDown.Services.Library;

/// <summary>A book Open Library knows: title, authors, the first year, an ISBN, a language and a cover.</summary>
public sealed record BookCandidate(string Key, string Title, string? Author, int? Year, string? Isbn, string? Language, string? CoverUrl);

/// <summary>
/// Looks up books in Open Library (free, no key: <c>https://openlibrary.org/search.json</c>) so a book is added to the library with its right title, author, year,
/// ISBN and cover. A failure answers an empty list (the form can always be filled by hand).
/// </summary>
public static class OpenLibrary
{
    public static async Task<IReadOnlyList<BookCandidate>> SearchAsync(HttpClient http, string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var url = "https://openlibrary.org/search.json?limit=12&fields=key,title,author_name,first_publish_year,isbn,cover_i,language&q=" + Uri.EscapeDataString(query.Trim());
        try
        {
            using var response = await http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            return Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return [];
        }
    }

    /// <summary>The books of an answer of the search API.</summary>
    public static IReadOnlyList<BookCandidate> Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("docs", out var docs) || docs.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return docs.EnumerateArray().Select(d => new BookCandidate(
                Str(d, "key") ?? string.Empty,
                Str(d, "title") ?? string.Empty,
                First(d, "author_name"),
                d.TryGetProperty("first_publish_year", out var y) && y.TryGetInt32(out var year) ? year : null,
                Isbn(d),
                Language(First(d, "language")),
                d.TryGetProperty("cover_i", out var c) && c.TryGetInt64(out var cover) ? $"https://covers.openlibrary.org/b/id/{cover}-M.jpg" : null))
                .Where(b => b.Title.Length > 0)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? First(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0 ? v[0].GetString() : null;

    /// <summary>The first ISBN-13 (else the first ISBN).</summary>
    private static string? Isbn(JsonElement e)
    {
        if (!e.TryGetProperty("isbn", out var v) || v.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var all = v.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList();
        return all.FirstOrDefault(i => i.Length == 13) ?? all.FirstOrDefault();
    }

    /// <summary>Open Library names languages with three letters (MARC): the common ones become ISO 639-1.</summary>
    private static string? Language(string? marc) => marc switch
    {
        "eng" => "en",
        "ger" or "deu" => "de",
        "fre" or "fra" => "fr",
        "spa" => "es",
        "ita" => "it",
        "dut" or "nld" => "nl",
        "rus" => "ru",
        "jpn" => "ja",
        "por" => "pt",
        "pol" => "pl",
        null => null,
        _ => marc,
    };
}
