using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Library;
using MatDown.Services.Locations;
using MatDown.Services.Ranking;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Downloads;

/// <summary>Where a finished download went: the folder (in the storage, or in the complete folder of the data volume), the storage and a line for people.</summary>
public sealed record ImportResult(string Path, long? LocationId, string Display, IReadOnlyList<string> Files);

/// <summary>
/// The last step of a download: its files are named by the naming scheme of its category and moved into the category's storage (a folder of the server or a NAS
/// over SMB, SFTP, FTP, WebDAV), or into the complete folder of the data volume when the category has no storage. The largest file is the main file: it gets the
/// file template, and files that share its name (subtitles, .nfo) follow it. A library item that the download was for gets its files and becomes available.
/// </summary>
public static class Importer
{
    /// <summary>Names of files that are never imported: work files of the downloaders and par2 leftovers.</summary>
    private static bool IsJunk(string name)
        => name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".matdown-part", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".matdown", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".1", StringComparison.Ordinal) && name.Contains(".par2", StringComparison.OrdinalIgnoreCase);

    public static async Task<ImportResult> ImportAsync(IServiceProvider services, DownloadJob job, JobContext context, DownloadResult result, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var folders = services.GetRequiredService<DownloadFolders>();
        var category = job.CategoryId is { } cid ? await db.Categories.Include(c => c.StorageLocation).FirstOrDefaultAsync(c => c.Id == cid, ct) : null;
        var scheme = category?.NamingSchemeId is { } sid ? await db.NamingSchemes.FirstOrDefaultAsync(s => s.Id == sid, ct) : null;
        var item = job.LibraryItemId is { } iid ? await db.LibraryItems.FirstOrDefaultAsync(i => i.Id == iid, ct) : null;

        var work = context.WorkFolder;
        var files = Directory.Exists(work)
            ? Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories).Where(f => !IsJunk(Path.GetFileName(f))).ToList()
            : [];
        if (files.Count == 0)
        {
            throw new DownloadException(Text.T("Downloads.Error.NoFiles"));
        }

        var mediaType = category?.MediaType ?? item?.MediaType;
        var parsed = ReleaseParser.Parse(job.ReleaseTitle ?? job.Name, mediaType);
        var indexer = job.IndexerId is { } xid ? await db.Indexers.IgnoreQueryFilters().Where(i => i.Id == xid).Select(i => i.Name).FirstOrDefaultAsync(ct) : null;
        var values = Values(job, item, parsed, result.Metadata, category, indexer);

        // the folder: the category's folder, then the folder of the scheme (no scheme: a folder named after the download, like SABnzbd)
        var baseFolder = string.Join('/', (category?.Folder ?? string.Empty).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => NamingEngine.CleanPart(p)).Where(p => !string.IsNullOrEmpty(p)));
        var ownFolder = scheme is null
            ? NamingEngine.CleanPart(job.Name) ?? job.Token.ToString("N")
            : NamingEngine.FolderPath(scheme.FolderTemplate, values, scheme.SpaceReplacement, scheme.InvalidReplacement);
        var folder = string.Join('/', new[] { baseFolder, ownFolder }.Where(p => !string.IsNullOrEmpty(p)));

        // the names: the main file (the largest) gets the file template; files with its name follow it
        var main = files.OrderByDescending(f => new FileInfo(f).Length).First();
        var mainStem = Path.GetFileNameWithoutExtension(main);
        var newStem = scheme is null ? null : NamingEngine.FileName(scheme.FileTemplate, values, scheme.SpaceReplacement, scheme.InvalidReplacement);
        var plan = files.Select(f =>
        {
            var relative = Path.GetRelativePath(work, f).Replace('\\', '/');
            var name = Path.GetFileName(relative);
            var dir = Path.GetDirectoryName(relative)?.Replace('\\', '/') ?? string.Empty;
            if (newStem is not null && name.StartsWith(mainStem, StringComparison.Ordinal))
            {
                name = newStem + name[mainStem.Length..];
                dir = string.Empty; // a renamed file sits at the top of the folder
            }

            var cleanDir = string.Join('/', dir.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => NamingEngine.CleanPart(p)).Where(p => !string.IsNullOrEmpty(p)));
            var target = string.Join('/', new[] { folder, cleanDir, NamingEngine.CleanPart(name) ?? "file" }.Where(p => !string.IsNullOrEmpty(p)));
            return (Source: f, Target: target, Size: new FileInfo(f).Length, IsMain: f == main);
        }).ToList();

        var progress = context.Progress;
        var written = new List<string>();
        string display;
        long? locationId = null;
        if (category?.StorageLocation is { IsActive: true } location)
        {
            var connections = services.GetRequiredService<LocationConnections>();
            var provider = connections.Create(location);
            locationId = location.Id;
            try
            {
                var created = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < plan.Count; i++)
                {
                    var (source, target, size, _) = plan[i];
                    progress.Detail = Text.T("Downloads.Detail.Moving", i + 1, plan.Count);
                    progress.StageShare = plan.Count == 0 ? null : (double)i / plan.Count;
                    await EnsureFoldersAsync(provider, PathGuard.Parent(target), created, ct);
                    await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await LocationService.SafeWriteAsync(provider, PathGuard.Check(target), input, size, overwrite: true, ct);
                    written.Add(target);
                    context.Log("move", $"{Path.GetFileName(source)} → {location.Name}:/{target}");
                }

                connections.Seen(location.Id, true);
            }
            catch (LocationException ex)
            {
                connections.Seen(location.Id, false);
                throw new DownloadException(Text.T("Downloads.Error.Storage", location.Name, LocationErrors.Message(ex)), retry: true, ex);
            }

            display = $"{location.Name}: /{folder}";
        }
        else
        {
            var root = Path.GetFullPath(Path.Combine(folders.Complete, folder.Replace('/', Path.DirectorySeparatorChar)));
            if (!root.StartsWith(folders.Complete, StringComparison.Ordinal))
            {
                throw new DownloadException(Text.T("Downloads.Error.NoFiles"));
            }

            for (var i = 0; i < plan.Count; i++)
            {
                var (source, target, _, _) = plan[i];
                progress.Detail = Text.T("Downloads.Detail.Moving", i + 1, plan.Count);
                var full = Path.Combine(folders.Complete, target.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.Move(source, full, overwrite: true);
                written.Add(target);
            }

            display = $"/downloads/complete/{folder}";
        }

        if (item is not null)
        {
            foreach (var (_, target, size, isMain) in plan)
            {
                if (!isMain && size < 1024 * 1024)
                {
                    continue; // subtitles, covers and .nfo are not files of the library
                }

                db.LibraryFiles.Add(new LibraryFile
                {
                    LibraryItemId = item.Id,
                    StorageLocationId = locationId,
                    Path = target,
                    Size = size,
                    Quality = job.Quality ?? parsed.Quality,
                    ReleaseTitle = job.ReleaseTitle ?? job.Name,
                    Score = job.Score ?? 0,
                    SourceId = result.Metadata?.GetValueOrDefault("Id"),
                    JobId = job.Id,
                });
            }

            if (item.Status is LibraryStatus.Wanted or LibraryStatus.Downloading && item.SubscriptionUrl is null)
            {
                item.Status = LibraryStatus.Available;
            }
            else if (item.SubscriptionUrl is not null && item.Status != LibraryStatus.Ignored)
            {
                item.Status = LibraryStatus.Available;
            }

            await db.SaveChangesAsync(CancellationToken.None);
        }

        return new ImportResult(folder, locationId, display, written);
    }

    /// <summary>The values of the tokens of a download (<see cref="NamingEngine.Tokens"/>).</summary>
    public static Dictionary<string, string?> Values(DownloadJob job, LibraryItem? item, ParsedRelease parsed, IReadOnlyDictionary<string, string>? metadata, Category? category,
        string? indexer)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = job.Name,
            ["OriginalName"] = job.ReleaseTitle ?? job.Name,
            ["ReleaseTitle"] = job.ReleaseTitle ?? job.Name,
            ["Title"] = item?.Title ?? (string.IsNullOrWhiteSpace(parsed.Title) ? job.Name : parsed.Title),
            ["Year"] = (item?.Year ?? parsed.Year)?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Author"] = item?.Creator,
            ["Creator"] = item?.Creator,
            ["Series"] = item?.Series,
            ["SeriesIndex"] = item?.SeriesIndex,
            ["Isbn"] = item?.Isbn,
            ["Language"] = item?.Language ?? parsed.Languages.FirstOrDefault(),
            ["Season"] = parsed.Season?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Episode"] = parsed.Episode?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Quality"] = job.Quality ?? parsed.Quality,
            ["Source"] = parsed.Source,
            ["Codec"] = parsed.Codec,
            ["Audio"] = parsed.Audio,
            ["Hdr"] = parsed.Hdr,
            ["Group"] = parsed.Group,
            ["Category"] = category?.Name,
            ["Indexer"] = indexer,
        };

        // what the downloader knows wins where the library has nothing (the title and channel of a video, the author of a book)
        foreach (var (key, value) in metadata ?? new Dictionary<string, string>())
        {
            if (!values.TryGetValue(key, out var existing) || string.IsNullOrWhiteSpace(existing) || key is "Channel" or "UploadDate" or "Id" or "Format" or "Publisher")
            {
                values[key] = value;
            }
        }

        if (string.IsNullOrWhiteSpace(values.GetValueOrDefault("Author")) && values.GetValueOrDefault("Channel") is { } channel)
        {
            values["Author"] = channel;
            values["Creator"] ??= channel;
        }

        return values;
    }

    private static async Task EnsureFoldersAsync(ILocationProvider provider, string? folder, HashSet<string> created, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(folder) || created.Contains(folder))
        {
            return;
        }

        var path = string.Empty;
        foreach (var part in folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path = path.Length == 0 ? part : path + "/" + part;
            if (created.Contains(path))
            {
                continue;
            }

            if (await provider.GetAsync(path, ct) is null)
            {
                await provider.CreateFolderAsync(path, ct);
            }

            created.Add(path);
        }
    }

    /// <summary>Deletes the files a finished download imported (the list of its library files, or its folder in the complete folder).</summary>
    public static async Task DeleteAsync(IServiceProvider services, DownloadJob job, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var folders = services.GetRequiredService<DownloadFolders>();
        if (string.IsNullOrEmpty(job.StoragePath))
        {
            return;
        }

        if (job.StorageLocationId is { } locationId)
        {
            var location = await db.StorageLocations.FirstOrDefaultAsync(l => l.Id == locationId, ct);
            if (location is null || location.IsReadOnly)
            {
                return;
            }

            var provider = services.GetRequiredService<LocationConnections>().Create(location);
            var path = PathGuard.Check(job.StoragePath);
            if (path.Length > 0 && await provider.GetAsync(path, ct) is not null)
            {
                await provider.DeleteAsync(path, ct);
            }
        }
        else
        {
            var full = Path.GetFullPath(Path.Combine(folders.Complete, job.StoragePath.Replace('/', Path.DirectorySeparatorChar)));
            if (full.StartsWith(folders.Complete + Path.DirectorySeparatorChar, StringComparison.Ordinal) && Directory.Exists(full))
            {
                Directory.Delete(full, recursive: true);
            }
        }

        await db.LibraryFiles.Where(f => f.JobId == job.Id).ExecuteDeleteAsync(ct);
    }
}
