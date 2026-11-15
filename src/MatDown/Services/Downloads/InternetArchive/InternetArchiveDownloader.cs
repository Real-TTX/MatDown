using System.Text.Json;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Downloads.Http;

namespace MatDown.Services.Downloads.InternetArchive;

/// <summary>A file of an item of the Internet Archive (<c>https://archive.org/metadata/{id}</c>).</summary>
public sealed record ArchiveFile(string Name, string Source, long Size, string? Format);

/// <summary>An item of the Internet Archive: its title, creator, year, media type and files.</summary>
public sealed record ArchiveItem(string Identifier, string? Title, string? Creator, string? Year, string? MediaType, IReadOnlyList<ArchiveFile> Files);

/// <summary>
/// Downloads an item of the Internet Archive: the files chosen when it was added (<c>SourceDetail</c>: <c>{"files":["a.pdf"]}</c>), else the original files of the item
/// without the files the archive makes itself (metadata, thumbnails, torrents, derived formats). The title, creator and year become values of the naming scheme.
/// </summary>
public sealed class InternetArchiveDownloader(IHttpClientFactory clients) : IDownloader
{
    public DownloadKind Kind => DownloadKind.InternetArchive;

    public async Task<DownloadResult> RunAsync(JobContext context)
    {
        var http = clients.CreateClient("downloads");
        context.Progress.Stage = DownloadStatus.Fetching;
        context.Progress.Detail = Text.T("Downloads.Detail.ArchiveMetadata");
        var item = await LoadAsync(http, context.Source, context.Cancellation);
        var wanted = Chosen(context.SourceDetail);
        var files = wanted.Count > 0
            ? item.Files.Where(f => wanted.Contains(f.Name)).ToList()
            : DefaultFiles(item.Files);
        if (files.Count == 0)
        {
            throw new DownloadException(Text.T("Downloads.Error.ArchiveEmpty", context.Source));
        }

        context.Progress.SetTotal(files.Sum(f => f.Size));
        context.Progress.Stage = DownloadStatus.Downloading;
        context.Log("download", Text.T("Downloads.Log.ArchiveFiles", files.Count, Ui.Bytes(files.Sum(f => f.Size))));
        var done = 0L;
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            context.Progress.Detail = Text.T("Downloads.Detail.FileOf", i + 1, files.Count);

            // files of an item may lie in folders: the folders are kept (cleaned part by part)
            var parts = file.Name.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(FileNames.Clean).ToList();
            if (parts.Count == 0 || parts.Any(p => p is null))
            {
                continue;
            }

            var folder = Path.Combine([context.WorkFolder, .. parts.Take(parts.Count - 1)!]);
            Directory.CreateDirectory(folder);
            var url = $"https://archive.org/download/{Uri.EscapeDataString(item.Identifier)}/{string.Join('/', file.Name.Split('/').Select(Uri.EscapeDataString))}";
            var before = context.Progress.Downloaded;
            var fetched = await HttpFetcher.FetchAsync(http, url, folder, parts[^1], parts[^1]!, context, countTotal: false);
            done += fetched.Size;

            // a file that was there already counts as downloaded
            if (context.Progress.Downloaded == before)
            {
                context.Progress.Add(fetched.Size);
            }
        }

        var metadata = new Dictionary<string, string> { ["Id"] = item.Identifier };
        if (item.Creator is { Length: > 0 } creator)
        {
            metadata["Author"] = creator;
        }

        if (item.Year is { Length: >= 4 } year)
        {
            metadata["Year"] = year[..4];
        }

        if (item.Title is { Length: > 0 } title)
        {
            metadata["Title"] = title;
        }

        var main = files.OrderByDescending(f => f.Size).First();
        metadata["Format"] = Path.GetExtension(main.Name).TrimStart('.').ToLowerInvariant();
        return new DownloadResult(Name: item.Title, Metadata: metadata);
    }

    /// <summary>Reads the item (its metadata and files).</summary>
    public static async Task<ArchiveItem> LoadAsync(HttpClient http, string identifier, CancellationToken ct)
    {
        JsonDocument json;
        try
        {
            using var response = await http.GetAsync($"https://archive.org/metadata/{Uri.EscapeDataString(identifier)}", ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new DownloadException(Text.T("Downloads.Error.Status", (int)response.StatusCode), retry: (int)response.StatusCode >= 500);
            }

            json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        }
        catch (HttpRequestException ex)
        {
            throw new DownloadException(Text.T("Downloads.Error.Network", ex.Message), retry: true, ex);
        }
        catch (JsonException ex)
        {
            throw new DownloadException(Text.T("Downloads.Error.ArchiveMissing", identifier), inner: ex);
        }

        using (json)
        {
            return Parse(identifier, json.RootElement);
        }
    }

    /// <summary>The item of an answer of the metadata API (an empty answer <c>{}</c> = no such item).</summary>
    public static ArchiveItem Parse(string identifier, JsonElement root)
    {
        if (!root.TryGetProperty("files", out var filesElement) || filesElement.ValueKind != JsonValueKind.Array)
        {
            throw new DownloadException(Localization.Text.T("Downloads.Error.ArchiveMissing", identifier));
        }

        static string? Value(JsonElement parent, string name)
        {
            if (!parent.TryGetProperty(name, out var value))
            {
                return null;
            }

            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Array => value.EnumerateArray().FirstOrDefault().ToString(),
                JsonValueKind.Number => value.ToString(),
                _ => null,
            };
        }

        var files = filesElement.EnumerateArray()
            .Select(f => new ArchiveFile(Value(f, "name") ?? string.Empty, Value(f, "source") ?? string.Empty,
                long.TryParse(Value(f, "size"), out var size) ? size : 0, Value(f, "format")))
            .Where(f => f.Name.Length > 0)
            .ToList();
        var meta = root.TryGetProperty("metadata", out var m) ? m : default;
        return meta.ValueKind == JsonValueKind.Object
            ? new ArchiveItem(identifier, Value(meta, "title"), Value(meta, "creator"), Value(meta, "date") ?? Value(meta, "year"), Value(meta, "mediatype"), files)
            : new ArchiveItem(identifier, null, null, null, null, files);
    }

    /// <summary>The files a download of the whole item takes: the originals, without what the archive makes for itself.</summary>
    public static List<ArchiveFile> DefaultFiles(IReadOnlyList<ArchiveFile> files)
    {
        static bool Own(ArchiveFile f)
            => f.Name.EndsWith("_meta.xml", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith("_files.xml", StringComparison.OrdinalIgnoreCase)
               || f.Name.EndsWith("_meta.sqlite", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith("_reviews.xml", StringComparison.OrdinalIgnoreCase)
               || f.Name.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) || f.Name.StartsWith("__ia_thumb", StringComparison.OrdinalIgnoreCase)
               || f.Format is "Metadata" or "Item Tile" or "Thumbnail" or "Archive BitTorrent" or "JSON";

        var originals = files.Where(f => f.Source == "original" && !Own(f)).ToList();
        return originals.Count > 0 ? originals : files.Where(f => !Own(f)).ToList();
    }

    private static HashSet<string> Chosen(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return [];
        }

        try
        {
            using var json = JsonDocument.Parse(detail);
            return json.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array
                ? files.EnumerateArray().Select(f => f.GetString()).OfType<string>().ToHashSet(StringComparer.Ordinal)
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
