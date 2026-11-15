using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using MatDown.Data;
using MatDown.Localization;

namespace MatDown.Services.Indexers;

/// <summary>What a Newznab indexer can (<c>t=caps</c>): its categories and which searches it offers.</summary>
public sealed record NewznabCaps(IReadOnlyList<NewznabCategory> Categories, IReadOnlyList<string> Searches)
{
    public bool Can(string search) => Searches.Contains(search, StringComparer.OrdinalIgnoreCase);
}

public sealed record NewznabCategory(int Id, string Name, IReadOnlyList<NewznabCategory> Subcategories);

/// <summary>
/// A Usenet indexer with the Newznab API (NZBgeek, DrunkenSlug, NZBFinder, NZBHydra, Prowlarr …): <c>t=caps</c> for the test, <c>t=search</c> (or <c>book</c>,
/// <c>movie</c>, <c>tvsearch</c> when the indexer offers it) for the search. The API key never appears in a message: every error is worded without the address.
/// </summary>
public sealed class NewznabSource(IHttpClientFactory clients) : ISearchSource
{
    public IndexerKind Kind => IndexerKind.Newznab;

    public async Task<IReadOnlyList<ReleaseInfo>> SearchAsync(Indexer indexer, string? apiKey, SearchQuery query, CancellationToken ct)
    {
        var caps = ParseCapsOrNull(indexer.Capabilities);
        var parameters = new List<(string, string?)>();
        var categories = !string.IsNullOrWhiteSpace(query.Categories) ? query.Categories : IndexerCategories.ForMediaType(query.MediaType) is { Length: > 0 } c ? c : indexer.Categories;
        if (query.MediaType == MediaType.Book && caps?.Can("book-search") == true && (!string.IsNullOrWhiteSpace(query.Title) || !string.IsNullOrWhiteSpace(query.Author)))
        {
            parameters.Add(("t", "book"));
            parameters.Add(("title", query.Title));
            parameters.Add(("author", query.Author));
        }
        else
        {
            var t = query.MediaType switch
            {
                MediaType.Movie when caps?.Can("movie-search") == true => "movie",
                MediaType.Series when caps?.Can("tv-search") == true => "tvsearch",
                _ => "search",
            };
            parameters.Add(("t", t));
            parameters.Add(("q", query.Text));
        }

        parameters.Add(("cat", string.IsNullOrWhiteSpace(categories) ? null : categories.Replace(" ", string.Empty, StringComparison.Ordinal)));
        parameters.Add(("limit", Math.Clamp(query.Limit, 1, 500).ToString(CultureInfo.InvariantCulture)));
        parameters.Add(("extended", "1"));
        var xml = await GetAsync(indexer, apiKey, parameters, ct);
        return ParseFeed(xml, indexer);
    }

    public async Task<IndexerTest> TestAsync(Indexer indexer, string? apiKey, CancellationToken ct)
    {
        try
        {
            var capsXml = await GetAsync(indexer, apiKey, [("t", "caps")], ct);
            var caps = ParseCaps(capsXml);

            // the caps of many indexers answer without a key: a small search proves it
            await GetAsync(indexer, apiKey, [("t", "search"), ("q", "test"), ("limit", "1")], ct);
            return new IndexerTest(true, Text.T("Indexers.Test.NewznabOk", caps.Categories.Count, string.Join(", ", caps.Searches)), CapsJson(caps));
        }
        catch (IndexerException ex)
        {
            return new IndexerTest(false, ex.Message);
        }
    }

    private async Task<string> GetAsync(Indexer indexer, string? apiKey, IEnumerable<(string Key, string? Value)> parameters, CancellationToken ct)
    {
        var url = ApiUrl(indexer, apiKey, parameters);
        var http = clients.CreateClient("indexers");
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(url, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new IndexerException(Text.T("Search.Error.Unreachable", indexer.Name), ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new IndexerException(Text.T("Search.Error.Timeout", indexer.Name), ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new IndexerException(Text.T("Search.Error.WrongKey", indexer.Name));
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new IndexerException(Text.T("Search.Error.Limit", indexer.Name));
            }

            // an error of the API comes as XML, often with 200
            ThrowOnError(body, indexer.Name);
            if (!response.IsSuccessStatusCode)
            {
                throw new IndexerException(Text.T("Search.Error.Status", indexer.Name, (int)response.StatusCode));
            }

            return body;
        }
    }

    /// <summary>The address of a call: <c>{Url}{ApiPath}</c> with the parameters and the key (never shown).</summary>
    public static string ApiUrl(Indexer indexer, string? apiKey, IEnumerable<(string Key, string? Value)> parameters)
    {
        if (string.IsNullOrWhiteSpace(indexer.Url) || !Uri.TryCreate(indexer.Url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new IndexerException(Text.T("Search.Error.NoUrl", indexer.Name));
        }

        var path = string.IsNullOrWhiteSpace(indexer.ApiPath) ? "/api" : "/" + indexer.ApiPath.Trim().TrimStart('/');
        var all = parameters.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToList();
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            all.Add(("apikey", apiKey.Trim()));
        }

        var query = string.Join('&', all.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!)}"));
        return indexer.Url.Trim().TrimEnd('/') + path + "?" + query;
    }

    /// <summary>Throws the worded error of an answer <c>&lt;error code=".." description=".."/&gt;</c>; anything else passes.</summary>
    public static void ThrowOnError(string body, string indexerName)
    {
        if (!body.Contains("<error", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        XElement root;
        try
        {
            root = XDocument.Parse(body).Root!;
        }
        catch (XmlException)
        {
            return;
        }

        if (!root.Name.LocalName.Equals("error", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var code = (string?)root.Attribute("code") ?? string.Empty;
        var description = (string?)root.Attribute("description") ?? string.Empty;
        throw new IndexerException(code switch
        {
            "100" or "101" or "102" => Text.T("Search.Error.WrongKey", indexerName),
            "500" or "501" or "429" => Text.T("Search.Error.Limit", indexerName),
            _ => Text.T("Search.Error.Answer", indexerName, code, Mask(description)),
        });
    }

    /// <summary>Reads the items of an RSS answer: title, the NZB, the page, the date, the size and the <c>newznab:attr</c> values.</summary>
    public static IReadOnlyList<ReleaseInfo> ParseFeed(string xml, Indexer indexer)
    {
        ThrowOnError(xml, indexer.Name);
        XDocument document;
        try
        {
            document = XDocument.Parse(xml);
        }
        catch (XmlException ex)
        {
            throw new IndexerException(Text.T("Search.Error.Format", indexer.Name), ex);
        }

        var releases = new List<ReleaseInfo>();
        foreach (var item in document.Descendants().Where(e => e.Name.LocalName == "item"))
        {
            var attributes = item.Elements().Where(e => e.Name.LocalName == "attr")
                .Select(e => ((string?)e.Attribute("name") ?? string.Empty, (string?)e.Attribute("value") ?? string.Empty))
                .ToList();
            string? Attr(string name) => attributes.Where(a => a.Item1.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(a => a.Item2).FirstOrDefault(v => v.Length > 0);
            string? Child(string name) => item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

            var enclosure = item.Elements().FirstOrDefault(e => e.Name.LocalName == "enclosure");
            var link = (string?)enclosure?.Attribute("url") ?? Child("link");
            var title = Child("title");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(link))
            {
                continue;
            }

            var size = Long(Attr("size")) ?? Long(Child("size")) ?? Long((string?)enclosure?.Attribute("length")) ?? 0;
            var guid = Child("guid");
            var info = Child("comments") ?? (guid is not null && guid.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? guid : null);
            var categories = attributes.Where(a => a.Item1.Equals("category", StringComparison.OrdinalIgnoreCase)).Select(a => a.Item2).Where(v => v.Length > 0).ToList();
            releases.Add(new ReleaseInfo
            {
                IndexerId = indexer.Id,
                IndexerName = indexer.Name,
                IndexerKind = IndexerKind.Newznab,
                IndexerPriority = indexer.Priority,
                DownloadKind = DownloadKind.Usenet,
                Title = title,
                Size = size,
                PublishDate = Date(Attr("usenetdate")) ?? Date(Child("pubDate")),
                Source = WebUtility.HtmlDecode(link),
                InfoUrl = info is null ? null : StripKey(WebUtility.HtmlDecode(info)),
                Grabs = (int?)Long(Attr("grabs")),
                Categories = categories.Count > 0 ? string.Join(',', categories) : Child("category"),
                Author = Attr("author") ?? Attr("artist"),
                Year = (int?)Long(Attr("year")),
                Language = Attr("language"),
                Publisher = Attr("publisher"),
                CoverUrl = Attr("coverurl"),
            });
        }

        return releases;
    }

    /// <summary>Reads the answer of <c>t=caps</c>.</summary>
    public static NewznabCaps ParseCaps(string xml)
    {
        XDocument document;
        try
        {
            document = XDocument.Parse(xml);
        }
        catch (XmlException ex)
        {
            throw new IndexerException(Text.T("Search.Error.Format", "Newznab"), ex);
        }

        static NewznabCategory Category(XElement e) => new(
            (int?)Long((string?)e.Attribute("id")) ?? 0,
            (string?)e.Attribute("name") ?? string.Empty,
            e.Elements().Where(s => s.Name.LocalName == "subcat").Select(Category).ToList());

        var categories = document.Descendants().Where(e => e.Name.LocalName == "categories").Elements().Where(e => e.Name.LocalName == "category").Select(Category).ToList();
        var searches = document.Descendants().Where(e => e.Name.LocalName == "searching").Elements()
            .Where(e => string.Equals((string?)e.Attribute("available"), "yes", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Name.LocalName).ToList();
        return new NewznabCaps(categories, searches);
    }

    public static string CapsJson(NewznabCaps caps) => JsonSerializer.Serialize(caps, JsonOptions);

    /// <summary>The caps stored on the indexer (after a test); null when there are none.</summary>
    public static NewznabCaps? ParseCapsOrNull(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<NewznabCaps>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static long? Long(string? value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static DateTime? Date(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : null;

    /// <summary>A page address without the key (some indexers put it into the details link too).</summary>
    public static string StripKey(string url)
    {
        var q = url.IndexOf('?', StringComparison.Ordinal);
        if (q < 0)
        {
            return url;
        }

        var kept = url[(q + 1)..].Split('&').Where(p => !p.StartsWith("apikey=", StringComparison.OrdinalIgnoreCase) && !p.StartsWith("r=", StringComparison.OrdinalIgnoreCase)
            && !p.StartsWith("i=", StringComparison.OrdinalIgnoreCase));
        var query = string.Join('&', kept);
        return query.Length == 0 ? url[..q] : url[..q] + "?" + query;
    }

    /// <summary>A text of an indexer without anything that looks like a key (32 hex characters or more).</summary>
    private static string Mask(string text)
        => System.Text.RegularExpressions.Regex.Replace(text, "[A-Fa-f0-9]{24,}", "•••", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100));
}
