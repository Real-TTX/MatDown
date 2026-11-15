using System.Globalization;
using System.Text.Json;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Tools;
using Microsoft.AspNetCore.DataProtection;

namespace MatDown.Services.Downloads.YouTube;

/// <summary>
/// Downloads a video, a playlist or a channel with yt-dlp (YouTube and every site it knows): the best video and audio merged by ffmpeg (or the format of the
/// settings), subtitles and metadata embedded, an info file read for the naming scheme (title, channel, upload date, id) and removed afterwards. yt-dlp downloads
/// itself, so the speed limit is its <c>--limit-rate</c> (the limit in force divided among the running downloads). Its progress comes as one line per update of a
/// template of our own; a playlist counts its videos.
/// </summary>
public sealed class YtDlpDownloader(DownloadFolders folders, IDataProtectionProvider protection) : IDownloader
{
    private const string Marker = "[md]";

    public DownloadKind Kind => DownloadKind.YouTube;

    public async Task<DownloadResult> RunAsync(JobContext context)
    {
        var ct = context.Cancellation;
        var settings = context.Settings;
        var args = new List<string>
        {
            "--newline",
            "--no-color",
            "--ignore-config",
            "--no-mtime",
            "--write-info-json",
            "--embed-metadata",
            "--embed-chapters",
            "--retries", Math.Max(1, settings.Retries).ToString(CultureInfo.InvariantCulture),
            "--paths", context.WorkFolder,
            "--output", "%(title).180B [%(id)s].%(ext)s",
            "--progress-template", $"download:{Marker} %(progress.downloaded_bytes)s %(progress.total_bytes)s %(progress.total_bytes_estimate)s %(info.playlist_index)s %(info.n_entries)s %(info.id)s",
            "--format", string.IsNullOrWhiteSpace(settings.YtDlpFormat) ? "bv*+ba/b" : settings.YtDlpFormat,
        };

        if (!string.IsNullOrWhiteSpace(settings.YtDlpMergeFormat))
        {
            args.AddRange(["--merge-output-format", settings.YtDlpMergeFormat]);
        }

        if (!string.IsNullOrWhiteSpace(settings.YtDlpSubtitles))
        {
            args.AddRange(["--write-subs", "--embed-subs", "--sub-langs", settings.YtDlpSubtitles]);
        }

        if (context.Limiter.BytesPerSecond > 0)
        {
            args.AddRange(["--limit-rate", Math.Max(16 * 1024, context.Limiter.BytesPerSecond).ToString(CultureInfo.InvariantCulture)]);
        }

        // only the videos a subscription asked for, never the whole channel again
        if (Detail(context.SourceDetail, "items") is { Length: > 0 } items)
        {
            args.AddRange(["--playlist-items", items]);
        }

        var cookies = WriteCookies(context, settings);
        if (cookies is not null)
        {
            args.AddRange(["--cookies", cookies]);
        }

        args.Add("--");
        args.Add(context.Source);

        var tracker = new Tracker(context.Progress);
        context.Progress.Stage = DownloadStatus.Downloading;
        ProcessResult result;
        try
        {
            result = await ProcessRunner.RunAsync(ToolPaths.YtDlp(folders), args, line => OnLine(line, tracker, context), context.WorkFolder, ct);
        }
        catch (ToolMissingException ex)
        {
            throw new DownloadException(Text.T("Downloads.Error.YtDlpMissing"), inner: ex);
        }
        finally
        {
            if (cookies is not null)
            {
                DownloadService.TryDeleteFile(cookies);
            }
        }

        if (!result.Ok)
        {
            var error = result.Tail.LastOrDefault(l => l.StartsWith("ERROR", StringComparison.Ordinal)) ?? result.Text();
            throw new DownloadException(Text.T("Downloads.Error.YtDlp", error.Replace("ERROR: ", string.Empty, StringComparison.Ordinal)), retry: error.Contains("HTTP Error 5", StringComparison.Ordinal));
        }

        return ReadInfo(context);
    }

    private static void OnLine(string line, Tracker tracker, JobContext context)
    {
        if (line.StartsWith(Marker, StringComparison.Ordinal))
        {
            var parts = line[Marker.Length..].Trim().Split(' ');
            if (parts.Length >= 6)
            {
                tracker.Update(Number(parts[0]), Number(parts[1]) ?? Number(parts[2]), Number(parts[3]), Number(parts[4]), parts[5]);
            }

            return;
        }

        if (line.StartsWith("[Merger]", StringComparison.Ordinal) || line.StartsWith("[VideoConvertor]", StringComparison.Ordinal))
        {
            context.Progress.Detail = Text.T("Downloads.Detail.Merging");
        }
        else if (line.StartsWith("ERROR", StringComparison.Ordinal) || line.StartsWith("WARNING", StringComparison.Ordinal))
        {
            context.Log("yt-dlp", line.Length > 300 ? line[..300] : line);
        }
    }

    private static long? Number(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? (long)value : null;

    /// <summary>The values of the info files for the naming scheme; the info files go (they are not part of the library).</summary>
    private static DownloadResult ReadInfo(JobContext context)
    {
        var infos = Directory.EnumerateFiles(context.WorkFolder, "*.info.json", SearchOption.AllDirectories).ToList();
        Dictionary<string, string> metadata = [];
        string? name = null;
        var videos = 0;
        foreach (var file in infos)
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(file));
                var root = json.RootElement;
                var type = Str(root, "_type");
                if (type is "playlist")
                {
                    name ??= Str(root, "title");
                    metadata.TryAdd("Channel", Str(root, "channel") ?? Str(root, "uploader") ?? string.Empty);
                    continue;
                }

                videos++;
                if (videos == 1)
                {
                    metadata["Title"] = Str(root, "title") ?? string.Empty;
                    metadata["Channel"] = Str(root, "channel") ?? Str(root, "uploader") ?? string.Empty;
                    metadata["Id"] = Str(root, "id") ?? string.Empty;
                    metadata["Format"] = Str(root, "ext") ?? string.Empty;
                    if (Str(root, "upload_date") is { Length: 8 } date)
                    {
                        metadata["UploadDate"] = $"{date[..4]}-{date[4..6]}-{date[6..]}";
                        metadata["Year"] = date[..4];
                    }

                    name ??= metadata["Title"];
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                context.Log("yt-dlp", ex.Message);
            }
            finally
            {
                DownloadService.TryDeleteFile(file);
            }
        }

        // several videos: the values of one video would name every file the same way
        if (videos > 1)
        {
            metadata.Remove("Title");
            metadata.Remove("Id");
            metadata.Remove("UploadDate");
        }

        context.Log("download", Text.T("Downloads.Log.Videos", Math.Max(1, videos)));
        return new DownloadResult(Name: string.IsNullOrWhiteSpace(name) ? null : name, Metadata: metadata.Where(kv => kv.Value.Length > 0).ToDictionary());
    }

    private static string? Str(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Detail(string? detail, string key)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(detail);
            return json.RootElement.TryGetProperty(key, out var v) ? v.ToString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The cookies of the settings in a file of the work folder (hidden, removed after the run); null when there are none.</summary>
    private string? WriteCookies(JobContext context, SystemSetting settings)
    {
        if (string.IsNullOrEmpty(settings.YtDlpCookiesProtected))
        {
            return null;
        }

        try
        {
            var text = protection.CreateProtector("MatDown.Downloader").Unprotect(settings.YtDlpCookiesProtected);
            var path = Path.Combine(context.WorkFolder, ".matdown-cookies.txt");
            File.WriteAllText(path, text);
            return path;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    /// <summary>
    /// Turns the lines of yt-dlp into one progress: it downloads stream after stream (video, audio, the next video of a playlist), each from zero; the bytes of the
    /// streams before are added, and the total is what is known so far plus an estimate for the videos still to come.
    /// </summary>
    private sealed class Tracker(JobProgress progress)
    {
        private long _before;
        private long _lastDownloaded;
        private long _lastTotal;
        private string? _lastId;

        public void Update(long? downloaded, long? total, long? index, long? count, string id)
        {
            var now = downloaded ?? 0;
            if (now < _lastDownloaded || (_lastId is not null && id != _lastId))
            {
                _before += Math.Max(_lastTotal, _lastDownloaded);
                _lastTotal = 0;
            }

            _lastDownloaded = now;
            _lastId = id;
            if (total is > 0)
            {
                _lastTotal = total.Value;
            }

            var known = _before + Math.Max(_lastTotal, now);
            var remaining = index is > 0 && count is > 0 && count > index ? (count.Value - index.Value) * Math.Max(_lastTotal, now) : 0;
            progress.SetTotal(known + remaining);
            progress.SetDownloaded(_before + now);
            if (count is > 1 && index is > 0)
            {
                progress.Detail = Text.T("Downloads.Detail.VideoOf", index, count);
            }
        }
    }
}
