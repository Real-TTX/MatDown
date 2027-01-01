using System.Net;
using System.Text;
using FluentFTP;
using MatDown.Data;
using MatDown.Services.Locations;
using MatDown.Tests.Servers;
using Renci.SshNet;
using SMBLibrary;

namespace MatDown.Tests;

/// <summary>
/// No file gets lost on a storage location: half a file never counts as the whole one, a replaced file is there until the new one is, a deleted link leaves alone what it
/// points to, and a move deletes only what it copied. Against small servers in this process that answer what real ones say only on a bad day.
/// </summary>
public sealed class LocationSafetyTests : IAsyncLifetime
{
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ScriptedFtpServer _ftp = new();
    private readonly ScriptedSftpServer _sftp = new();
    private readonly FakeSmbServer _smb = new();
    private readonly ConnectionPool<AsyncFtpClient> _ftpPool = new(c => c.IsConnected, c => c.Dispose());
    private readonly ConnectionPool<SftpClient> _sftpPool = new(c => c.IsConnected, c => c.Dispose());
    private readonly ConnectionPool<SmbSession> _smbPool = new(s => s.IsAlive, s => s.Dispose());
    private readonly TempFolder _temp = new();

    private FtpProvider Ftp => new(new LocationSettings(LocationKind.Ftp, "/", "127.0.0.1", _ftp.Port, Username: "test", Password: "test"), _ftpPool);

    private SftpProvider Sftp => new(new LocationSettings(LocationKind.Sftp, "/", "127.0.0.1", _sftp.Port, Username: "test", Password: "test"), _sftpPool);

    private SmbProvider Smb => new(new LocationSettings(LocationKind.Smb, string.Empty, "127.0.0.1", Share: "Daten", Username: "test", Password: "test"), _smbPool) { Server = () => _smb };

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _ftpPool.Dispose();
        _sftpPool.Dispose();
        _smbPool.Dispose();
        await _ftp.DisposeAsync();
        await _sftp.DisposeAsync();
        _temp.Dispose();
    }

    // ---- half a file ----------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(100_000, "451 Failure reading local file.")]
    [InlineData(100_000, null)]
    [InlineData(int.MaxValue, "426 Transfer aborted.")]
    public async Task An_ftp_download_that_breaks_off_is_an_error_and_not_the_end(int limit, string? answer)
    {
        _ftp.AddFile("/film.mp4", Bytes(300_000));
        (_ftp.SendLimit, _ftp.SendAnswer) = (limit, answer);

        await Assert.ThrowsAsync<LocationException>(() => ReadAsync(Ftp, "film.mp4"));

        (_ftp.SendLimit, _ftp.SendAnswer) = (int.MaxValue, null);
        Assert.Equal(Bytes(300_000), await ReadAsync(Ftp, "film.mp4"));
    }

    [Fact]
    public async Task A_whole_ftp_download_leaves_its_connection_to_the_next()
    {
        _ftp.AddFile("/a.bin", Bytes(300_000));
        _ftp.AddFile("/empty.txt", []);
        var provider = Ftp;

        Assert.Equal(Bytes(300_000), await ReadAsync(provider, "a.bin"));
        Assert.Empty(await ReadAsync(provider, "empty.txt"));
        Assert.Equal(Bytes(300_000)[250_000..], await ReadAsync(provider, "a.bin", 250_000));
        Assert.Single(_ftp.Commands, "USER");
    }

    [Fact]
    public async Task An_smb_file_that_ends_early_is_an_error_and_not_the_end()
    {
        _smb.File("film.mp4", new string('x', 200_000));
        var reads = 0;
        _smb.Answer = (call, _) => call == "Read" && ++reads > 1 ? NTStatus.STATUS_END_OF_FILE : null;

        await Assert.ThrowsAsync<IOException>(() => ReadAsync(Smb, "film.mp4"));

        _smb.Answer = (_, _) => null;
        Assert.Equal(200_000, (await ReadAsync(Smb, "film.mp4")).Length);
    }

    [Fact]
    public async Task What_arrives_short_replaces_nothing()
    {
        var provider = new LocalProvider(_temp.Root, null);
        await File.WriteAllTextAsync(Path.Combine(_temp.Root, "a.txt"), "old");

        await Assert.ThrowsAsync<LocationException>(() => LocationService.SafeWriteAsync(provider, "a.txt", new MemoryStream(Bytes(10)), 20, overwrite: true, None));
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_temp.Root, "a.txt")));
        Assert.Single(Directory.GetFileSystemEntries(_temp.Root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_ftp_upload_replaces_nothing(bool breaksOff)
    {
        _ftp.AddFile("/a.bin", Bytes(10));
        (_ftp.StoreAnswer, _ftp.StoreLimit, _ftp.StoreBreaksOff) = ("452 Insufficient storage space.", 100_000, breaksOff);

        await Assert.ThrowsAsync<LocationException>(() => LocationService.SafeWriteAsync(Ftp, "a.bin", new MemoryStream(Bytes(1_000_000)), 1_000_000, overwrite: true, None));
        Assert.Equal(Bytes(10), _ftp.ContentOf("/a.bin"));
        Assert.Equal(["/a.bin"], _ftp.Entries.Keys);
    }

    // ---- replacing ------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_ftp_file_is_replaced_whether_or_not_the_server_renames_onto_it(bool refuses)
    {
        _ftp.RefusesTakenNames = refuses;
        _ftp.AddFile("/a.txt", Bytes(10));

        await LocationService.SafeWriteAsync(Ftp, "a.txt", new MemoryStream(Bytes(20)), 20, overwrite: true, None);
        Assert.Equal(Bytes(20), _ftp.ContentOf("/a.txt"));
        Assert.Equal(["/a.txt"], _ftp.Entries.Keys);
        Assert.DoesNotContain("DELE /a.txt", _ftp.Lines);
    }

    [Fact]
    public async Task An_ftp_file_that_cannot_be_replaced_is_still_there()
    {
        _ftp.AddFile("/a.txt", Bytes(10));
        var refusals = 2;
        _ftp.Script = line => line == "RNTO /a.txt" && refusals-- > 0 ? "553 Not allowed." : null;

        await Assert.ThrowsAsync<LocationException>(() => LocationService.SafeWriteAsync(Ftp, "a.txt", new MemoryStream(Bytes(20)), 20, overwrite: true, None));
        Assert.Equal(Bytes(10), _ftp.ContentOf("/a.txt"));
        Assert.Equal(["/a.txt"], _ftp.Entries.Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_sftp_file_is_replaced_with_and_without_posix_rename(bool posix)
    {
        _sftp.HasPosixRename = posix;
        _sftp.File("/a.txt", "old");

        await LocationService.SafeWriteAsync(Sftp, "a.txt", Text("new"), 3, overwrite: true, None);
        Assert.Equal("new", _sftp.ContentOf("/a.txt"));
        Assert.Equal(["/a.txt"], Names(_sftp.Entries.Keys));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_sftp_file_that_cannot_be_replaced_is_still_there(bool posix)
    {
        _sftp.HasPosixRename = posix;
        _sftp.File("/new.txt", "new").File("/a.txt", "old");
        _sftp.Answer = (call, path) => call.Contains("rename") && path == "/new.txt" ? ScriptedSftpServer.Failure : null;

        await Assert.ThrowsAnyAsync<Exception>(() => Sftp.MoveAsync("new.txt", "a.txt", overwrite: true, None));
        Assert.Equal(("old", "new"), (_sftp.ContentOf("/a.txt"), _sftp.ContentOf("/new.txt")));
        Assert.Equal(["/a.txt", "/new.txt"], Names(_sftp.Entries.Keys));
    }

    // ---- links ----------------------------------------------------------------------------------------------------------------------

    [Theory]
    // a list names the link, or PWD names its target after entering it, or both
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(false, false, "LIST")]
    [InlineData(true, true)]
    [InlineData(true, true, "MLSD")]
    [InlineData(true, false, "LIST", "MLSD")]
    public async Task A_deleted_ftp_link_leaves_alone_what_it_points_to(bool mlsd, bool namesFoldersAsEntered, params string[] listsThatFollowLinks)
    {
        if (mlsd)
        {
            _ftp.Features.Add("MLST");
        }

        (_ftp.NamesFoldersAsEntered, _ftp.ListsThatFollowLinks) = (namesFoldersAsEntered, listsThatFollowLinks);
        _ftp.AddFolder("/public");
        _ftp.AddFile("/public/index.html", Bytes(10));
        _ftp.AddLink("/www", "/public");
        _ftp.AddFolder("/old");
        _ftp.AddFolder("/old/deep");
        _ftp.AddFile("/old/deep/.hidden", Bytes(1));
        _ftp.AddLink("/old/live", "/public");

        await Ftp.DeleteAsync("www", None);
        await Ftp.DeleteAsync("old", None);

        Assert.Equal(["/public", "/public/index.html"], Names(_ftp.Entries.Keys));
    }

    [Fact]
    public async Task An_ftp_link_that_cannot_be_deleted_is_not_emptied()
    {
        _ftp.AddFolder("/public");
        _ftp.AddFile("/public/index.html", Bytes(10));
        _ftp.AddLink("/www", "/public");
        _ftp.Answers["DELE"] = "550 Permission denied.";

        Assert.Equal(LocationError.AccessDenied, (await Assert.ThrowsAsync<LocationException>(() => Ftp.DeleteAsync("www", None))).Code);
        Assert.NotNull(_ftp.ContentOf("/public/index.html"));
        Assert.Equal(LocationError.NotFound, (await Assert.ThrowsAsync<LocationException>(() => Ftp.DeleteAsync("missing", None))).Code);
    }

    [Fact]
    public async Task A_deleted_sftp_link_leaves_alone_what_it_points_to()
    {
        _sftp.Folder("/public").File("/public/index.html", "x").Link("/www", "/public").Link("/nowhere", "/missing").Folder("/old").File("/old/a.txt", "a").Link("/old/live", "/public");

        await Sftp.DeleteAsync("www", None);
        await Sftp.DeleteAsync("nowhere", None);
        await Sftp.DeleteAsync("old", None);

        Assert.Equal(["/public", "/public/index.html"], Names(_sftp.Entries.Keys));
    }

    [Fact]
    public async Task A_deleted_smb_junction_leaves_alone_what_it_points_to()
    {
        _smb.Folder("project").File(@"project\plan.txt").Folder("archive").File(@"archive\2026.txt", "important").Junction(@"project\archive", "archive").Junction("current", "archive");

        await Smb.DeleteAsync("current", None);
        await Smb.DeleteAsync("project", None);

        Assert.Equal(["archive", @"archive\2026.txt"], _smb.Entries.Keys.Order());
    }

    [Fact]
    public async Task A_link_that_samba_follows_silently_is_not_emptied()
    {
        _smb.Folder("archive").File(@"archive\2026.txt", "important").Folder("project").File(@"project\plan.txt").HiddenLink(@"project\old", "archive").HiddenLink("current", "archive")
            .Folder("trip").HiddenLink(@"trip\up", "trip");

        // inside another folder, next to what it leads to (then nobody can tell the two apart), and one that leads to itself
        foreach (var path in new[] { "project", "project/old", "current", "archive", "trip" })
        {
            Assert.Equal(LocationError.Worded, (await Assert.ThrowsAsync<LocationException>(() => Smb.DeleteAsync(path, None))).Code);
        }

        Assert.Equal("important", _smb.ContentOf(@"archive\2026.txt"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_full_smb_folder_is_deleted_with_and_without_numbers_of_the_server(bool hasIds)
    {
        _smb.HasIds = hasIds;
        _smb.Folder("trip").Folder(@"trip\deep").File(@"trip\deep\a.txt", "a").File(@"trip\b.txt", "b").Folder("other");

        await Smb.DeleteAsync("trip", None);
        Assert.Equal(["other"], _smb.Entries.Keys);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("current")]
    public async Task A_move_empties_nothing_behind_a_link_that_samba_follows_silently(string path)
    {
        _smb.Folder("archive").File(@"archive\2026.txt", "important").Folder("project").File(@"project\plan.txt", "plan").HiddenLink(@"project\old", "archive").HiddenLink("current", "archive");
        var to = new LocalProvider(_temp.Root, null);

        Assert.False(await LocationService.CarryAsync(Smb, (await Smb.GetAsync(path, None))!, to, path, move: true, None));
        Assert.Equal("important", _smb.ContentOf(@"archive\2026.txt"));
        Assert.Equal([path == "project" ? "plan.txt" : "2026.txt"], Directory.GetFiles(_temp.Root, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Only_an_empty_folder_is_deleted_as_an_empty_one()
    {
        _ftp.AddFolder("/full");
        _ftp.AddFile("/full/.hidden", Bytes(1));
        _ftp.AddFolder("/empty");
        _sftp.Folder("/full").File("/full/.hidden", "x").Folder("/empty");
        _smb.Folder("full").File(@"full\.hidden", "x").Folder("empty");
        await File.WriteAllTextAsync(Path.Combine(_temp.Make("full"), ".hidden"), "x");
        _temp.Make("empty");

        foreach (var provider in new ILocationProvider[] { Ftp, Sftp, Smb, new LocalProvider(_temp.Root, null) })
        {
            Assert.False(await provider.DeleteEmptyFolderAsync("full", None));
            Assert.True(await provider.DeleteEmptyFolderAsync("empty", None));
            Assert.NotNull(await provider.GetAsync("full/.hidden", None));
            Assert.Null(await provider.GetAsync("empty", None));
        }
    }

    [Theory]
    [InlineData("discount 50%.pdf")]
    [InlineData("a..b;c.txt")]
    public async Task An_ftp_name_that_looks_odd_hits_no_other_file(string name)
    {
        await LocationService.SafeWriteAsync(Ftp, name, new MemoryStream(Bytes(20)), 20, overwrite: false, None);
        Assert.Equal(["/" + name], _ftp.Entries.Keys);
        Assert.Equal(name, Assert.Single(await Ftp.ListAsync(string.Empty, None)).Name);

        // FluentFTP would cut the space and hit the other one
        Assert.Equal(LocationError.InvalidName, (await Assert.ThrowsAsync<LocationException>(() => Ftp.DeleteAsync(name + " ", None))).Code);
        await Ftp.DeleteAsync(name, None);
        Assert.Empty(_ftp.Entries);
    }

    // ---- moving between locations ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_move_to_another_location_takes_everything_along()
    {
        var (from, to) = (new LocalProvider(_temp.Make("from"), null), new LocalProvider(_temp.Make("to"), null));
        await from.WriteAsync("trip/deep/a.txt", Text("a"), 1, false, None);
        await from.WriteAsync("trip/b.txt", Text("b"), 1, false, None);
        await from.CreateFolderAsync("trip/empty", None);

        Assert.True(await LocationService.CarryAsync(from, (await from.GetAsync("trip", None))!, to, "trip", move: true, None));
        Assert.Null(await from.GetAsync("trip", None));
        Assert.Equal("a", Encoding.UTF8.GetString(await ReadAsync(to, "trip/deep/a.txt")));
        Assert.NotNull(await to.GetAsync("trip/empty", None));
    }

    [Fact]
    public async Task What_changes_or_arrives_during_a_move_stays_at_the_source()
    {
        var source = _temp.Make("from");
        var (from, to) = (new LocalProvider(source, null), new LocalProvider(_temp.Make("to"), null));
        await from.WriteAsync("trip/a.txt", Text("a"), 1, false, None);
        await from.WriteAsync("trip/b.txt", Text("b"), 1, false, None);
        var busy = new Meanwhile(to, () =>
        {
            File.WriteAllText(Path.Combine(source, "trip", "a.txt"), "changed");
            File.WriteAllText(Path.Combine(source, "trip", "new.txt"), "new");
        });

        Assert.False(await LocationService.CarryAsync(from, (await from.GetAsync("trip", None))!, busy, "trip", move: true, None));
        Assert.Equal(["a.txt", "new.txt"], (await from.ListAsync("trip", None)).Select(e => e.Name).Order());
        Assert.Equal("changed", await File.ReadAllTextAsync(Path.Combine(source, "trip", "a.txt")));
        Assert.Equal(["a.txt", "b.txt"], (await to.ListAsync("trip", None)).Select(e => e.Name).Order());
    }

    [Fact]
    public async Task A_folder_moved_into_a_location_inside_itself_ends_and_loses_nothing()
    {
        var root = _temp.Make("from");
        var from = new LocalProvider(root, null);
        await from.WriteAsync("trip/a.txt", Text("a"), 1, false, None);
        await from.CreateFolderAsync("trip/other", None);
        var to = new LocalProvider(Path.Combine(root, "trip", "other"), null);

        Assert.False(await LocationService.CarryAsync(from, (await from.GetAsync("trip", None))!, to, "trip", move: true, None));
        Assert.Equal(["a.txt"], Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        Assert.True(File.Exists(Path.Combine(root, "trip", "other", "trip", "a.txt")));
    }

    [Fact]
    public async Task A_move_that_reads_only_half_a_file_deletes_nothing()
    {
        _ftp.AddFolder("/trip");
        _ftp.AddFile("/trip/film.mp4", Bytes(300_000));
        _ftp.SendLimit = 100_000;
        var to = new LocalProvider(_temp.Root, null);

        await Assert.ThrowsAsync<LocationException>(async () => await LocationService.CarryAsync(Ftp, (await Ftp.GetAsync("trip", None))!, to, "trip", move: true, None));
        Assert.Equal(300_000, _ftp.ContentOf("/trip/film.mp4")!.Length);
        Assert.Empty(Directory.GetFiles(_temp.Root, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_moved_ftp_folder_keeps_the_links_that_were_not_copied(bool mlsd)
    {
        if (mlsd)
        {
            _ftp.Features.Add("MLST");
        }

        _ftp.AddFolder("/public");
        _ftp.AddFile("/public/index.html", Bytes(10));
        _ftp.AddFolder("/trip");
        _ftp.AddFile("/trip/a.txt", Bytes(5));
        _ftp.AddLink("/trip/live", "/public");
        var to = new LocalProvider(_temp.Root, null);

        Assert.False(await LocationService.CarryAsync(Ftp, (await Ftp.GetAsync("trip", None))!, to, "trip", move: true, None));
        Assert.Equal(["/public", "/public/index.html", "/trip", "/trip/live"], Names(_ftp.Entries.Keys));
        Assert.Equal(Bytes(5), await ReadAsync(to, "trip/a.txt"));
    }

    // ---- WebDAV ---------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("423 Locked", false)]
    [InlineData("204 No Content", true)]
    public async Task A_webdav_delete_that_worked_only_in_part_is_an_error(string status, bool whole)
    {
        using var http = new HttpClient(new Answering(request => request.Method == HttpMethod.Delete
            ? Xml($"<d:response><d:href>/dav/trip/a.txt</d:href><d:status>HTTP/1.1 {status}</d:status></d:response>")
            : Xml("<d:response><d:href>/dav/trip/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>")));
        var provider = new WebDavProvider(new LocationSettings(LocationKind.WebDav, "/", Url: "http://localhost/dav/"), http);

        if (whole)
        {
            await provider.DeleteAsync("trip", None);
        }
        else
        {
            var error = await Assert.ThrowsAsync<LocationException>(() => provider.DeleteAsync("trip", None));
            Assert.Contains(status, error.Detail);
        }
    }

    private static HttpResponseMessage Xml(string responses)
        => new(HttpStatusCode.MultiStatus) { Content = new StringContent($"<?xml version=\"1.0\"?><d:multistatus xmlns:d=\"DAV:\">{responses}</d:multistatus>", Encoding.UTF8, "application/xml") };

    private static async Task<byte[]> ReadAsync(ILocationProvider provider, string path, long offset = 0)
    {
        await using var stream = await provider.OpenReadAsync(path, offset, None);
        using var content = new MemoryStream();
        await stream.CopyToAsync(content);
        return content.ToArray();
    }

    private static byte[] Bytes(int count) => Enumerable.Range(0, count).Select(n => (byte)(n * 7 / 5)).ToArray();

    private static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    private static IEnumerable<string> Names(IEnumerable<string> paths) => paths.Where(p => p != "/").Order(StringComparer.Ordinal);

    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    /// <summary>A target during whose first write something happens at the source.</summary>
    private sealed class Meanwhile(ILocationProvider inner, Action happening) : ILocationProvider
    {
        private Action? _happening = happening;

        public LocationKind Kind => inner.Kind;

        public bool HasPermissions => inner.HasPermissions;

        public Task CheckAsync(CancellationToken ct) => inner.CheckAsync(ct);

        public Task<IReadOnlyList<LocationEntry>> ListAsync(string path, CancellationToken ct) => inner.ListAsync(path, ct);

        public Task<LocationEntry?> GetAsync(string path, CancellationToken ct) => inner.GetAsync(path, ct);

        public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct) => inner.OpenReadAsync(path, offset, ct);

        public async Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct)
        {
            await inner.WriteAsync(path, content, length, overwrite, ct);
            await content.DisposeAsync();
            Interlocked.Exchange(ref _happening, null)?.Invoke();
        }

        public Task CreateFolderAsync(string path, CancellationToken ct) => inner.CreateFolderAsync(path, ct);

        public Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct) => inner.MoveAsync(from, to, overwrite, ct);

        public Task DeleteAsync(string path, CancellationToken ct) => inner.DeleteAsync(path, ct);

        public Task<LocationSpace?> SpaceAsync(CancellationToken ct) => inner.SpaceAsync(ct);
    }
}
