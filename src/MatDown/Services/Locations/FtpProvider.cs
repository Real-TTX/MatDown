using System.Net.Sockets;
using FluentFTP;
using FluentFTP.Exceptions;
using MatDown.Data;

namespace MatDown.Services.Locations;

/// <summary>
/// A folder on an FTP or FTPS server (FluentFTP, explicit TLS). Data connections are passive (EPSV: only the port comes back, which works behind NAT and in Docker).
/// The connections come from a pool. An empty folder of the location is the folder the account starts in.
/// </summary>
public sealed class FtpProvider(LocationSettings settings, ConnectionPool<AsyncFtpClient> pool) : ILocationProvider
{
    public const int DefaultPort = 21;

    private readonly string _base = PathGuard.RemoteBase(settings.RootPath);

    /// <summary>No folder given: the folder the account starts in (an explicit "/" is the top of the server).</summary>
    private readonly bool _useHome = string.IsNullOrWhiteSpace(settings.RootPath);

    public LocationKind Kind => LocationKind.Ftp;

    public bool HasPermissions => true;

    private int Port => settings.Port is > 0 and < 65536 ? settings.Port.Value : DefaultPort;

    private string Key => ConnectionPool<AsyncFtpClient>.KeyOf("ftp", settings.Host, Port.ToString(System.Globalization.CultureInfo.InvariantCulture), settings.Username, settings.Password,
        settings.UseTls.ToString(), settings.AcceptAnyCertificate.ToString());

    public Task CheckAsync(CancellationToken ct) => Run(async (c, home) =>
    {
        if (!await c.DirectoryExists(Remote(home, string.Empty), ct))
        {
            throw new LocationException(LocationError.NotFound);
        }
    }, ct);

    public Task<IReadOnlyList<LocationEntry>> ListAsync(string path, CancellationToken ct) => Run<IReadOnlyList<LocationEntry>>(async (c, home) =>
    {
        var normalized = PathGuard.Check(path);
        var folder = await LookIntoAsync(c, Remote(home, normalized), ct) ?? throw new LocationException(LocationError.NotFound);
        return folder.Entries.Select(i => ToEntry(i, PathGuard.Combine(normalized, ListedName(i)))).ToList();
    }, ct);

    public Task<LocationEntry?> GetAsync(string path, CancellationToken ct) => Run(async (c, home) =>
    {
        var normalized = PathGuard.Check(path);
        var remote = Remote(home, normalized);
        if (normalized.Length == 0 || await c.DirectoryExists(remote, ct))
        {
            return (LocationEntry?)new LocationEntry(PathGuard.NameOf(normalized), normalized, true, 0, await ModifiedAsync(c, remote, ct));
        }

        if (!await c.FileExists(remote, ct))
        {
            return null;
        }

        var size = await c.GetFileSize(remote, -1, ct);
        var name = PathGuard.NameOf(normalized);
        return new LocationEntry(name, normalized, false, Math.Max(0, size), await ModifiedAsync(c, remote, ct), name.StartsWith('.'));
    }, ct);

    public async Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct)
    {
        var lease = await ConnectAsync(ct);
        try
        {
            var home = await HomeAsync(lease.Client, ct);
            var remote = Remote(home, PathGuard.Check(path));
            var stream = await Map(async () =>
            {
                if (!await lease.Client.FileExists(remote, ct))
                {
                    throw new LocationException(LocationError.NotFound);
                }

                return await lease.Client.OpenRead(remote, FtpDataType.Binary, offset, 0L, ct);
            }, lease);
            return new FtpReadStream(stream, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct) => Run(async (c, home) =>
    {
        var normalized = PathGuard.Check(path);
        var remote = Remote(home, normalized);
        if (await c.DirectoryExists(remote, ct) || (!overwrite && await c.FileExists(remote, ct)))
        {
            throw new LocationException(LocationError.Conflict);
        }

        var parent = PathGuard.Parent(normalized);
        if (!string.IsNullOrEmpty(parent))
        {
            await EnsureFolderAsync(c, Remote(home, parent), ct);
        }

        var status = await c.UploadStream(content, remote, overwrite ? FtpRemoteExists.Overwrite : FtpRemoteExists.Skip, createRemoteDir: false, progress: null, token: ct);
        if (status == FtpStatus.Failed)
        {
            throw new LocationException(LocationError.Remote, "The upload failed.");
        }

        if (status == FtpStatus.Skipped)
        {
            throw new LocationException(LocationError.Conflict);
        }
    }, ct);

    public Task CreateFolderAsync(string path, CancellationToken ct) => Run(async (c, home) =>
    {
        var remote = Remote(home, PathGuard.Check(path));
        if (await c.DirectoryExists(remote, ct) || await c.FileExists(remote, ct))
        {
            throw new LocationException(LocationError.Conflict);
        }

        if (!await c.CreateDirectory(remote, true, ct))
        {
            throw new LocationException(LocationError.Remote, "The folder was not created.");
        }
    }, ct);

    public Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct) => Run(async (c, home) =>
    {
        if (PathGuard.Normalize(from).Length == 0)
        {
            throw new LocationException(LocationError.InvalidPath);
        }

        var source = Remote(home, PathGuard.Check(from));
        var targetPath = PathGuard.Check(to);
        var target = Remote(home, targetPath);
        var isFolder = await c.DirectoryExists(source, ct);
        if (!isFolder && !await c.FileExists(source, ct))
        {
            throw new LocationException(LocationError.NotFound);
        }

        var caseOnly = string.Equals(source, target, StringComparison.OrdinalIgnoreCase) && source != target;
        if (!caseOnly && (await c.DirectoryExists(target, ct) || await c.FileExists(target, ct)))
        {
            if (!overwrite || isFolder || await c.DirectoryExists(target, ct))
            {
                throw new LocationException(LocationError.Conflict);
            }

            // many servers replace the file themselves, in one step
            if (!(await RenameAsync(c, source, target, ct)).Success)
            {
                await ReplaceAsync(c, source, target);
            }

            return;
        }

        var parent = PathGuard.Parent(targetPath);
        if (!string.IsNullOrEmpty(parent))
        {
            await EnsureFolderAsync(c, Remote(home, parent), ct);
        }

        Ensure(await RenameAsync(c, source, target, ct));
    }, ct);

    /// <summary>
    /// For servers that do not rename onto a taken name: the old file steps aside and comes back when the new one does not get its place; it is never deleted first.
    /// This cannot be cancelled: in between there is nothing at the target.
    /// </summary>
    private static async Task ReplaceAsync(AsyncFtpClient c, string source, string target)
    {
        var aside = $"{ParentOf(target).TrimEnd('/')}/.{Guid.NewGuid():N}.matdown-old";
        Ensure(await RenameAsync(c, target, aside, CancellationToken.None));
        try
        {
            Ensure(await RenameAsync(c, source, target, CancellationToken.None));
        }
        catch
        {
            // when the target is there after all, only the answer got lost
            if (!await c.FileExists(target))
            {
                Ensure(await RenameAsync(c, aside, target, CancellationToken.None));
                throw;
            }
        }

        // the new file is in place: an old one that stays under its hidden name is no failure of the move
        await CommandAsync(c, "DELE", aside, CancellationToken.None);
    }

    /// <summary>Makes a folder with the folders above it; another upload into the same new folder may make it at the same moment (then it is just there).</summary>
    private static async Task EnsureFolderAsync(AsyncFtpClient c, string remote, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (await c.DirectoryExists(remote, ct))
            {
                return;
            }

            try
            {
                if (await c.CreateDirectory(remote, true, ct))
                {
                    return;
                }
            }
            catch (FtpCommandException) when (attempt < 2)
            {
                // made meanwhile (550 exists): look again
            }

            if (attempt >= 2)
            {
                throw new LocationException(LocationError.Remote, "The folder was not created.");
            }
        }
    }

    public Task DeleteAsync(string path, CancellationToken ct) => Run(async (c, home) =>
    {
        var normalized = PathGuard.Check(path);
        if (normalized.Length == 0)
        {
            throw new LocationException(LocationError.InvalidPath);
        }

        var remote = Remote(home, normalized);
        if (await RemoveAsync(c, remote, ct) is not { } refusal)
        {
            return;
        }

        var (entry, parents) = await FindAsync(c, remote, ct);
        if (entry is null && !await c.DirectoryExists(remote, ct) && !await c.FileExists(remote, ct))
        {
            throw new LocationException(LocationError.NotFound);
        }

        await RemoveFolderAsync(c, remote, entry, parents, refusal, ct);
    }, ct);

    public Task<bool> DeleteEmptyFolderAsync(string path, CancellationToken ct) => Run(async (c, home) =>
    {
        var normalized = PathGuard.Check(path);
        if (normalized.Length == 0)
        {
            throw new LocationException(LocationError.InvalidPath);
        }

        var remote = Remote(home, normalized);
        var refusal = await CommandAsync(c, "RMD", remote, ct);
        if (refusal.Success)
        {
            return true;
        }

        if (await LookIntoAsync(c, remote, ct) is { Entries.Count: > 0 })
        {
            return false;
        }

        Ensure(refusal);
        return true;
    }, ct);

    /// <summary>
    /// Deletes the entry itself, never something in it: DELE a file or a link, RMD an empty folder. On Windows DELE refuses the link to a folder too, and nothing tells it
    /// apart there; RMD removes it without touching what it points to. Null when it is gone, else the refusal.
    /// </summary>
    private static async Task<FtpReply?> RemoveAsync(AsyncFtpClient c, string path, CancellationToken ct)
    {
        var refusal = await CommandAsync(c, "DELE", path, ct);
        return refusal.Success || (await CommandAsync(c, "RMD", path, ct)).Success ? null : refusal;
    }

    /// <summary>
    /// Deletes a folder with everything in it after it did not let itself be deleted. It is entered only when it really is a folder, else the refusal stands. Two signs give
    /// a link away: a list names it so, or one stands somewhere else after entering it.
    /// </summary>
    private static async Task RemoveFolderAsync(AsyncFtpClient c, string path, FtpListItem? listed, List<string> parents, FtpReply refusal, CancellationToken ct)
    {
        if (listed?.Type != FtpObjectType.Directory || await LookIntoAsync(c, path, ct) is not { } folder
            || !parents.Any(parent => folder.Places.Contains($"{parent}/{PathGuard.NameOf(path)}")))
        {
            Ensure(refusal);
            return;
        }

        foreach (var child in folder.Entries)
        {
            var childPath = $"{path}/{ListedName(child)}";
            if (await RemoveAsync(c, childPath, ct) is { } answer)
            {
                await RemoveFolderAsync(c, childPath, child, folder.Places, answer, ct);
            }
        }

        Ensure(await CommandAsync(c, "RMD", path, ct));
    }

    // ---- commands -----------------------------------------------------------------------------------------------------------------

    private static string ParentOf(string remote) => remote.LastIndexOf('/') is > 0 and var cut ? remote[..cut] : "/";

    /// <summary>A command with exactly this path: the calls of FluentFTP cut spaces at its end and would hit another entry.</summary>
    private static Task<FtpReply> CommandAsync(AsyncFtpClient c, string command, string path, CancellationToken ct)
        => path.AsSpan().ContainsAny('\r', '\n') ? throw new LocationException(LocationError.InvalidName) : c.Execute($"{command} {path}", ct);

    /// <summary>A refusal of an entry that is there: never "not found".</summary>
    private static void Ensure(FtpReply reply)
    {
        if (!reply.Success)
        {
            throw new LocationException(reply.Code is "550" or "553" or "450" ? LocationError.AccessDenied : LocationError.Remote, $"{reply.Code} {reply.ErrorMessage}".Trim());
        }
    }

    /// <summary>Renames and answers what the server says to the new name; when it refuses the old one already, that is an error.</summary>
    private static async Task<FtpReply> RenameAsync(AsyncFtpClient c, string from, string to, CancellationToken ct)
    {
        Ensure(await CommandAsync(c, "RNFR", from, ct));
        return await CommandAsync(c, "RNTO", to, ct);
    }

    /// <summary>
    /// Enters a folder and tells where one stands there and what is in it. Null when the path cannot be entered. The list is taken from inside: a path after LIST many
    /// servers read as a pattern.
    /// </summary>
    private static async Task<(List<string> Places, List<FtpListItem> Entries)?> LookIntoAsync(AsyncFtpClient c, string path, CancellationToken ct)
    {
        var before = await c.GetWorkingDirectory(ct);
        if (!(await CommandAsync(c, "CWD", path, ct)).Success)
        {
            return null;
        }

        try
        {
            var places = PlacesOf(await c.Execute("PWD", ct));
            var entries = await ListHereAsync(c, path, FtpListOption.Auto, ct);
            if (c.HasFeature(FtpCapability.MLST))
            {
                // MLSD names a link like what it points to, or not at all, on many servers: only LIST shows it
                foreach (var link in (await ListHereAsync(c, path, FtpListOption.ForceList, ct)).Where(i => i.Type == FtpObjectType.Link))
                {
                    MarkLink(entries, link);
                }
            }

            return (places, entries);
        }
        finally
        {
            // the connection must not stay in a folder that is deleted next
            if (c.IsConnected)
            {
                await CommandAsync(c, "CWD", before, CancellationToken.None);
            }
        }
    }

    private static async Task<List<FtpListItem>> ListHereAsync(AsyncFtpClient c, string path, FtpListOption kind, CancellationToken ct)
    {
        var items = await c.GetListing(path, kind | FtpListOption.AllFiles | FtpListOption.NoPath, ct);
        if (items.Length == 0)
        {
            // not every server knows "-a"
            items = await c.GetListing(path, kind | FtpListOption.NoPath, ct);
        }

        return items.Where(i => i.Name is not ("." or "..")).ToList();
    }

    /// <summary>Carries a link of LIST over to the entries of MLSD; what it points to stays known. The whole line is searched: a group with a space shifts the name.</summary>
    private static void MarkLink(List<FtpListItem> entries, FtpListItem link)
    {
        if (entries.Where(e => link.Input.Contains($" {e.Name} -> ", StringComparison.Ordinal)).MaxBy(e => e.Name.Length) is not { } same)
        {
            entries.Add(link);
        }
        else if (same.Type != FtpObjectType.Link)
        {
            same.LinkObject = new FtpListItem { Type = same.Type };
            same.Type = FtpObjectType.Link;
        }
    }

    /// <summary>The folder of an answer to PWD without a slash at its end. A quotation mark in a name is doubled there, on some servers not: every reading that is possible.</summary>
    private static List<string> PlacesOf(FtpReply reply)
    {
        var message = reply.Message ?? string.Empty;
        var start = message.IndexOf('"') + 1;
        return System.Text.RegularExpressions.Regex.Matches(message, "\"(?= |$)")
            .Where(end => end.Index >= start)
            .Select(end => message[start..end.Index].TrimEnd('/'))
            .SelectMany(place => new[] { place, place.Replace("\"\"", "\"", StringComparison.Ordinal) })
            .ToList();
    }

    /// <summary>The entry as the folder above lists it (a link stays a link there), and where that folder really is.</summary>
    private static async Task<(FtpListItem? Entry, List<string> Parents)> FindAsync(AsyncFtpClient c, string remote, CancellationToken ct)
    {
        var folder = await LookIntoAsync(c, ParentOf(remote), ct);
        return (folder?.Entries.FirstOrDefault(i => ListedName(i) == PathGuard.NameOf(remote)), folder?.Places ?? []);
    }

    /// <summary>The name with the spaces at its edges: the parser of LIST cuts them, and the name of another entry would be left.</summary>
    private static string ListedName(FtpListItem item)
    {
        if (item.Input is not { } line || item.Type == FtpObjectType.Link || !line.TrimEnd().EndsWith(item.Name, StringComparison.Ordinal))
        {
            return item.Name;
        }

        // exactly one space stands before the name in a Unix listing (only that one knows permissions); every other belongs to it
        var start = line.TrimEnd().Length - item.Name.Length;
        var leading = item.RawPermissions is null ? 0 : Math.Max(0, start - line[..start].TrimEnd(' ').Length - 1);
        return line[(start - leading)..];
    }

    /// <summary>
    /// A file to read; it holds its connection until disposed. A server that gives up in the middle closes the data connection just as after the last byte: whether that
    /// was everything, only the length and its last answer tell. Without them half a file would pass for the whole one.
    /// </summary>
    private sealed class FtpReadStream(Stream inner, ConnectionPool<AsyncFtpClient>.Lease lease) : Stream
    {
        private Task? _end;
        private bool _closed;

        public override bool CanRead => !_closed;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        private bool IsComplete => inner.Length > 0 && inner.Position >= inner.Length;

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            if (read == 0 && buffer.Length > 0)
            {
                await (_end ??= EndAsync(cancellationToken));
            }

            return read;
        }

        private async Task EndAsync(CancellationToken ct)
        {
            if (inner.Position < inner.Length)
            {
                throw new LocationException(LocationError.Unreachable, $"The transfer ended after {inner.Position} of {inner.Length} bytes.");
            }

            // close first: with TLS some servers wait for the end of this side before they answer
            await inner.DisposeAsync();
            FtpReply reply;
            try
            {
                reply = await lease.Client.GetReply(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (IsComplete)
                {
                    // a router forgets the silent connection during a long transfer; nothing was missing
                    lease.Broken = true;
                    return;
                }

                throw new LocationException(LocationError.Unreachable, ex.Message, ex);
            }

            if (reply.Type != FtpResponseType.PositiveCompletion)
            {
                throw new LocationException(LocationError.Remote, $"{reply.Code} {reply.ErrorMessage}");
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            await CloseAsync();
            GC.SuppressFinalize(this);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CloseAsync().GetAwaiter().GetResult();
            }

            base.Dispose(disposing);
        }

        private async Task CloseAsync()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            try
            {
                await inner.DisposeAsync();
                if (_end is null ? !IsComplete : !_end.IsCompletedSuccessfully)
                {
                    // who stops earlier waits for no answer; because it may still come, the connection is of no use then
                    lease.Broken = true;
                    lease.Client.Config.DisconnectWithQuit = false;
                }
            }
            finally
            {
                lease.Dispose();
            }
        }
    }

    /// <summary>FTP has no way to ask for the space.</summary>
    public Task<LocationSpace?> SpaceAsync(CancellationToken ct) => Task.FromResult<LocationSpace?>(null);

    /// <summary>Only when the server sends a Unix listing (the rwx bits); otherwise null and the dialog leaves the part out.</summary>
    public Task<LocationPermissions?> PermissionsAsync(string path, CancellationToken ct) => Run(async (c, home) =>
    {
        var normalized = PathGuard.Check(path);
        var remote = Remote(home, normalized);
        FtpListItem? item;
        if (normalized.Length == 0)
        {
            item = null;
        }
        else
        {
            var parent = Remote(home, PathGuard.Parent(normalized) ?? string.Empty);
            var name = PathGuard.NameOf(normalized);
            item = (await c.GetListing(parent, FtpListOption.AllFiles, ct)).FirstOrDefault(i => i.Name == name) ?? await c.GetObjectInfo(remote, false, ct);
        }

        if (item is null || item.Chmod <= 0)
        {
            return (LocationPermissions?)null;
        }

        return new LocationPermissions(Convert.ToInt32(item.Chmod.ToString(System.Globalization.CultureInfo.InvariantCulture), 8) & LocationPermissions.Mask,
            string.IsNullOrWhiteSpace(item.RawOwner) ? null : item.RawOwner, string.IsNullOrWhiteSpace(item.RawGroup) ? null : item.RawGroup);
    }, ct);

    public Task SetPermissionsAsync(string path, int mode, CancellationToken ct) => Run(async (c, home) =>
    {
        var remote = Remote(home, PathGuard.Check(path));
        if (!await c.FileExists(remote, ct) && !await c.DirectoryExists(remote, ct))
        {
            throw new LocationException(LocationError.NotFound);
        }

        try
        {
            // SITE CHMOD takes the octal digits: 755
            await c.Chmod(remote, int.Parse(LocationPermissions.ToText(mode), System.Globalization.CultureInfo.InvariantCulture), ct);
        }
        catch (FtpCommandException ex)
        {
            throw new LocationException(LocationError.NotSupported, ex.Message, ex);
        }
    }, ct);

    // ---- connection ---------------------------------------------------------------------------------------------------------------

    private Task<ConnectionPool<AsyncFtpClient>.Lease> ConnectAsync(CancellationToken ct) => pool.RentAsync(Key, () => CreateAsync(ct));

    private async Task<AsyncFtpClient> CreateAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.Host))
        {
            throw new LocationException(LocationError.Unreachable);
        }

        var client = new AsyncFtpClient(settings.Host.Trim(), string.IsNullOrEmpty(settings.Username) ? "anonymous" : settings.Username, settings.Password ?? string.Empty, Port);
        client.Config.EncryptionMode = settings.UseTls ? FtpEncryptionMode.Explicit : FtpEncryptionMode.None;
        client.Config.ValidateAnyCertificate = settings.AcceptAnyCertificate;
        client.Config.ConnectTimeout = 15000;
        client.Config.ReadTimeout = 30000;
        client.Config.DataConnectionConnectTimeout = 15000;
        client.Config.DataConnectionReadTimeout = 30000;
        client.Config.DataConnectionType = FtpDataConnectionType.EPSV;
        client.Config.RetryAttempts = 1;

        // the times of the server (MDTM is UTC by the RFC, and a NAS lists in UTC): taken as UTC, never shifted by the zone of this machine
        client.Config.TimeConversion = FtpDate.UTC;

        // FluentFTP takes names like "50%.pdf", "a;b" or "report..pdf" for an attack; what really cannot be (.., control characters) PathGuard refuses
        client.Config.SanitizeUrlEncoding = false;
        client.Config.SanitizeTraversal = false;
        client.Config.SanitizeControlChars = false;
        client.Config.SanitizeUnicodeSpoofing = false;
        try
        {
            await client.Connect(ct);

            // until then ASCII is set, and some servers count every line end twice for SIZE
            await client.Execute("TYPE I", ct);
            return client;
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw ex switch
            {
                FtpAuthenticationException => new LocationException(LocationError.AccessDenied, ex.Message, ex),
                TimeoutException => new LocationException(LocationError.Timeout, null, ex),
                SocketException or IOException => new LocationException(LocationError.Unreachable, ex.Message, ex),
                FtpException => new LocationException(LocationError.Remote, ex.Message, ex),
                _ => ex,
            };
        }
    }

    private static async Task<string> HomeAsync(AsyncFtpClient c, CancellationToken ct)
    {
        // the folder the account starts in (kept per connection: the pool lends the same client again)
        if (!Homes.TryGetValue(c, out var home))
        {
            home = (await c.GetWorkingDirectory(ct)).TrimEnd('/');
            Homes.AddOrUpdate(c, home);
        }

        return home;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AsyncFtpClient, string> Homes = [];

    private async Task<T> Run<T>(Func<AsyncFtpClient, string, Task<T>> action, CancellationToken ct)
    {
        using var lease = await ConnectAsync(ct);
        return await Map(async () => await action(lease.Client, await HomeAsync(lease.Client, ct)), lease);
    }

    private Task Run(Func<AsyncFtpClient, string, Task> action, CancellationToken ct) => Run<object?>(async (c, home) =>
    {
        await action(c, home);
        return null;
    }, ct);

    private static async Task<T> Map<T>(Func<Task<T>> action, ConnectionPool<AsyncFtpClient>.Lease lease)
    {
        try
        {
            return await action();
        }
        catch (LocationException)
        {
            throw;
        }
        catch (FtpCommandException ex) when (ex.CompletionCode is "550" or "553")
        {
            throw new LocationException(ex.Message.Contains("ermission", StringComparison.Ordinal) ? LocationError.AccessDenied : LocationError.NotFound, ex.Message, ex);
        }
        catch (Exception ex) when (ex is TimeoutException)
        {
            lease.Broken = true;
            throw new LocationException(LocationError.Timeout, null, ex);
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            lease.Broken = true;
            throw new LocationException(LocationError.Unreachable, ex.Message, ex);
        }
        catch (FtpException ex)
        {
            lease.Broken = true;
            throw new LocationException(LocationError.Remote, ex.Message, ex);
        }
    }

    /// <summary>FluentFTP cuts spaces at the end of a path: "a.txt " would read or replace "a.txt". Such a name is refused.</summary>
    private string Remote(string home, string relative)
        => relative.Length > 0 && char.IsWhiteSpace(relative[^1]) ? throw new LocationException(LocationError.InvalidName) : PathGuard.Remote(_useHome ? home : _base, relative);

    private static async Task<DateTime> ModifiedAsync(AsyncFtpClient c, string remote, CancellationToken ct)
    {
        try
        {
            var value = await c.GetModifiedTime(remote, ct);
            return value == DateTime.MinValue ? DateTime.UnixEpoch : Utc(value);
        }
        catch (FtpException)
        {
            // not every server knows MDTM; an unknown time stays the same, else the file would look changed at every look
            return DateTime.UnixEpoch;
        }
    }

    /// <summary>A time of the server as UTC: one without a kind is UTC already (FtpDate.UTC), not a time of this machine.</summary>
    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    private static LocationEntry ToEntry(FtpListItem item, string path)
    {
        var folder = item.Type == FtpObjectType.Directory || (item.Type == FtpObjectType.Link && item.LinkObject?.Type == FtpObjectType.Directory);
        return new LocationEntry(ListedName(item), path, folder, folder ? 0 : Math.Max(0, item.Size),
            item.Modified == DateTime.MinValue ? DateTime.UnixEpoch : Utc(item.Modified), item.Name.StartsWith('.'), item.Type == FtpObjectType.Link);
    }
}
