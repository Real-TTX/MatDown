using System.IO.Compression;
using MatDown.Data;
using MatDown.Localization;


namespace MatDown.Services.Locations;

/// <summary>What a zip download takes: the open location, the entries chosen and the name of the zip file.</summary>
public sealed record LocationZip(LocationContext Context, IReadOnlyList<LocationEntry> Roots, string Name);

public static partial class LocationService
{
    /// <summary>At most this many entries go into one unpacked zip file (a guard against a zip bomb of tiny files).</summary>
    public const int MaxZipEntries = 100_000;

    // ---- move and copy ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Moves or copies entries into a folder of the same or of another location. Inside one location a move is a rename on the server (an SMB server without a fixed
    /// share copies between shares); between locations the bytes are streamed through MatDown and, for a move, the source is deleted when everything arrived –
    /// exactly what was copied: what changed or was added meanwhile stays there, and the person is told.
    /// A name that is taken in the target gets a number ("name (2).ext"). Copying needs Viewer on the source, moving Editor; the target needs Editor.
    /// </summary>
    public static async Task<Outcome<int>> TransferAsync(AppDbContext db, LocationConnections connections, long userId, long sourceId, IReadOnlyList<string> paths, long targetId,
        string? targetPath, bool move, CancellationToken ct = default)
    {
        var source = await OpenAsync(db, connections, userId, sourceId, move ? AccessRole.Editor : AccessRole.Viewer, ct);
        var target = sourceId == targetId && source is { CanEdit: true } ? source : await OpenAsync(db, connections, userId, targetId, AccessRole.Editor, ct);
        if (source is null || target is null)
        {
            return Outcome<int>.Denied();
        }

        var same = sourceId == targetId;
        return await Guard(connections, target, async () =>
        {
            var folder = PathGuard.Check(targetPath);
            if (folder.Length > 0 && await target.Provider.GetAsync(folder, ct) is not { IsFolder: true })
            {
                throw new LocationException(LocationError.NotFound);
            }

            var count = 0;
            var kept = false;
            foreach (var path in Distinct(paths))
            {
                ct.ThrowIfCancellationRequested();
                var entry = await source.Provider.GetAsync(path, ct) ?? throw new LocationException(LocationError.NotFound);
                if (path.Length == 0)
                {
                    throw new LocationException(LocationError.InvalidPath);
                }

                if (same && entry.IsFolder && PathGuard.IsSameOrBelow(folder, path))
                {
                    throw new LocationException(LocationError.InsideItself);
                }

                if (same && move && (PathGuard.Parent(path) ?? string.Empty) == folder)
                {
                    continue; // already there
                }

                var destination = await FreeNameAsync(target.Provider, folder, entry.Name, ct);
                if (same && move && source.Provider.CanMove(path, destination))
                {
                    await source.Provider.MoveAsync(path, destination, overwrite: false, ct);
                }
                else if (same && !move && await source.Provider.TryCopyAsync(path, destination, ct))
                {
                    // the server copied it itself
                }
                else
                {
                    kept |= !await CarryAsync(source.Provider, entry, target.Provider, destination, move, ct);
                }

                var where = (same ? string.Empty : target.Location.Name) + PathGuard.Display(destination);
                await LogAsync(db, userId, source, move ? "move" : "copy", path, "→ " + where, ct);
                count++;
            }

            return kept ? throw new LocationException(LocationError.Worded, Text.T("Locations.Error.SourceKept")) : count;
        });
    }

    /// <summary>
    /// Copies an entry to another provider and, for a move, deletes at the source what was copied; false when something of it stays there. What is to be copied is settled
    /// before the first byte: the target may lie inside the source (another location on the same disk).
    /// </summary>
    internal static async Task<bool> CarryAsync(ILocationProvider from, LocationEntry entry, ILocationProvider to, string destination, bool move, CancellationToken ct)
    {
        var tree = await ReadTreeAsync(from, move ? await ItselfAsync(from, entry, ct) : entry, ct);
        await CopyAsync(from, tree, to, destination, ct);
        return !move || await RemoveTakenAsync(from, tree, await ListByNameAsync(from, PathGuard.Parent(entry.Path) ?? string.Empty, ct), ct);
    }

    /// <summary>An entry with what is in it, as it was before the first byte was copied (links to folders are not followed).</summary>
    private sealed record Tree(LocationEntry Entry, IReadOnlyList<Tree> Children);

    /// <summary>Copies a file or a folder with everything in it from one provider to another (links are not followed).</summary>
    internal static async Task CopyTreeAsync(ILocationProvider from, LocationEntry entry, ILocationProvider to, string destination, CancellationToken ct)
        => await CopyAsync(from, await ReadTreeAsync(from, entry, ct), to, destination, ct);

    private static async Task<Tree> ReadTreeAsync(ILocationProvider from, LocationEntry entry, CancellationToken ct)
    {
        var children = new List<Tree>();
        if (entry.IsFolder)
        {
            foreach (var child in await from.ListAsync(entry.Path, ct))
            {
                ct.ThrowIfCancellationRequested();
                // of a link a list often does not tell what it points to: only the one to a file that is there is copied (as that file)
                var whole = child.IsLink
                    ? !child.IsFolder && await from.GetAsync(child.Path, ct) is { IsFolder: false }
                    : !child.IsFolder || !await from.IsHiddenLinkAsync(child.Path, alone: false, ct);
                if (whole)
                {
                    children.Add(await ReadTreeAsync(from, child, ct));
                }
            }
        }

        return new Tree(entry, children);
    }

    /// <summary>For a path many servers describe what a link points to; that it is one only the list of its folder tells.</summary>
    private static async Task<LocationEntry> ItselfAsync(ILocationProvider from, LocationEntry entry, CancellationToken ct)
        => (await from.ListAsync(PathGuard.Parent(entry.Path) ?? string.Empty, ct)).FirstOrDefault(e => e.Name == entry.Name) is { } listed
            ? listed with { IsFolder = entry.IsFolder, IsLink = listed.IsLink || (entry.IsFolder && await from.IsHiddenLinkAsync(entry.Path, alone: true, ct)) }
            : entry;

    /// <summary>
    /// Deletes at the source exactly what was copied: the files that are still as they were, then the folders, from the inside out and only when they are empty. False when
    /// something stays, because it changed, was added, is a link that was not copied or cannot be deleted.
    /// </summary>
    private static async Task<bool> RemoveTakenAsync(ILocationProvider from, Tree tree, ILookup<string, LocationEntry> siblings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var entry = tree.Entry;
        if (siblings[entry.Name].FirstOrDefault() is not { } now)
        {
            return true; // somebody else deleted it
        }

        try
        {
            if (entry.IsFolder && !entry.IsLink)
            {
                var inside = await ListByNameAsync(from, entry.Path, ct);
                var gone = true;
                foreach (var child in tree.Children)
                {
                    gone &= await RemoveTakenAsync(from, child, inside, ct);
                }

                return await from.DeleteEmptyFolderAsync(entry.Path, ct) && gone;
            }

            // a link goes itself, what it points to stays
            if (now.IsLink != entry.IsLink || (!entry.IsLink && (now.IsFolder || now.Size != entry.Size || now.Modified != entry.Modified)))
            {
                return false;
            }

            await from.DeleteAsync(entry.Path, ct);
            return true;
        }
        catch (LocationException ex) when (ex.Code is not (LocationError.Unreachable or LocationError.Timeout))
        {
            // this one stays (somebody has it open, no right); that says nothing about the others
            return false;
        }
    }

    private static async Task<ILookup<string, LocationEntry>> ListByNameAsync(ILocationProvider from, string path, CancellationToken ct)
        => (await from.ListAsync(path, ct)).ToLookup(e => e.Name);

    private static async Task CopyAsync(ILocationProvider from, Tree tree, ILocationProvider to, string destination, CancellationToken ct)
    {
        var entry = tree.Entry;
        ct.ThrowIfCancellationRequested();
        if (!entry.IsFolder)
        {
            await using var input = await from.OpenReadAsync(entry.Path, 0, ct);

            // the size of a link is that of its text on some servers
            await SafeWriteAsync(to, destination, input, entry.IsLink ? null : entry.Size, overwrite: false, ct);
            return;
        }

        try
        {
            await to.CreateFolderAsync(destination, ct);
        }
        catch (LocationException ex) when (ex.Code == LocationError.Conflict)
        {
            // the folder is there: the content goes into it
        }

        foreach (var child in tree.Children)
        {
            var target = child.Entry.IsFolder ? PathGuard.Combine(destination, child.Entry.Name) : await FreeNameAsync(to, destination, child.Entry.Name, ct);
            await CopyAsync(from, child, to, target, ct);
        }
    }

    // ---- zip ----------------------------------------------------------------------------------------------------------------------

    /// <summary>Checks a zip download before the first byte goes out: the right, the entries and the name of the file.</summary>
    public static async Task<Outcome<LocationZip>> PrepareZipAsync(AppDbContext db, LocationConnections connections, long userId, long locationId, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var context = await OpenAsync(db, connections, userId, locationId, ct: ct);
        if (context is null || paths.Count == 0)
        {
            return Outcome<LocationZip>.Denied();
        }

        return await Guard(connections, context, async () =>
        {
            var roots = new List<LocationEntry>();
            foreach (var path in Distinct(paths))
            {
                roots.Add(path.Length == 0
                    ? new LocationEntry(context.Location.Name, string.Empty, true, 0, DateTime.UtcNow)
                    : await context.Provider.GetAsync(path, ct) ?? throw new LocationException(LocationError.NotFound));
            }

            var name = roots.Count == 1 ? (roots[0].IsFolder ? roots[0].Name : Path.GetFileNameWithoutExtension(roots[0].Name)) + ".zip"
                : context.Location.Name + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmm", System.Globalization.CultureInfo.InvariantCulture) + ".zip";
            await LogAsync(db, userId, context, "download", roots.Count == 1 ? roots[0].Path : PathGuard.Parent(roots[0].Path) ?? string.Empty, "zip", ct);
            return new LocationZip(context, roots, name);
        });
    }

    /// <summary>
    /// Streams the zip into <paramref name="output"/> (the response): nothing is held in memory or in a temporary file. The zip format writes the header of an
    /// entry synchronously when the next one starts: those small writes are collected (64 KB) and the caller allows synchronous writes for this response.
    /// </summary>
    public static async Task WriteZipAsync(LocationZip zip, Stream output, CancellationToken ct)
    {
        var buffered = new BufferedStream(output, 64 * 1024);
        await using (var archive = await ZipArchive.CreateAsync(buffered, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct))
        {
            foreach (var root in zip.Roots)
            {
                await AddToZipAsync(zip.Context.Provider, archive, root, root.Name.Length == 0 ? zip.Context.Location.Name : root.Name, ct);
            }
        }

        // the response is not ours to close: only what is collected goes out
        await buffered.FlushAsync(ct);
    }

    private static async Task AddToZipAsync(ILocationProvider provider, ZipArchive archive, LocationEntry entry, string name, CancellationToken ct)
    {
        if (entry.IsFolder)
        {
            archive.CreateEntry(name + "/");
            foreach (var child in await provider.ListAsync(entry.Path, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (!(child.IsLink && child.IsFolder))
                {
                    await AddToZipAsync(provider, archive, child, name + "/" + child.Name, ct);
                }
            }

            return;
        }

        // pictures, films, music and archives are compressed already: they are only stored
        var level = FileTypes.CategoryOf(entry.Name) is "image" or "video" or "audio" or "archive" ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
        var item = archive.CreateEntry(name, level);
        if (entry.Modified.Year is >= 1980 and < 2108)
        {
            item.LastWriteTime = entry.Modified;
        }

        await using var target = await item.OpenAsync(ct);
        await using var input = await provider.OpenReadAsync(entry.Path, 0, ct);
        await input.CopyToAsync(target, 81920, ct);
    }

    /// <summary>Unpacks a zip file into a new folder next to it (named like the zip file); answers the path of the folder.</summary>
    public static async Task<Outcome<string>> UnzipAsync(AppDbContext db, LocationConnections connections, long userId, long locationId, string? path, CancellationToken ct = default)
    {
        var context = await OpenAsync(db, connections, userId, locationId, AccessRole.Editor, ct);
        if (context is null)
        {
            return Outcome<string>.Denied();
        }

        return await Guard(connections, context, async () =>
        {
            var normalized = PathGuard.Check(path);
            var entry = await context.Provider.GetAsync(normalized, ct);
            if (entry is not { IsFolder: false } || !entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                throw new LocationException(LocationError.NotFound);
            }

            // a zip file is read from its end: a stream of a server that cannot seek goes into a temporary file first
            await using var source = await context.Provider.OpenReadAsync(normalized, 0, ct);
            Stream readable = source;
            FileStream? temp = null;
            if (!source.CanSeek)
            {
                temp = new FileStream(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".unzip"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
                    FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                await source.CopyToAsync(temp, 81920, ct);
                temp.Position = 0;
                readable = temp;
            }

            await using (temp)
            {
                ZipArchive archive;
                try
                {
                    archive = await ZipArchive.CreateAsync(readable, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, ct);
                }
                catch (InvalidDataException)
                {
                    throw new LocationException(LocationError.Worded, Text.T("Locations.Error.ZipBroken"));
                }

                await using (archive)
                {
                    if (archive.Entries.Count > MaxZipEntries)
                    {
                        throw new LocationException(LocationError.TooLarge);
                    }

                    var total = archive.Entries.Sum(e => e.Length);
                    var space = await context.Provider.SpaceAsync(ct);
                    if (space is not null && total > space.Free)
                    {
                        throw new LocationException(LocationError.TooLarge);
                    }

                    var folder = await FreeNameAsync(context.Provider, PathGuard.Parent(normalized) ?? string.Empty, Path.GetFileNameWithoutExtension(entry.Name), ct);
                    await context.Provider.CreateFolderAsync(folder, ct);
                    var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in archive.Entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        var parts = item.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length == 0 || parts.Any(p => p is "." or ".."))
                        {
                            continue; // never outside the new folder (zip slip)
                        }

                        var clean = parts.Select(FileNames.Clean).ToList();
                        if (clean.Any(p => p is null))
                        {
                            continue;
                        }

                        var target = PathGuard.Combine(folder, string.Join('/', clean!));
                        if (item.FullName.EndsWith('/') || item.FullName.EndsWith('\\'))
                        {
                            if (await context.Provider.GetAsync(target, ct) is null)
                            {
                                await context.Provider.CreateFolderAsync(target, ct);
                            }

                            continue;
                        }

                        // two entries of the same name (or that differ only in what was cleaned): the second gets a number, it never replaces the first
                        if (!written.Add(target))
                        {
                            target = await FreeNameAsync(context.Provider, PathGuard.Parent(target) ?? string.Empty, PathGuard.NameOf(target), ct);
                        }

                        await using var input = await item.OpenAsync(ct);
                        await SafeWriteAsync(context.Provider, target, input, item.Length, overwrite: false, ct);
                    }

                    await LogAsync(db, userId, context, "unzip", normalized, "→ " + PathGuard.Display(folder), ct);
                    return folder;
                }
            }
        });
    }
}
