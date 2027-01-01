using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MatDown.Tests.Servers;

/// <summary>
/// A small FTP server on 127.0.0.1 with its files in memory (passive data connections only). It lists like vsftpd. DELE, RMD and RNFR hit a link itself, everything
/// else follows it. What real servers do only on a bad day can be told: fixed answers (<see cref="Answers"/>, <see cref="Script"/>), a download that ends early
/// (<see cref="SendLimit"/>, <see cref="SendAnswer"/>), an upload that is refused at its end (<see cref="StoreAnswer"/>), lists that hide links.
/// </summary>
internal sealed class ScriptedFtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<TcpClient> _connections = [];
    private readonly Task _accepting;
    private long _sent;

    public sealed record Entry(byte[]? Content, DateTime Modified, string? Target = null);

    public ScriptedFtpServer()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public ConcurrentDictionary<string, Entry> Entries { get; } = new();

    public HashSet<string> Features { get; } = ["SIZE", "MDTM", "REST STREAM", "EPSV", "UTF8"];

    public ConcurrentDictionary<string, string> Answers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Func<string, string?> Script { get; set; } = _ => null;

    public string[] ListsThatFollowLinks { get; set; } = [];

    public bool RemovesFolderLinksLikeFolders { get; set; }

    public string Group { get; set; } = "ftp";

    public bool NamesFoldersAsEntered { get; set; }

    public bool LeavesQuotesAlone { get; set; }

    public bool RefusesTakenNames { get; set; }

    public string? SendAnswer { get; set; }

    public bool HangsUpAfterSending { get; set; }

    public int SendLimit { get; set; } = int.MaxValue;

    public string? StoreAnswer { get; set; }

    public int StoreLimit { get; set; } = int.MaxValue;

    public bool StoreBreaksOff { get; set; }

    public ConcurrentQueue<string> Commands { get; } = new();

    public ConcurrentQueue<string> Lines { get; } = new();

    public long Sent => Interlocked.Read(ref _sent);

    public byte[]? ContentOf(string path) => Entries.TryGetValue(path, out var entry) ? entry.Content : null;

    public void AddFile(string path, byte[] content, DateTime? modified = null)
        => Entries[path] = new(content, modified ?? DateTime.UtcNow);

    public void AddFolder(string path) => Entries[path] = new(null, DateTime.UtcNow);

    public void AddLink(string path, string target) => Entries[path] = new(null, DateTime.UtcNow, target);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();

        foreach (var connection in _connections)
        {
            connection.Dispose();
        }

        await _accepting;
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                _connections.Add(connection);
                _ = ServeAsync(connection);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(TcpClient connection)
    {
        try
        {
            using (connection)
            {
                await new Session(this, connection).RunAsync(_stop.Token);
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private bool IsFolder(string path) => path == "/" || (Entries.TryGetValue(path, out var entry) && entry is { Content: null, Target: null });

    private bool IsRemovedLikeFolder(string path) => Entries.TryGetValue(path, out var entry)
        && (entry.Target is null ? IsFolder(path) && !ChildrenOf(path).Any() : RemovesFolderLinksLikeFolders && IsFolder(Follow(path)));

    private string Follow(string path)
    {
        var current = "/";

        foreach (var name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = $"{current.TrimEnd('/')}/{name}";

            if (Entries.TryGetValue(current, out var entry) && entry.Target is { } target)
            {
                current = Follow(target);
            }
        }

        return current;
    }

    private string Own(string path) => path == "/" ? path : $"{Follow(ParentOf(path)).TrimEnd('/')}/{NameOf(path)}";

    private IEnumerable<KeyValuePair<string, Entry>> ChildrenOf(string folder)
        => Entries.Where(entry => ParentOf(entry.Key) == folder).OrderBy(entry => entry.Key, StringComparer.Ordinal);

    private static string ParentOf(string path) => path.LastIndexOf('/') is > 0 and var cut ? path[..cut] : "/";

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private sealed class Session(ScriptedFtpServer server, TcpClient connection)
    {
        private readonly StreamReader _reader = new(connection.GetStream(), new UTF8Encoding(false));
        private readonly Stream _output = connection.GetStream();
        private string _folder = "/";
        private string _shown = "/";
        private bool _binary;
        private string? _renameFrom;
        private long _restart;
        private TcpListener? _passive;

        public async Task RunAsync(CancellationToken stop)
        {
            await SayAsync("220 Ready.");

            while (await _reader.ReadLineAsync(stop) is { } line)
            {
                var cut = line.IndexOf(' ');
                var command = (cut < 0 ? line : line[..cut]).ToUpperInvariant();
                var argument = cut < 0 ? string.Empty : line[(cut + 1)..];
                server.Commands.Enqueue(command);
                server.Lines.Enqueue(line);

                if (server.Script(line) is { } answer || server.Answers.TryGetValue(command, out answer))
                {
                    await SayAsync(answer);
                    continue;
                }

                await HandleAsync(command, argument, stop);

                if (command == "QUIT")
                {
                    return;
                }
            }
        }

        private Task SayAsync(string line) => _output.WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n")).AsTask();

        private string Absolute(string argument)
        {
            var path = argument.StartsWith('/') ? argument : $"{_folder.TrimEnd('/')}/{argument}";
            return path.Length > 1 ? path.TrimEnd('/') : "/";
        }

        private string Resolve(string argument) => server.Follow(Absolute(argument));

        private string Own(string argument) => server.Own(Absolute(argument));

        private Task HandleAsync(string command, string argument, CancellationToken stop) => command switch
        {
            "USER" => SayAsync("331 Password?"),
            "PASS" => SayAsync("230 Logged in."),
            "SYST" => SayAsync("215 UNIX Type: L8"),
            "FEAT" => SayAsync($"211-Features:\r\n{string.Concat(server.Features.Select(name => $" {name}\r\n"))}211 End"),
            "OPTS" or "NOOP" => SayAsync("200 Ok."),
            "TYPE" => SwitchAsync(argument),
            "PWD" => SayAsync($"257 \"{Quoted(server.NamesFoldersAsEntered ? _shown : _folder)}\" ist der Ordner."),
            "CWD" => EnterAsync(Absolute(argument)),
            "EPSV" => ListenAsync(),
            "LIST" when argument.StartsWith("-a") => ListAsync(command, Resolve(argument[2..].TrimStart()), stop, withDots: true),
            "LIST" or "NLST" or "MLSD" => ListAsync(command, Resolve(argument), stop),
            "MLST" when server.Features.Contains("MLST") => DescribeAsync(Own(argument)),
            "SIZE" when server.Features.Contains("SIZE") => server.ContentOf(Resolve(argument)) is { } content
                ? SayAsync($"213 {content.Length + (_binary ? 0 : content.Count(value => value == '\n'))}")
                : SayAsync("550 Could not get file size."),
            "MDTM" when server.Features.Contains("MDTM") => server.ContentOf(Resolve(argument)) is not null
                ? SayAsync($"213 {server.Entries[Resolve(argument)].Modified:yyyyMMddHHmmss}")
                : SayAsync("550 Could not get file modification time."),
            "REST" when server.Features.Contains("REST STREAM") => RestartAsync(long.Parse(argument, CultureInfo.InvariantCulture)),
            "RETR" => SendFileAsync(Resolve(argument), stop),
            "STOR" => ReceiveFileAsync(Resolve(argument), stop),
            "MKD" => ChangeAsync(!server.Entries.ContainsKey(Own(argument)), () => server.AddFolder(Own(argument)), "257 Created."),
            "DELE" => ChangeAsync(
                server.Entries.ContainsKey(Own(argument)) && !server.IsFolder(Own(argument)) && !server.IsRemovedLikeFolder(Own(argument)),
                () => server.Entries.TryRemove(Own(argument), out _)),
            "RMD" => ChangeAsync(server.IsRemovedLikeFolder(Own(argument)), () => server.Entries.TryRemove(Own(argument), out _)),
            "RNFR" => ChangeAsync(server.Entries.ContainsKey(Own(argument)), () => _renameFrom = Own(argument), "350 Where to?"),
            "RNTO" => ChangeAsync(
                _renameFrom is not null && !server.IsFolder(Own(argument)) && !(server.RefusesTakenNames && server.Entries.ContainsKey(Own(argument))),
                () => Rename(_renameFrom!, Own(argument))),
            "QUIT" => SayAsync("221 Bye."),
            _ => SayAsync("502 Unknown command.")
        };

        private string Quoted(string folder) => server.LeavesQuotesAlone ? folder : folder.Replace("\"", "\"\"");

        private Task ChangeAsync(bool possible, Action change, string answer = "250 Done.")
        {
            if (!possible)
            {
                return SayAsync("550 Not possible.");
            }

            change();
            return SayAsync(answer);
        }

        private Task EnterAsync(string path)
            => ChangeAsync(server.IsFolder(server.Follow(path)), () => (_folder, _shown) = (server.Follow(path), path));

        private Task SwitchAsync(string type)
        {
            _binary = type == "I";
            return SayAsync("200 Ok.");
        }

        private Task RestartAsync(long position)
        {
            _restart = position;
            return SayAsync("350 From there.");
        }

        private void Rename(string from, string to)
        {
            foreach (var (path, entry) in server.Entries.Where(entry => entry.Key == from || entry.Key.StartsWith(from + "/", StringComparison.Ordinal)).ToList())
            {
                server.Entries.TryRemove(path, out _);
                server.Entries[to + path[from.Length..]] = entry;
            }

            _renameFrom = null;
        }

        private Task ListenAsync()
        {
            _passive?.Stop();
            _passive = new TcpListener(IPAddress.Loopback, 0);
            _passive.Start();
            return SayAsync($"229 Entering Extended Passive Mode (|||{((IPEndPoint)_passive.LocalEndpoint).Port}|)");
        }

        private async Task TransferAsync(Func<Stream, Task> work, Func<string?> answer, CancellationToken stop)
        {
            if (_passive is null)
            {
                await SayAsync("425 EPSV first.");
                return;
            }

            using (var data = await _passive.AcceptTcpClientAsync(stop))
            {
                _passive.Stop();
                _passive = null;
                await SayAsync("150 Here it comes.");

                try
                {
                    await work(data.GetStream());
                }
                catch (IOException)
                {
                    await SayAsync("426 Data connection lost.");
                    return;
                }
            }

            if (answer() is { } line)
            {
                await SayAsync(line);
            }
        }

        private Task ListAsync(string command, string folder, CancellationToken stop, bool withDots = false) => TransferAsync(
            async stream =>
            {
                foreach (var (path, own) in server.ChildrenOf(folder).Where(entry => withDots || command == "MLSD" || !NameOf(entry.Key).StartsWith('.')))
                {
                    if ((server.ListsThatFollowLinks.Contains(command) ? server.Entries.GetValueOrDefault(server.Follow(path)) : own) is not { } entry)
                    {
                        continue;
                    }

                    var line = command switch
                    {
                        "NLST" => path,
                        "MLSD" => $"{Facts(entry)} {NameOf(path)}",
                        _ => UnixLine(entry, NameOf(path))
                    };

                    await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n"), stop);
                }
            },
            () => "226 Complete.",
            stop);

        private Task DescribeAsync(string path) => server.Entries.TryGetValue(path, out var entry)
            ? SayAsync($"250-Listing:\r\n {Facts(entry)} {path}\r\n250 End")
            : SayAsync("550 No such file.");

        private static string Facts(Entry entry) => entry.Target is not null
            ? $"type=OS.unix=symlink;modify={entry.Modified:yyyyMMddHHmmss};"
            : entry.Content is null
                ? $"type=dir;modify={entry.Modified:yyyyMMddHHmmss};"
                : $"type=file;size={entry.Content.Length};modify={entry.Modified:yyyyMMddHHmmss};";

        private string UnixLine(Entry entry, string name)
        {
            var time = entry.Modified.ToString(
                entry.Modified > DateTime.UtcNow.AddDays(-180) ? "MMM dd HH:mm" : "MMM dd  yyyy", CultureInfo.InvariantCulture);

            if (entry.Target is { } target)
            {
                return $"lrwxrwxrwx    1 ftp      {server.Group,-8} {target.Length,8} {time} {name} -> {target.TrimStart('/')}";
            }

            return entry.Content is null
                ? $"drwxr-xr-x    2 ftp      {server.Group,-8}     4096 {time} {name}"
                : $"-rw-r--r--    1 ftp      {server.Group,-8} {entry.Content.Length,8} {time} {name}";
        }

        private async Task SendFileAsync(string path, CancellationToken stop)
        {
            var from = (int)_restart;
            _restart = 0;

            if (server.ContentOf(path) is not { } content)
            {
                await SayAsync("550 No such file.");
                return;
            }

            await TransferAsync(
                async stream =>
                {
                    var end = (int)Math.Min(content.Length, (long)from + server.SendLimit);

                    for (var position = from; position < end;)
                    {
                        var block = content.AsMemory(position, Math.Min(16 * 1024, end - position));
                        await stream.WriteAsync(block, stop);
                        Interlocked.Add(ref server._sent, block.Length);
                        position += block.Length;
                    }
                },
                () => server.HangsUpAfterSending ? null : LastWord(server.SendAnswer),
                stop);

            if (server.HangsUpAfterSending)
            {
                connection.Client.Close(timeout: 0);
            }
        }

        private Task ReceiveFileAsync(string path, CancellationToken stop) => TransferAsync(
            async stream =>
            {
                var kept = new MemoryStream();
                var block = new byte[16 * 1024];
                int read;

                while ((read = await stream.ReadAsync(block, stop)) > 0)
                {
                    kept.Write(block, 0, Math.Min(read, server.StoreLimit - (int)kept.Length));

                    if (server.StoreBreaksOff && kept.Length == server.StoreLimit)
                    {
                        break;
                    }
                }

                server.AddFile(path, kept.ToArray());
            },
            () => LastWord(server.StoreAnswer),
            stop);

        private static string? LastWord(string? answer) => answer switch
        {
            null => "226 Complete.",
            "" => null,
            _ => answer
        };
    }
}
