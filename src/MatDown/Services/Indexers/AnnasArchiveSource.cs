using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;

namespace MatDown.Services.Indexers;

/// <summary>
/// Anna's Archive: the search page of the site, read by patterns (it has no search API). Every result links to <c>/md5/&lt;md5&gt;</c>; around the link stand the
/// cover, a meta line (<c>English [en], .epub, 🚀/zlib, 1.2MB, 📘 Book …</c>), the title (<c>h3</c>) and two italic lines (publisher and year, author).
/// Results the page loads later sit in HTML comments: the comment marks are removed before reading.
/// The domain: the host of <see cref="Indexer.Url"/> when set, else <see cref="DefaultDomain"/> (the search passes the domain of the settings in the Url).
/// </summary>
public sealed partial class AnnasArchiveSource(IHttpClientFactory clients) : ISearchSource
{
    public const string DefaultDomain = "annas-archive.org";

    public IndexerKind Kind => IndexerKind.AnnasArchive;

    [GeneratedRegex(@"href=""/md5/(?<md5>[0-9a-fA-F]{32})""")]
    private static partial Regex Md5LinkRegex();

    [GeneratedRegex(@"<h3[^>]*>(?<t>.*?)</h3>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex TitleRegex();

    [GeneratedRegex(@"<img[^>]+src=""(?<src>https?://[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex CoverRegex();

    [GeneratedRegex(@"<div[^>]*class=""[^""]*\bitalic\b[^""]*""[^>]*>(?<t>.*?)</div>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ItalicRegex();

    [GeneratedRegex(@"<div[^>]*>(?<t>[^<]*\[[a-z]{2,3}\][^<]*|[^<]*,\s*\.[a-z0-9]{2,5}\s*,[^<]*)</div>", RegexOptions.IgnoreCase)]
    private static partial Regex MetaRegex();

    [GeneratedRegex(@"\[(?<l>[a-z]{2,3})\]", RegexOptions.IgnoreCase)]
    private static partial Regex LanguageRegex();

    [GeneratedRegex(@"(?:^|,)\s*\.(?<e>[a-z0-9]{2,5})\s*(?=,|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ExtensionRegex();

    [GeneratedRegex(@"(?<n>\d+(?:[.,]\d+)?)\s*(?<u>[KMGT]?B)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SizeRegex();

    [GeneratedRegex(@"(?<![0-9])(?<y>1[5-9]\d{2}|20\d{2})(?![0-9])")]
    private static partial Regex YearRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRegex();

    public async Task<IReadOnlyList<ReleaseInfo>> SearchAsync(Indexer indexer, string? apiKey, SearchQuery query, CancellationToken ct)
    {
        var domain = DomainOf(indexer);
        var text = string.IsNullOrWhiteSpace(query.Text) ? string.Join(' ', new[] { query.Title, query.Author }.Where(s => !string.IsNullOrWhiteSpace(s))) : query.Text;
        var url = $"https://{domain}/search?q={Uri.EscapeDataString(text)}";
        if (!string.IsNullOrWhiteSpace(query.Language))
        {
            url += "&lang=" + Uri.EscapeDataString(query.Language.Trim().ToLowerInvariant());
        }

        var html = await GetAsync(indexer, url, ct);
        return Parse(html, indexer, domain).Take(Math.Clamp(query.Limit, 1, 200)).ToList();
    }

    public async Task<IndexerTest> TestAsync(Indexer indexer, string? apiKey, CancellationToken ct)
    {
        try
        {
            var domain = DomainOf(indexer);
            await GetAsync(indexer, $"https://{domain}/", ct);
            return new IndexerTest(true, string.IsNullOrWhiteSpace(apiKey)
                ? Text.T("Indexers.Test.AnnasOk", domain)
                : Text.T("Indexers.Test.AnnasOkFast", domain));
        }
        catch (IndexerException ex)
        {
            return new IndexerTest(false, ex.Message);
        }
    }

    /// <summary>The domain to search at: the host of the indexer's address, else the default.</summary>
    public static string DomainOf(Indexer indexer)
    {
        var url = indexer.Url?.Trim();
        if (string.IsNullOrEmpty(url))
        {
            return DefaultDomain;
        }

        if (!url.Contains("://", StringComparison.Ordinal))
        {
            url = "https://" + url;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) ? uri.Host : DefaultDomain;
    }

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

    /// <summary>Reads the results of a search page (one per MD5, in the order of the page).</summary>
    public static IReadOnlyList<ReleaseInfo> Parse(string html, Indexer indexer, string domain)
    {
        var page = html.Replace("<!--", string.Empty, StringComparison.Ordinal).Replace("-->", string.Empty, StringComparison.Ordinal);
        var links = Md5LinkRegex().Matches(page);
        var results = new List<ReleaseInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < links.Count; i++)
        {
            var md5 = links[i].Groups["md5"].Value.ToLowerInvariant();
            if (!seen.Add(md5))
            {
                continue;
            }

            // the part of the page of this result: up to the first link to another MD5
            var end = page.Length;
            for (var j = i + 1; j < links.Count; j++)
            {
                if (!links[j].Groups["md5"].Value.Equals(md5, StringComparison.OrdinalIgnoreCase))
                {
                    end = links[j].Index;
                    break;
                }
            }

            var start = PreviousAnchor(page, links[i].Index);
            if (Read(page[start..end], md5, indexer, domain) is { } release)
            {
                results.Add(release);
            }
        }

        return results;
    }

    /// <summary>The start of the <c>&lt;a</c> tag of a link (the cover sits inside it).</summary>
    private static int PreviousAnchor(string page, int index)
    {
        var anchor = page.LastIndexOf("<a", index, StringComparison.OrdinalIgnoreCase);
        return anchor >= 0 ? anchor : index;
    }

    private static ReleaseInfo? Read(string part, string md5, Indexer indexer, string domain)
    {
        var title = Clean(TitleRegex().Match(part).Groups["t"].Value);
        if (title.Length == 0)
        {
            return null;
        }

        var meta = Clean(MetaRegex().Match(part).Groups["t"].Value);
        var italics = ItalicRegex().Matches(part).Select(m => Clean(m.Groups["t"].Value)).Where(t => t.Length > 0).ToList();
        var publisherLine = italics.FirstOrDefault(t => YearRegex().IsMatch(t));
        var author = italics.FirstOrDefault(t => t != publisherLine);
        var year = publisherLine is not null ? int.Parse(YearRegex().Matches(publisherLine)[^1].Groups["y"].Value, CultureInfo.InvariantCulture) : (int?)null;
        var publisher = publisherLine is null ? null : YearRegex().Replace(publisherLine, string.Empty).Trim().Trim(',', ';', ' ');
        var extension = ExtensionRegex().Match(meta) is { Success: true } e ? e.Groups["e"].Value.ToLowerInvariant() : null;
        var cover = CoverRegex().Match(part) is { Success: true } c ? WebUtility.HtmlDecode(c.Groups["src"].Value) : null;

        return new ReleaseInfo
        {
            IndexerId = indexer.Id,
            IndexerName = indexer.Name,
            IndexerKind = IndexerKind.AnnasArchive,
            IndexerPriority = indexer.Priority,
            DownloadKind = DownloadKind.AnnasArchive,
            Title = extension is null ? title : $"{title} [{extension}]",
            Source = md5,
            InfoUrl = $"https://{domain}/md5/{md5}",
            Author = author,
            Year = year,
            Publisher = string.IsNullOrEmpty(publisher) ? null : publisher,
            Language = LanguageRegex().Match(meta) is { Success: true } l ? l.Groups["l"].Value.ToLowerInvariant() : null,
            Format = extension,
            Size = SizeOf(meta),
            CoverUrl = cover,
        };
    }

    /// <summary>A size of the meta line ("1.2MB") in bytes; 0 when there is none.</summary>
    public static long SizeOf(string meta)
    {
        var m = SizeRegex().Match(meta);
        if (!m.Success || !double.TryParse(m.Groups["n"].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
        {
            return 0;
        }

        var factor = m.Groups["u"].Value.ToUpperInvariant() switch
        {
            "KB" => 1024d,
            "MB" => 1024d * 1024,
            "GB" => 1024d * 1024 * 1024,
            "TB" => 1024d * 1024 * 1024 * 1024,
            _ => 1d,
        };
        return (long)(n * factor);
    }

    private static string Clean(string html) => SpaceRegex().Replace(WebUtility.HtmlDecode(TagRegex().Replace(html, " ")), " ").Trim();
}
