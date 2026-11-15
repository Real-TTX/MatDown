using System.Collections.Concurrent;
using System.Security.Cryptography;
using MatDown.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Downloads.Usenet;

/// <summary>How the fetch of one article ended.</summary>
public enum ArticleOutcome
{
    /// <summary>A server had it: the body is in the buffer.</summary>
    Found,

    /// <summary>Every server that was asked said it does not have it.</summary>
    Missing,

    /// <summary>No server could be asked (all broken, signed out or unreachable).</summary>
    Failed,
}

/// <summary>
/// The connections of one job to the news servers (like the server list of SABnzbd). Each server allows <see cref="UsenetServerSettings.Connections"/> at the same
/// time; connections are kept and reused for the next article and closed when the pool is disposed (the end of the job). An article is asked from the servers of
/// the lowest priority first; when all of them miss it (430), the next priority (a backup or fill server) is asked. A server whose retention is shorter than the age
/// of the article is skipped. A server that refuses the sign-in is left out for the rest of the job; one that cannot be reached is tried again after a pause.
/// </summary>
public sealed class UsenetServerPool : IAsyncDisposable
{
    /// <summary>The purpose of the DataProtection key the administration encrypts the passwords of the servers with.</summary>
    public const string ProtectionPurpose = "MatDown.Servers";

    private readonly IReadOnlyList<ServerSlot> _servers;
    private readonly IReadOnlyList<IGrouping<int, ServerSlot>> _groups;
    private readonly Action<string>? _log;

    public UsenetServerPool(IEnumerable<UsenetServerSettings> servers, Action<string>? log = null, TimeSpan? timeout = null)
    {
        _servers = servers.Where(s => s.Connections > 0).Select(s => new ServerSlot(s, timeout)).ToList();
        _groups = _servers.GroupBy(s => s.Settings.Priority).OrderBy(g => g.Key).ToList();
        _log = log;
    }

    /// <summary>The enabled servers of the database, the passwords decrypted.</summary>
    public static async Task<IReadOnlyList<UsenetServerSettings>> LoadAsync(AppDbContext db, IDataProtectionProvider protection, CancellationToken ct)
    {
        var protector = protection.CreateProtector(ProtectionPurpose);
        var rows = await db.UsenetServers.AsNoTracking().Where(s => s.IsEnabled).OrderBy(s => s.Priority).ThenBy(s => s.Id).ToListAsync(ct);
        return rows.Select(s => ToSettings(s, Unprotect(protector, s.PasswordProtected))).ToList();
    }

    /// <summary>The settings of a server row with its password (decrypted by the caller).</summary>
    public static UsenetServerSettings ToSettings(UsenetServer s, string? password)
        => new(s.Id, s.Name, s.Host.Trim(), s.Port, s.UseSsl, s.AcceptAnyCertificate, s.Username, password, Math.Clamp(s.Connections, 1, 100), s.Priority, s.RetentionDays);

    private static string? Unprotect(IDataProtector protector, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return protector.Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null; // the keys of the volume changed: the server is asked without a password and refuses, which says what is wrong
        }
    }

    public bool IsEmpty => _servers.Count == 0;

    /// <summary>The connections of the servers of the lowest priority: the number of workers that keeps them all busy.</summary>
    public int PrimaryConnections => _groups.Count == 0 ? 0 : _groups[0].Sum(s => s.Settings.Connections);

    /// <summary>The servers that refused the sign-in (left out for the rest of the job).</summary>
    public IReadOnlyList<string> RefusedServers => _servers.Where(s => s.Refused).Select(s => s.Settings.Name).ToList();

    /// <summary>Every server refused the sign-in: nothing can be downloaded.</summary>
    public bool AllRefused => _servers.Count > 0 && _servers.All(s => s.Refused);

    /// <summary>The last error of a server that could not be asked, for the message of a job that fails because no server works.</summary>
    public string? LastError => _servers.Select(s => s.LastError).LastOrDefault(e => e is not null);

    /// <summary>Fetches the body of an article into <paramref name="output"/> (see the class for the order of the servers).</summary>
    public async Task<ArticleOutcome> FetchAsync(string messageId, DateTime? posted, PooledBuffer output, CancellationToken ct)
    {
        var anyAsked = false;
        foreach (var group in _groups)
        {
            foreach (var server in group)
            {
                if (server.Refused || server.IsResting || !server.Keeps(posted))
                {
                    continue;
                }

                for (var attempt = 0; attempt < 2; attempt++)
                {
                    NntpConnection connection;
                    try
                    {
                        connection = await server.RentAsync(ct);
                    }
                    catch (NntpException ex)
                    {
                        server.Failed(ex);
                        _log?.Invoke($"{server.Settings.Name}: {ex.Message}");
                        break;
                    }

                    try
                    {
                        var found = await connection.BodyAsync(messageId, output, ct);
                        server.Return(connection);
                        anyAsked = true;
                        if (found)
                        {
                            server.Succeeded();
                            return ArticleOutcome.Found;
                        }

                        break; // missing here: the next server
                    }
                    catch (NntpException ex)
                    {
                        server.Return(connection);
                        server.Failed(ex);
                        if (ex.Error == NntpError.Auth)
                        {
                            _log?.Invoke($"{server.Settings.Name}: {ex.Message}");
                            break;
                        }

                        // a broken connection: one more try with a new one
                    }
                    catch
                    {
                        server.Return(connection);
                        throw;
                    }
                }
            }
        }

        return anyAsked ? ArticleOutcome.Missing : ArticleOutcome.Failed;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>One server of the pool: its free connections, the limit, and whether it refused or is resting after errors.</summary>
    private sealed class ServerSlot(UsenetServerSettings settings, TimeSpan? timeout) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _limit = new(settings.Connections, settings.Connections);
        private readonly ConcurrentBag<NntpConnection> _idle = [];
        private int _errors;
        private long _restUntil;

        public UsenetServerSettings Settings { get; } = settings;

        public bool Refused { get; private set; }

        public string? LastError { get; private set; }

        public bool IsResting => DateTime.UtcNow.Ticks < Interlocked.Read(ref _restUntil);

        /// <summary>The retention of the server covers an article of that date (no date or no retention: yes).</summary>
        public bool Keeps(DateTime? posted)
            => Settings.RetentionDays <= 0 || posted is null || posted.Value >= DateTime.UtcNow.AddDays(-Settings.RetentionDays);

        public async Task<NntpConnection> RentAsync(CancellationToken ct)
        {
            await _limit.WaitAsync(ct);
            while (_idle.TryTake(out var idle))
            {
                if (idle.IsConnected)
                {
                    return idle;
                }

                await idle.DisposeAsync();
            }

            var connection = new NntpConnection(Settings, timeout);
            try
            {
                await connection.ConnectAsync(ct);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                _limit.Release();
                throw;
            }
        }

        public void Return(NntpConnection connection)
        {
            if (connection.IsConnected)
            {
                _idle.Add(connection);
            }
            else
            {
                _ = connection.DisposeAsync().AsTask();
            }

            _limit.Release();
        }

        public void Succeeded() => Interlocked.Exchange(ref _errors, 0);

        /// <summary>A refused sign-in leaves the server out; three errors in a row let it rest for 30 seconds.</summary>
        public void Failed(NntpException ex)
        {
            LastError = ex.Message;
            if (ex.Error == NntpError.Auth)
            {
                Refused = true;
                return;
            }

            if (Interlocked.Increment(ref _errors) >= 3)
            {
                Interlocked.Exchange(ref _restUntil, DateTime.UtcNow.AddSeconds(30).Ticks);
                Interlocked.Exchange(ref _errors, 0);
            }
        }

        public async ValueTask DisposeAsync()
        {
            while (_idle.TryTake(out var connection))
            {
                await connection.DisposeAsync();
            }
        }
    }
}
