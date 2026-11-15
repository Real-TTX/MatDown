using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MatDown.Data;
using MatDown.Services.Downloads;
using MatDown.Services.Downloads.Usenet;
using Microsoft.Extensions.DependencyInjection;

namespace MatDown.Tests;

/// <summary>
/// The Usenet engine end to end against news servers in the test (a TcpListener that speaks enough NNTP): a backup server fills what the primary misses, an
/// article missing everywhere is counted and asks for a repair, a second run continues from the state file, the sign-in and the test of a server.
/// </summary>
public sealed class UsenetDownloaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matdown-usenet-" + Guid.NewGuid().ToString("N")[..10]);

    public UsenetDownloaderTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    /// <summary>A file of three parts posted as three articles; answers the data, the NZB and the article bodies.</summary>
    private static (byte[] Data, string Nzb, Dictionary<string, byte[]> Articles) Post(string name = "movie.mkv", int partSize = 50_000)
    {
        var data = new byte[partSize * 3];
        new Random(42).NextBytes(data);
        var articles = new Dictionary<string, byte[]>();
        var segments = new StringBuilder();
        for (var i = 0; i < 3; i++)
        {
            var id = $"part{i + 1}.{name}@test";
            var body = YencTestEncoder.Encode(data, i * partSize, partSize, name, data.Length, i + 1);
            articles[id] = body;
            segments.Append(CultureInfo.InvariantCulture, $"<segment bytes=\"{body.Length}\" number=\"{i + 1}\">{id}</segment>");
        }

        var nzb = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <nzb xmlns="http://www.newzbin.com/DTD/2003/nzb">
              <head><meta type="password">pw</meta></head>
              <file poster="t@test" date="{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}" subject="&quot;{name}&quot; yEnc (1/3)">
                <groups><group>alt.binaries.test</group></groups>
                <segments>{segments}</segments>
              </file>
            </nzb>
            """;
        return (data, nzb, articles);
    }

    private JobContext Context(string nzb, JobProgress progress, CancellationToken ct = default, int abortPercent = 0)
    {
        var path = Path.Combine(_folder, "job.nzb");
        File.WriteAllText(path, nzb);
        var work = Path.Combine(_folder, "work");
        Directory.CreateDirectory(work);
        return new JobContext
        {
            JobId = 1,
            Token = Guid.NewGuid(),
            Name = "job",
            Kind = DownloadKind.Usenet,
            Source = path,
            WorkFolder = work,
            Progress = progress,
            Limiter = new SpeedLimiter(),
            Services = new ServiceCollection().BuildServiceProvider(),
            Settings = new SystemSetting { AbortMissingPercent = abortPercent },
            Cancellation = ct,
            Log = (_, _) => { },
        };
    }

    private static UsenetServerSettings Server(FakeNntpServer server, int priority, string? user = null, string? password = null, int connections = 4)
        => new(priority + 1, "server" + priority, "127.0.0.1", server.Port, false, false, user, password, connections, priority, 0);

    private static UsenetDownloader Downloader(params UsenetServerSettings[] servers)
        => new((_, _) => Task.FromResult<IReadOnlyList<UsenetServerSettings>>(servers)) { RetryDelay = TimeSpan.FromMilliseconds(50) };

    [Fact]
    public async Task A_backup_server_fills_what_the_primary_misses()
    {
        var (data, nzb, articles) = Post();
        await using var primary = new FakeNntpServer(articles.Where(a => !a.Key.StartsWith("part2", StringComparison.Ordinal)).ToDictionary(), "anna", "secret");
        await using var backup = new FakeNntpServer(articles.Where(a => a.Key.StartsWith("part2", StringComparison.Ordinal)).ToDictionary());
        var progress = new JobProgress(1);

        var result = await Downloader(Server(primary, 0, "anna", "secret"), Server(backup, 1)).RunAsync(Context(nzb, progress));

        Assert.False(result.NeedsRepair);
        Assert.Equal("pw", result.Password);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(_folder, "work", "movie.mkv")));
        Assert.Equal(progress.Total, progress.Downloaded);
        Assert.Equal(0, progress.Missing);
        Assert.Equal(1, backup.Bodies);
    }

    [Fact]
    public async Task An_article_missing_everywhere_asks_for_a_repair()
    {
        var (_, nzb, articles) = Post();
        await using var only = new FakeNntpServer(articles.Where(a => !a.Key.StartsWith("part3", StringComparison.Ordinal)).ToDictionary());
        var progress = new JobProgress(1);

        var result = await Downloader(Server(only, 0)).RunAsync(Context(nzb, progress));

        Assert.True(result.NeedsRepair);
        Assert.Equal(articles.Values.Last().Length, progress.Missing);
        Assert.True(File.Exists(Path.Combine(_folder, "work", "movie.mkv")));
    }

    [Fact]
    public async Task Too_much_missing_without_recovery_fails_early()
    {
        var (_, nzb, articles) = Post();
        await using var only = new FakeNntpServer(articles.Take(1).ToDictionary());
        var error = await Assert.ThrowsAsync<DownloadException>(() => Downloader(Server(only, 0, connections: 1)).RunAsync(Context(nzb, new JobProgress(1), abortPercent: 10)));
        Assert.Contains("10", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_run_continues_from_the_state_file()
    {
        var (data, nzb, articles) = Post();
        await using var server = new FakeNntpServer(articles);
        await Downloader(Server(server, 0)).RunAsync(Context(nzb, new JobProgress(1)));
        Assert.Equal(3, server.Bodies);
        Assert.True(File.Exists(Path.Combine(_folder, "work", UsenetDownloader.StateFile)));

        var progress = new JobProgress(1);
        await Downloader(Server(server, 0)).RunAsync(Context(nzb, progress));
        Assert.Equal(3, server.Bodies);
        Assert.Equal(progress.Total, progress.Downloaded);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(_folder, "work", "movie.mkv")));
    }

    [Fact]
    public async Task A_refused_sign_in_fails_the_job_with_a_sentence()
    {
        var (_, nzb, articles) = Post();
        await using var server = new FakeNntpServer(articles, "anna", "secret");
        var error = await Assert.ThrowsAsync<DownloadException>(() => Downloader(Server(server, 0, "anna", "wrong")).RunAsync(Context(nzb, new JobProgress(1))));
        Assert.Contains("server0", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_server_means_no_download()
        => await Assert.ThrowsAsync<DownloadException>(() => Downloader().RunAsync(Context(Post().Nzb, new JobProgress(1))));

    [Fact]
    public async Task The_test_of_a_server_says_what_works()
    {
        await using var server = new FakeNntpServer(new Dictionary<string, byte[]>(), "anna", "secret");
        var ok = await UsenetServerTester.TestAsync(Server(server, 0, "anna", "secret"));
        Assert.True(ok.Ok, ok.Message);
        Assert.Contains("fake news", ok.Message, StringComparison.Ordinal);

        var refused = await UsenetServerTester.TestAsync(Server(server, 0, "anna", "nope"));
        Assert.False(refused.Ok);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var closed = await UsenetServerTester.TestAsync(new UsenetServerSettings(9, "gone", "127.0.0.1", port, false, false, null, null, 1, 0, 0));
        Assert.False(closed.Ok);
    }

    [Fact]
    public void Recovery_volumes_are_chosen_smallest_first_until_they_cover_the_missing_bytes()
    {
        var files = new[] { "x.vol00+01.par2", "x.vol01+02.par2", "x.vol03+04.par2", "x.vol07+08.par2" }
            .Select((name, i) => new NzbFile(name, name, null, null, [], [new NzbSegment(1, (i + 1) * 100L, $"{i}@x")]))
            .ToList();
        var nzb = new NzbDocument(files, new Dictionary<string, string>());
        Assert.Equal([0, 1], UsenetDownloader.ChooseRecovery(nzb, [0, 1, 2, 3], 200));
        Assert.Equal([0, 1, 2, 3], UsenetDownloader.ChooseRecovery(nzb, [3, 2, 1, 0], 5000));
    }
}

/// <summary>
/// Enough of a news server for the tests: the greeting, AUTHINFO USER/PASS (when a user is set), BODY with dot-stuffing, 430 for an article it does not have,
/// 480 for BODY before the sign-in, QUIT. Counts the bodies it sent.
/// </summary>
internal sealed class FakeNntpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly IReadOnlyDictionary<string, byte[]> _articles;
    private readonly string? _user;
    private readonly string? _password;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<TcpClient> _clients = [];
    private readonly Task _accept;
    private int _bodies;

    public FakeNntpServer(IReadOnlyDictionary<string, byte[]> articles, string? user = null, string? password = null)
    {
        _articles = articles;
        _user = user;
        _password = password;
        _listener.Start();
        _accept = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Bodies => Volatile.Read(ref _bodies);

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _clients.Add(client);
                _ = ServeAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // stopped
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.Latin1);
            async Task Send(string line) => await stream.WriteAsync(Encoding.Latin1.GetBytes(line + "\r\n"), _stop.Token);

            await Send("200 fake news server ready");
            string? givenUser = null;
            var signedIn = _user is null;
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                if (line.StartsWith("AUTHINFO USER ", StringComparison.Ordinal))
                {
                    givenUser = line[14..];
                    await Send("381 password please");
                }
                else if (line.StartsWith("AUTHINFO PASS ", StringComparison.Ordinal))
                {
                    signedIn = givenUser == _user && line[14..] == _password;
                    await Send(signedIn ? "281 welcome" : "481 rejected");
                }
                else if (line.StartsWith("BODY <", StringComparison.Ordinal))
                {
                    var id = line[6..^1];
                    if (!signedIn)
                    {
                        await Send("480 sign in first");
                    }
                    else if (_articles.TryGetValue(id, out var body))
                    {
                        Interlocked.Increment(ref _bodies);
                        await Send($"222 0 <{id}>");
                        await stream.WriteAsync(DotStuff(body), _stop.Token);
                        await Send(".");
                    }
                    else
                    {
                        await Send("430 no such article");
                    }
                }
                else if (line == "QUIT")
                {
                    await Send("205 bye");
                    break;
                }
                else
                {
                    await Send("500 unknown");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // the client went away
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>A line that starts with a dot gets a second one (RFC 3977).</summary>
    private static byte[] DotStuff(byte[] body)
    {
        var output = new MemoryStream();
        var lineStart = true;
        foreach (var b in body)
        {
            if (lineStart && b == (byte)'.')
            {
                output.WriteByte((byte)'.');
            }

            output.WriteByte(b);
            lineStart = b == (byte)'\n';
        }

        return output.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        foreach (var client in _clients)
        {
            client.Dispose();
        }

        await _accept;
        _stop.Dispose();
    }
}
