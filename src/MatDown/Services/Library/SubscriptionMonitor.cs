using System.Text.Json;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using MatDown.Services.Downloads;
using MatDown.Services.Locations;
using MatDown.Services.Tools;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Library;

/// <summary>An entry of a channel or playlist: its id, title, address and (when yt-dlp knows it) its date.</summary>
public sealed record SubscriptionEntry(string Id, string Title, string Url, DateTime? Date);

/// <summary>
/// The subscriptions (like a "channel archive" of a media server): every <see cref="SystemSetting.SubscriptionCheckHours"/> the newest entries of each monitored
/// channel or playlist are listed with yt-dlp (flat, quick), and the ones that are new – not downloaded, not in the queue, not older than the days of the item – become
/// downloads of the item. A subscription that keeps only the newest files removes the oldest ones from its storage.
/// </summary>
public sealed class SubscriptionMonitor(IServiceScopeFactory scopes, ILogger<SubscriptionMonitor> logger) : BackgroundService
{
    /// <summary>How many of the newest entries are looked at per check.</summary>
    public const int Newest = 25;

    /// <summary>The first check of a subscription without a date for its entries takes only this many (never the whole channel).</summary>
    public const int FirstCheckWithoutDates = 3;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "The check of the subscriptions failed; it tries again later.");
                }

                await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // the app stops
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var settings = await DownloadService.SettingsAsync(db, ct);
        if (settings.SubscriptionCheckHours <= 0)
        {
            return;
        }

        var due = DateTime.UtcNow.AddHours(-settings.SubscriptionCheckHours);
        var ids = await db.LibraryItems.Where(i => i.Monitored && i.SubscriptionUrl != null && (i.SubscriptionCheckedDate == null || i.SubscriptionCheckedDate < due))
            .OrderBy(i => i.SubscriptionCheckedDate ?? DateTime.MinValue).Select(i => i.Id).Take(20).ToListAsync(ct);
        foreach (var id in ids)
        {
            var result = await CheckAsync(services, Actor.System("subscription"), id, ct);
            if (!result.Ok && result.Error is { } error)
            {
                logger.LogInformation("Subscription {Id}: {Error}", id, error);
            }
        }
    }

    /// <summary>Checks one subscription now: answers how many downloads were added. Used by the round and by "Check now" of the library.</summary>
    public static async Task<Outcome<int>> CheckAsync(IServiceProvider services, Actor actor, long itemId, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var item = await db.LibraryItems.FirstOrDefaultAsync(i => i.Id == itemId && i.SubscriptionUrl != null, ct);
        if (item is null || !actor.CanWrite)
        {
            return Outcome<int>.Denied();
        }

        var folders = services.GetRequiredService<DownloadFolders>();
        IReadOnlyList<SubscriptionEntry> entries;
        try
        {
            entries = await ListAsync(folders, item.SubscriptionUrl!, ct);
        }
        catch (ToolMissingException)
        {
            return Outcome<int>.Fail(Text.T("Downloads.Error.YtDlpMissing"));
        }
        catch (DownloadException ex)
        {
            item.SubscriptionCheckedDate = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Outcome<int>.Fail(ex.Message);
        }

        var firstCheck = item.SubscriptionCheckedDate is null;
        item.SubscriptionCheckedDate = DateTime.UtcNow;
        var known = (await db.LibraryFiles.Where(f => f.LibraryItemId == item.Id && f.SourceId != null).Select(f => f.SourceId!).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var queued = await db.DownloadJobs.Where(j => j.LibraryItemId == item.Id && j.Status != DownloadStatus.Failed).Select(j => j.Source).ToListAsync(ct);
        var limit = item.SubscriptionMaxAgeDays > 0 ? DateTime.UtcNow.AddDays(-item.SubscriptionMaxAgeDays) : DateTime.MinValue;
        var fresh = entries
            .Where(e => !known.Contains(e.Id) && !queued.Any(s => s.Contains(e.Id, StringComparison.Ordinal)))
            .Where(e => e.Date is null || e.Date >= limit)
            .ToList();
        if (firstCheck && entries.All(e => e.Date is null))
        {
            fresh = fresh.Take(FirstCheckWithoutDates).ToList();
        }

        if (item.SubscriptionUrl is { } url && entries.Count == 0)
        {
            await db.SaveChangesAsync(ct);
            return Outcome<int>.Success(0);
        }

        var manager = services.GetRequiredService<DownloadManager>();
        var protection = services.GetRequiredService<IDataProtectionProvider>();
        var categoryId = item.CategoryId ?? await db.Categories.Where(c => c.MediaType == MediaType.Video).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct);
        var added = 0;
        foreach (var entry in fresh.AsEnumerable().Reverse())
        {
            var result = await DownloadService.AddAsync(db, manager, folders, protection, actor, new AddDownload(entry.Url)
            {
                Kind = DownloadKind.YouTube,
                Name = entry.Title,
                CategoryId = categoryId,
                LibraryItemId = item.Id,
                ReleaseTitle = entry.Title,
            }, ct);
            if (result.Ok)
            {
                added++;
            }
        }

        if (added > 0)
        {
            item.Status = item.Status == LibraryStatus.Ignored ? item.Status : LibraryStatus.Downloading;
            ActivityLog.Add(db, actor.UserId, "subscription", item.Title, Text.T("Library.Subscription.Added", added));
        }

        await db.SaveChangesAsync(ct);
        await TrimAsync(services, item, ct);
        return Outcome<int>.Success(added);
    }

    /// <summary>The newest entries of a channel or playlist (yt-dlp, flat: no download, no details of each video).</summary>
    public static async Task<IReadOnlyList<SubscriptionEntry>> ListAsync(DownloadFolders folders, string url, CancellationToken ct)
    {
        var output = new System.Text.StringBuilder();
        var result = await ProcessRunner.RunAsync(ToolPaths.YtDlp(folders),
            ["--flat-playlist", "-J", "--no-warnings", "--ignore-config", "--playlist-end", Newest.ToString(System.Globalization.CultureInfo.InvariantCulture),
             "--extractor-args", "youtubetab:approximate_date", "--", url],
            line => output.AppendLine(line), ct: ct);
        if (!result.Ok)
        {
            throw new DownloadException(Text.T("Downloads.Error.YtDlp", result.Text(2)));
        }

        return Parse(output.ToString());
    }

    /// <summary>The entries of the JSON of <c>yt-dlp --flat-playlist -J</c> (a channel nests its tabs as playlists: their entries are taken too).</summary>
    public static IReadOnlyList<SubscriptionEntry> Parse(string json)
    {
        var start = json.IndexOf('{', StringComparison.Ordinal);
        if (start < 0)
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json[start..]);
            var list = new List<SubscriptionEntry>();
            Collect(doc.RootElement, list, 0);
            return list.DistinctBy(e => e.Id).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void Collect(JsonElement node, List<SubscriptionEntry> list, int depth)
    {
        if (depth > 3 || !node.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var type = Str(entry, "_type");
            if (type == "playlist" || entry.TryGetProperty("entries", out _))
            {
                Collect(entry, list, depth + 1);
                continue;
            }

            var id = Str(entry, "id");
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            var url = Str(entry, "webpage_url") ?? Str(entry, "url") ?? $"https://www.youtube.com/watch?v={id}";
            if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                url = $"https://www.youtube.com/watch?v={id}";
            }

            DateTime? date = null;
            if (entry.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.Number)
            {
                date = DateTimeOffset.FromUnixTimeSeconds(ts.GetInt64()).UtcDateTime;
            }
            else if (Str(entry, "upload_date") is { Length: 8 } d
                     && DateTime.TryParseExact(d, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                date = parsed;
            }

            list.Add(new SubscriptionEntry(id, Str(entry, "title") ?? id, url, date));
        }
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A subscription that keeps only the newest files: the oldest beyond the count are deleted from their storage and from the library.</summary>
    private static async Task TrimAsync(IServiceProvider services, LibraryItem item, CancellationToken ct)
    {
        if (item.SubscriptionKeepCount <= 0)
        {
            return;
        }

        var db = services.GetRequiredService<AppDbContext>();
        var files = await db.LibraryFiles.Where(f => f.LibraryItemId == item.Id).OrderByDescending(f => f.CreateDate).ToListAsync(ct);
        var old = files.Skip(item.SubscriptionKeepCount).ToList();
        if (old.Count == 0)
        {
            return;
        }

        var folders = services.GetRequiredService<DownloadFolders>();
        var connections = services.GetRequiredService<LocationConnections>();
        foreach (var file in old)
        {
            try
            {
                if (file.StorageLocationId is { } locationId && await db.StorageLocations.FirstOrDefaultAsync(l => l.Id == locationId, ct) is { IsReadOnly: false } location)
                {
                    var provider = connections.Create(location);
                    var path = PathGuard.Check(file.Path);
                    if (await provider.GetAsync(path, ct) is not null)
                    {
                        await provider.DeleteAsync(path, ct);
                    }
                }
                else if (file.StorageLocationId is null)
                {
                    var full = Path.GetFullPath(Path.Combine(folders.Complete, file.Path.Replace('/', Path.DirectorySeparatorChar)));
                    if (full.StartsWith(folders.Complete + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(full))
                    {
                        File.Delete(full);
                    }
                }

                db.LibraryFiles.Remove(file);
            }
            catch (Exception ex) when (ex is LocationException or IOException or UnauthorizedAccessException)
            {
                // the next check tries again
            }
        }

        await db.SaveChangesAsync(ct);
    }
}
