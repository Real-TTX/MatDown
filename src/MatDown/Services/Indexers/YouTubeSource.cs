using System.Globalization;
using System.Text.Json;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Downloads;
using MatDown.Services.Tools;

namespace MatDown.Services.Indexers;

/// <summary>
/// YouTube through yt-dlp: <c>ytsearchN:query</c> as a flat list (one call, no page of a video is opened). A release is a video; its address is what the
/// downloader gets. yt-dlp is part of the Docker image (a newer copy may lie in <c>/data/tools</c>).
/// </summary>
public sealed class YouTubeSource(DownloadFolders folders) : ISearchSource
{
    public IndexerKind Kind => IndexerKind.YouTube;

    public async Task<IReadOnlyList<ReleaseInfo>> SearchAsync(Indexer indexer, string? apiKey, SearchQuery query, CancellationToken ct)
    {
        var text = (query.Text ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (text.Length == 0)
        {
            return [];
        }

        var count = Math.Clamp(query.Limit, 1, 50);
        var result = await RunAsync(indexer, ["--flat-playlist", "-J", "--no-warnings", "--ignore-config", $"ytsearch{count}:{text}"], ct);
        return Parse(string.Join('\n', result), indexer);
    }

    public async Task<IndexerTest> TestAsync(Indexer indexer, string? apiKey, CancellationToken ct)
    {
        try
        {
            var lines = await RunAsync(indexer, ["--version"], ct);
            return new IndexerTest(true, Text.T("Indexers.Test.YouTubeOk", lines.LastOrDefault()?.Trim() ?? "?"));
        }
        catch (IndexerException ex)
        {
            return new IndexerTest(false, ex.Message);
        }
    }

    /// <summary>Runs yt-dlp and answers what it wrote on stdout (stderr is only kept for the message of a failure).</summary>
    private async Task<IReadOnlyList<string>> RunAsync(Indexer indexer, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var output = new List<string>();
        ProcessResult result;
        try
        {
            result = await ProcessRunner.RunAsync(ToolPaths.YtDlp(folders), arguments, line =>
            {
                lock (output)
                {
                    output.Add(line);
                }
            }, ct: ct);
        }
        catch (ToolMissingException ex)
        {
            throw new IndexerException(Text.T("Search.Error.YtDlpMissing"), ex);
        }

        if (!result.Ok)
        {
            throw new IndexerException(Text.T("Search.Error.YtDlp", indexer.Name, result.Text(2)));
        }

        lock (output)
        {
            return output.ToList();
        }
    }

    /// <summary>Reads the JSON of a flat search (lines that are not JSON, like warnings, are skipped).</summary>
    public static IReadOnlyList<ReleaseInfo> Parse(string output, Indexer indexer)
    {
        var start = output.IndexOf('{', StringComparison.Ordinal);
        if (start < 0)
        {
            return [];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(output[start..]);
        }
        catch (JsonException ex)
        {
            throw new IndexerException(Text.T("Search.Error.Format", indexer.Name), ex);
        }

        using (document)
        {
            var root = document.RootElement;
            var entries = root.TryGetProperty("entries", out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToList() : [root];
            var releases = new List<ReleaseInfo>();
            foreach (var entry in entries)
            {
                var id = Str(entry, "id");
                var title = Str(entry, "title");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var url = Str(entry, "webpage_url") ?? Str(entry, "url");
                if (url is null || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    url = "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(id);
                }

                releases.Add(new ReleaseInfo
                {
                    IndexerId = indexer.Id,
                    IndexerName = indexer.Name,
                    IndexerKind = IndexerKind.YouTube,
                    IndexerPriority = indexer.Priority,
                    DownloadKind = DownloadKind.YouTube,
                    Title = title,
                    Source = url,
                    InfoUrl = url,
                    Author = Str(entry, "channel") ?? Str(entry, "uploader"),
                    Duration = Number(entry, "duration") is { } d ? (int)d : null,
                    Grabs = Number(entry, "view_count") is { } v ? (int)Math.Min(v, int.MaxValue) : null,
                    PublishDate = DateOf(entry),
                    Year = DateOf(entry)?.Year,
                    CoverUrl = Thumbnail(entry, id),
                });
            }

            return releases;
        }
    }

    private static DateTime? DateOf(JsonElement entry)
    {
        if (Number(entry, "timestamp") is { } ts)
        {
            return DateTimeOffset.FromUnixTimeSeconds((long)ts).UtcDateTime;
        }

        return DateTime.TryParseExact(Str(entry, "upload_date"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? date : null;
    }

    /// <summary>The largest thumbnail, else the default thumbnail of a YouTube id.</summary>
    private static string? Thumbnail(JsonElement entry, string id)
    {
        if (entry.TryGetProperty("thumbnails", out var thumbs) && thumbs.ValueKind == JsonValueKind.Array)
        {
            var best = thumbs.EnumerateArray()
                .Select(t => (Url: Str(t, "url"), Width: Number(t, "width") ?? 0))
                .Where(t => t.Url is not null && t.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(t => t.Width).Select(t => t.Url).FirstOrDefault();
            if (best is not null)
            {
                return best;
            }
        }

        return Str(entry, "ie_key") is null or "Youtube" ? $"https://i.ytimg.com/vi/{Uri.EscapeDataString(id)}/hqdefault.jpg" : null;
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
