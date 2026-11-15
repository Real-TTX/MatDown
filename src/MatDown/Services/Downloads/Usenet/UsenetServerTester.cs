using MatDown.Data;
using MatDown.Localization;

namespace MatDown.Services.Downloads.Usenet;

/// <summary>
/// Checks a news server like the "Test server" button of SABnzbd: it connects (TLS when set), reads the greeting and signs in. The answer is a sentence for the
/// page: what worked, or why not (the name could not be found, the connection was refused, TLS failed, the sign-in was refused, no answer in time).
/// </summary>
public static class UsenetServerTester
{
    /// <summary>Tests a server as it is stored (<paramref name="password"/> decrypted by the caller; null = none).</summary>
    public static Task<(bool Ok, string Message)> TestAsync(UsenetServer server, string? password, CancellationToken ct = default)
        => TestAsync(UsenetServerPool.ToSettings(server, password), ct);

    public static async Task<(bool Ok, string Message)> TestAsync(UsenetServerSettings server, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(server.Host) || server.Port is < 1 or > 65535)
        {
            return (false, Text.T("Usenet.Error.Dns", server.Host));
        }

        await using var connection = new NntpConnection(server, TimeSpan.FromSeconds(20));
        try
        {
            await connection.ConnectAsync(ct);
        }
        catch (NntpException ex)
        {
            return (false, ex.Message);
        }

        var welcome = string.IsNullOrWhiteSpace(connection.Welcome) ? "-" : connection.Welcome;
        return (true, string.IsNullOrEmpty(server.Username) ? Text.T("Usenet.Test.OkNoAuth", welcome) : Text.T("Usenet.Test.Ok", welcome));
    }
}
