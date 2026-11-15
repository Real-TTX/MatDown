using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using MatDown.Localization;

namespace MatDown.Services.Downloads.Usenet;

/// <summary>The settings of one news server for a job (the password decrypted).</summary>
public sealed record UsenetServerSettings(
    long Id,
    string Name,
    string Host,
    int Port,
    bool UseSsl,
    bool AcceptAnyCertificate,
    string? Username,
    string? Password,
    int Connections,
    int Priority,
    int RetentionDays);

/// <summary>What went wrong with a news server.</summary>
public enum NntpError
{
    Dns,
    Refused,
    Tls,
    Auth,
    Timeout,
    Protocol,
    Closed,
}

/// <summary>A news server failed; the message is a sentence for a person.</summary>
public sealed class NntpException(NntpError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public NntpError Error { get; } = error;
}

/// <summary>
/// One connection to a news server (RFC 3977, AUTHINFO of RFC 4643): TCP, optionally TLS, the greeting (200/201), the sign-in with AUTHINFO USER/PASS, and
/// <c>BODY &lt;message-id&gt;</c> with its multi-line answer read into a pooled buffer (dot-unstuffed, lines ending in <c>\n</c>). Every command has a timeout;
/// a connection that broke or timed out is <see cref="IsBroken"/> and is not used again.
/// </summary>
public sealed class NntpConnection : IAsyncDisposable
{
    private const int MaxLine = 64 * 1024;

    private readonly UsenetServerSettings _server;
    private readonly TimeSpan _timeout;
    private readonly byte[] _buffer = new byte[128 * 1024];
    private TcpClient? _client;
    private Stream? _stream;
    private int _start;
    private int _end;

    public NntpConnection(UsenetServerSettings server, TimeSpan? timeout = null)
    {
        _server = server;
        _timeout = timeout ?? TimeSpan.FromSeconds(60);
    }

    public UsenetServerSettings Server => _server;

    /// <summary>The greeting of the server (its first line without the code).</summary>
    public string? Welcome { get; private set; }

    public bool IsBroken { get; private set; }

    public bool IsConnected => _stream is not null && !IsBroken;

    /// <summary>Connects, reads the greeting and signs in (when the server has a user name).</summary>
    public async Task ConnectAsync(CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        try
        {
            _client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
            await _client.ConnectAsync(_server.Host, _server.Port, timeout.Token);
            Stream stream = _client.GetStream();
            if (_server.UseSsl)
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                var options = new SslClientAuthenticationOptions { TargetHost = _server.Host };
                if (_server.AcceptAnyCertificate)
                {
                    options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                }

                await ssl.AuthenticateAsClientAsync(options, timeout.Token);
                stream = ssl;
            }

            _stream = stream;
            var (code, text) = await ReadStatusAsync(timeout.Token);
            if (code is not (200 or 201))
            {
                throw new NntpException(NntpError.Protocol, Text.T("Usenet.Error.Greeting", _server.Name, $"{code} {text}"));
            }

            Welcome = text;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
        {
            throw Broken(NntpError.Dns, Text.T("Usenet.Error.Dns", _server.Host), ex);
        }
        catch (SocketException ex)
        {
            throw Broken(NntpError.Refused, Text.T("Usenet.Error.Refused", _server.Host, _server.Port, ex.Message), ex);
        }
        catch (System.Security.Authentication.AuthenticationException ex)
        {
            throw Broken(NntpError.Tls, Text.T("Usenet.Error.Tls", _server.Host, ex.Message), ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw Broken(NntpError.Timeout, Text.T("Usenet.Error.Timeout", _server.Name), ex);
        }
        catch (IOException ex)
        {
            throw Broken(NntpError.Closed, Text.T("Usenet.Error.Closed", _server.Name, ex.Message), ex);
        }

        if (!string.IsNullOrEmpty(_server.Username))
        {
            await AuthenticateAsync(ct);
        }
    }

    /// <summary>AUTHINFO USER and PASS: 281 signed in, 381 asks for the password, 481/482/502 refused.</summary>
    public async Task AuthenticateAsync(CancellationToken ct)
    {
        var (code, text) = await CommandAsync("AUTHINFO USER " + _server.Username, ct);
        if (code == 381)
        {
            (code, text) = await CommandAsync("AUTHINFO PASS " + (_server.Password ?? string.Empty), ct);
        }

        if (code != 281)
        {
            IsBroken = true;
            throw new NntpException(NntpError.Auth, Text.T("Usenet.Error.Auth", _server.Name, $"{code} {text}".Trim()));
        }
    }

    /// <summary>
    /// Reads the body of an article into <paramref name="output"/> (cleared first). True: it is there; false: the server does not have it (430, 423).
    /// A server that asks for a sign-in (480) is signed in again once.
    /// </summary>
    public async Task<bool> BodyAsync(string messageId, PooledBuffer output, CancellationToken ct)
    {
        output.Clear();
        var id = messageId.Trim().Trim('<', '>');
        for (var attempt = 0; ; attempt++)
        {
            var (code, text) = await CommandAsync($"BODY <{id}>", ct);
            switch (code)
            {
                case 222:
                    await ReadBodyAsync(output, ct);
                    return true;
                case 430 or 423 or 420:
                    return false;
                case 480 when attempt == 0 && !string.IsNullOrEmpty(_server.Username):
                    await AuthenticateAsync(ct);
                    continue;
                case 480:
                    IsBroken = true;
                    throw new NntpException(NntpError.Auth, Text.T("Usenet.Error.Auth", _server.Name, $"{code} {text}"));
                case 400 or 502:
                    // the server closes the connection (too many connections, the account is used up)
                    IsBroken = true;
                    throw new NntpException(NntpError.Closed, Text.T("Usenet.Error.Closed", _server.Name, $"{code} {text}"));
                default:
                    IsBroken = true;
                    throw new NntpException(NntpError.Protocol, Text.T("Usenet.Error.Protocol", _server.Name, $"{code} {text}"));
            }
        }
    }

    /// <summary>Sends one line and reads the status line of the answer.</summary>
    private async Task<(int Code, string Text)> CommandAsync(string line, CancellationToken ct)
    {
        if (_stream is null || IsBroken)
        {
            throw new NntpException(NntpError.Closed, Text.T("Usenet.Error.Closed", _server.Name, "-"));
        }

        using var timeout = Timeout(ct);
        try
        {
            await _stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), timeout.Token);
            await _stream.FlushAsync(timeout.Token);
            return await ReadStatusAsync(timeout.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw Broken(NntpError.Timeout, Text.T("Usenet.Error.Timeout", _server.Name), ex);
        }
        catch (OperationCanceledException)
        {
            IsBroken = true; // a half-read answer would confuse the next command
            throw;
        }
        catch (IOException ex)
        {
            throw Broken(NntpError.Closed, Text.T("Usenet.Error.Closed", _server.Name, ex.Message), ex);
        }
    }

    private async Task<(int Code, string Text)> ReadStatusAsync(CancellationToken ct)
    {
        var (start, length) = await ReadLineAsync(ct);
        var line = Encoding.Latin1.GetString(_buffer, start, length);
        if (line.Length < 3 || !int.TryParse(line.AsSpan(0, 3), out var code))
        {
            throw Broken(NntpError.Protocol, Text.T("Usenet.Error.Protocol", _server.Name, line.Length > 80 ? line[..80] : line));
        }

        return (code, line.Length > 4 ? line[4..].Trim() : string.Empty);
    }

    /// <summary>The lines of a multi-line answer up to the line with a single dot; a line that starts with two dots loses one.</summary>
    private async Task ReadBodyAsync(PooledBuffer output, CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        try
        {
            while (true)
            {
                var (start, length) = await ReadLineAsync(timeout.Token);
                var line = _buffer.AsSpan(start, length);
                if (line.Length == 1 && line[0] == (byte)'.')
                {
                    return;
                }

                if (line.Length >= 2 && line[0] == (byte)'.' && line[1] == (byte)'.')
                {
                    line = line[1..];
                }

                output.Write(line);
                output.WriteByte((byte)'\n');
                timeout.CancelAfter(_timeout); // a long article is fine as long as bytes keep coming
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw Broken(NntpError.Timeout, Text.T("Usenet.Error.Timeout", _server.Name), ex);
        }
        catch (OperationCanceledException)
        {
            IsBroken = true;
            throw;
        }
        catch (IOException ex)
        {
            throw Broken(NntpError.Closed, Text.T("Usenet.Error.Closed", _server.Name, ex.Message), ex);
        }
    }

    /// <summary>The next line in the buffer without its CR LF: its start and length (valid until the next read).</summary>
    private async ValueTask<(int Start, int Length)> ReadLineAsync(CancellationToken ct)
    {
        var scanned = 0;
        while (true)
        {
            var newline = Array.IndexOf(_buffer, (byte)'\n', _start + scanned, _end - _start - scanned);
            if (newline >= 0)
            {
                var start = _start;
                var length = newline - _start;
                _start = newline + 1;
                if (length > 0 && _buffer[start + length - 1] == (byte)'\r')
                {
                    length--;
                }

                return (start, length);
            }

            scanned = _end - _start;
            if (scanned >= MaxLine)
            {
                throw Broken(NntpError.Protocol, Text.T("Usenet.Error.Protocol", _server.Name, "line too long"));
            }

            // move what is left to the front, then read more
            if (_start > 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }

            var read = await _stream!.ReadAsync(_buffer.AsMemory(_end), ct);
            if (read == 0)
            {
                throw Broken(NntpError.Closed, Text.T("Usenet.Error.Closed", _server.Name, "EOF"));
            }

            _end += read;
        }
    }

    private CancellationTokenSource Timeout(CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(_timeout);
        return source;
    }

    private NntpException Broken(NntpError error, string message, Exception? inner = null)
    {
        IsBroken = true;
        return new NntpException(error, message, inner);
    }

    public async ValueTask DisposeAsync()
    {
        if (_stream is not null && !IsBroken)
        {
            try
            {
                using var quit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _stream.WriteAsync("QUIT\r\n"u8.ToArray(), quit.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // the server is gone already
            }
        }

        if (_stream is not null)
        {
            await _stream.DisposeAsync();
        }

        _client?.Dispose();
        _stream = null;
    }
}
