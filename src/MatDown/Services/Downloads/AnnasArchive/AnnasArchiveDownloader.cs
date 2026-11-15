using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Downloads.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Downloads.AnnasArchive;

/// <summary>
/// Downloads a file of Anna's Archive by its MD5. With the member key of an indexer of Anna's Archive the fast download API answers a direct address (reliable and
/// fast); without one (or when it fails) the mirrors of the Library Genesis family that Anna's Archive lists are tried one after the other. The slow downloads of the
/// site itself wait behind a browser check and are not used. The domain of the site is the address of the indexer, else the one of the downloader settings.
/// </summary>
public sealed partial class AnnasArchiveDownloader(IHttpClientFactory clients, IDataProtectionProvider protection) : IDownloader
{
    /// <summary>The pages of mirrors that link the file of an MD5 (tried in this order).</summary>
    private static readonly string[] MirrorPages = ["https://libgen.li/ads.php?md5={0}", "https://library.lol/main/{0}"];

    [GeneratedRegex(@"href=""(get\.php\?md5=[a-fA-F0-9]{32}&(?:amp;)?key=[A-Za-z0-9]+)""")]
    private static partial Regex LibgenLiRegex();

    [GeneratedRegex(@"<a href=""(https?://[^""]+)""[^>]*>\s*GET\s*</a>", RegexOptions.IgnoreCase)]
    private static partial Regex LibraryLolRegex();

    public DownloadKind Kind => DownloadKind.AnnasArchive;

    public async Task<DownloadResult> RunAsync(JobContext context)
    {
        var md5 = context.Source.Trim().ToLowerInvariant();
        var ct = context.Cancellation;
        var pages = clients.CreateClient("indexers");
        var files = clients.CreateClient("downloads");
        var (domain, key) = await AccessAsync(context.Services, context.Settings, protection, ct);

        context.Progress.Stage = DownloadStatus.Fetching;
        var candidates = new List<(string Url, string Via)>();
        if (key is not null)
        {
            context.Progress.Detail = Text.T("Downloads.Detail.AnnaFast");
            try
            {
                if (await FastDownloadAsync(pages, domain, md5, key, ct) is { } fast)
                {
                    candidates.Add((fast, "Anna's Archive"));
                }
            }
            catch (DownloadException ex)
            {
                context.Log("download", ex.Message);
            }
        }

        context.Progress.Detail = Text.T("Downloads.Detail.AnnaMirrors");
        candidates.AddRange(await MirrorLinksAsync(pages, md5, context, ct));
        if (candidates.Count == 0)
        {
            throw new DownloadException(Text.T(key is null ? "Downloads.Error.AnnaNoMirrorNoKey" : "Downloads.Error.AnnaNoMirror"), retry: true);
        }

        context.Progress.Stage = DownloadStatus.Downloading;
        foreach (var (url, via) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            context.Progress.Detail = via;
            try
            {
                // a new try starts from nothing: a .part of another mirror is not the same stream
                foreach (var part in Directory.EnumerateFiles(context.WorkFolder, "*.part"))
                {
                    File.Delete(part);
                }

                context.Progress.SetDownloaded(0);
                var file = await HttpFetcher.FetchAsync(files, url, context.WorkFolder, null, context.Name, context);
                context.Log("download", Text.T("Downloads.Log.AnnaVia", via, Path.GetFileName(file.Path), Ui.Bytes(file.Size)));
                var format = Path.GetExtension(file.Path).TrimStart('.').ToLowerInvariant();
                return new DownloadResult(
                    Name: context.Name == md5 ? Path.GetFileNameWithoutExtension(file.Path) : null,
                    Metadata: new Dictionary<string, string> { ["Format"] = format, ["Id"] = md5 });
            }
            catch (DownloadException ex) when (!ct.IsCancellationRequested)
            {
                context.Log("download", $"{via}: {ex.Message}");
            }
        }

        throw new DownloadException(Text.T("Downloads.Error.AnnaAllFailed", candidates.Count), retry: true);
    }

    /// <summary>The domain of the site and the member key (decrypted) of the first enabled indexer of Anna's Archive that has one.</summary>
    public static async Task<(string Domain, string? Key)> AccessAsync(IServiceProvider services, SystemSetting settings, IDataProtectionProvider protection, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var indexers = await db.Indexers.AsNoTracking().Where(i => i.Kind == IndexerKind.AnnasArchive && i.IsEnabled).OrderBy(i => i.Priority).ToListAsync(ct);
        var domain = settings.AnnasArchiveDomain;
        string? key = null;
        foreach (var indexer in indexers)
        {
            if (Uri.TryCreate(indexer.Url, UriKind.Absolute, out var uri))
            {
                domain = uri.Host;
            }

            if (indexer.ApiKeyProtected is { Length: > 0 } secret)
            {
                try
                {
                    key = protection.CreateProtector("MatDown.Indexers").Unprotect(secret);
                    break;
                }
                catch (System.Security.Cryptography.CryptographicException)
                {
                    // a key of other data protection keys: as if there were none
                }
            }
        }

        return (string.IsNullOrWhiteSpace(domain) ? "annas-archive.org" : domain.Trim(), key);
    }

    /// <summary>The fast download API of members: a direct address, or null when the answer has none.</summary>
    public static async Task<string?> FastDownloadAsync(HttpClient http, string domain, string md5, string key, CancellationToken ct)
    {
        var url = $"https://{domain}/dyn/api/fast_download.json?md5={md5}&key={Uri.EscapeDataString(key)}";
        try
        {
            using var response = await http.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("download_url", out var link) && link.ValueKind == JsonValueKind.String && link.GetString() is { Length: > 0 } direct)
            {
                return direct;
            }

            var error = json.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
            throw new DownloadException(Text.T("Downloads.Error.AnnaFast", error ?? ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (HttpRequestException ex)
        {
            throw new DownloadException(Text.T("Downloads.Error.AnnaFast", ex.Message), retry: true, ex);
        }
        catch (JsonException ex)
        {
            throw new DownloadException(Text.T("Downloads.Error.AnnaFast", "JSON"), inner: ex);
        }
    }

    /// <summary>The direct addresses the mirror pages link for an MD5 (a page that fails is skipped).</summary>
    private static async Task<List<(string Url, string Via)>> MirrorLinksAsync(HttpClient http, string md5, JobContext context, CancellationToken ct)
    {
        var links = new List<(string, string)>();
        foreach (var template in MirrorPages)
        {
            var page = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, md5);
            var host = new Uri(page).Host;
            try
            {
                using var response = await http.GetAsync(page, ct);
                if (!response.IsSuccessStatusCode)
                {
                    context.Log("download", $"{host}: HTTP {(int)response.StatusCode}");
                    continue;
                }

                var html = await response.Content.ReadAsStringAsync(ct);
                links.AddRange(ParseMirror(page, html).Select(u => (u, host)));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                context.Log("download", $"{host}: {ex.Message}");
            }
        }

        return links;
    }

    /// <summary>The download links of a mirror page (libgen.li: <c>get.php?md5=…&amp;key=…</c>; library.lol: the GET link).</summary>
    public static IEnumerable<string> ParseMirror(string pageUrl, string html)
    {
        var page = new Uri(pageUrl);
        foreach (Match m in LibgenLiRegex().Matches(html))
        {
            yield return new Uri(page, WebUtility.HtmlDecode(m.Groups[1].Value)).ToString();
        }

        foreach (Match m in LibraryLolRegex().Matches(html))
        {
            yield return WebUtility.HtmlDecode(m.Groups[1].Value);
        }
    }
}
