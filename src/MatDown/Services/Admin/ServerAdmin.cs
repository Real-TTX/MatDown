using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using MatDown.Services.Downloads.Usenet;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Admin;

public sealed record ServerRow(long Id, string Name, string Host, int Port, bool UseSsl, int Connections, int Priority, int RetentionDays, bool IsEnabled, DateTime? LastCheckDate,
    string? LastProblem);

/// <summary>A news server for its edit page: everything but the password, of which only <see cref="HasPassword"/> is told.</summary>
public sealed record ServerDetail(long Id, string Name, string Host, int Port, bool UseSsl, bool AcceptAnyCertificate, string? Username, bool HasPassword, int Connections, int Priority,
    int RetentionDays, bool IsEnabled, DateTime? LastCheckDate, string? LastProblem, string? Note);

/// <summary>The form of a news server as it comes from the page. An empty <see cref="Password"/> keeps the stored one; <see cref="ClearPassword"/> removes it.</summary>
public sealed record ServerInput(string Name, string Host, int Port, bool UseSsl, bool AcceptAnyCertificate, string? Username, string? Password, bool ClearPassword, int Connections,
    int Priority, int RetentionDays, bool IsEnabled, string? Note);

/// <summary>
/// The news servers of the Usenet downloader (like the servers of SABnzbd), for administrators: list, edit, delete, test. The password is encrypted with the protector
/// <c>MatDown.Servers</c> (the one the downloader uses) and never leaves this class.
/// </summary>
public static class ServerAdmin
{
    public const string Purpose = "MatDown.Servers";

    public static async Task<AdminList<ServerRow>?> ListAsync(AppDbContext db, long adminId, AdminCriteria criteria, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var all = await db.UsenetServers.AsNoTracking()
            .Select(s => new ServerRow(s.Id, s.Name, s.Host, s.Port, s.UseSsl, s.Connections, s.Priority, s.RetentionDays, s.IsEnabled, s.LastCheckDate, s.LastProblem))
            .ToListAsync(ct);
        var query = all.Where(s => AdminCommon.Matches(criteria.Search, s.Name, s.Host))
            .Where(s => criteria.State switch
            {
                "enabled" => s.IsEnabled,
                "disabled" => !s.IsEnabled,
                "problem" => s.LastProblem is not null,
                _ => true,
            });
        query = (criteria.Sort, criteria.Descending) switch
        {
            ("priority", false) => query.OrderBy(s => s.Priority).ThenBy(s => s.Name),
            ("priority", true) => query.OrderByDescending(s => s.Priority).ThenBy(s => s.Name),
            ("connections", false) => query.OrderBy(s => s.Connections).ThenBy(s => s.Name),
            ("connections", true) => query.OrderByDescending(s => s.Connections).ThenBy(s => s.Name),
            (_, true) => query.OrderByDescending(s => s.Name, StringComparer.OrdinalIgnoreCase),
            _ => query.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
        };
        return AdminCommon.Page(all, query, criteria);
    }

    public static async Task<ServerDetail?> GetAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        return await db.UsenetServers.AsNoTracking().Where(s => s.Id == id)
            .Select(s => new ServerDetail(s.Id, s.Name, s.Host, s.Port, s.UseSsl, s.AcceptAnyCertificate, s.Username, s.PasswordProtected != null, s.Connections, s.Priority,
                s.RetentionDays, s.IsEnabled, s.LastCheckDate, s.LastProblem, s.Note))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Creates (<paramref name="id"/> null) or changes a news server.</summary>
    public static async Task<AdminSaved> SaveAsync(AppDbContext db, IDataProtectionProvider protection, long adminId, long? id, ServerInput input, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return AdminSaved.Denied();
        }

        UsenetServer? server = null;
        if (id is { } existing && (server = await db.UsenetServers.FirstOrDefaultAsync(s => s.Id == existing, ct)) is null)
        {
            return AdminSaved.Denied();
        }

        var (values, errors) = Check(input);
        if (errors.Count > 0)
        {
            return AdminSaved.Invalid(errors);
        }

        var created = server is null;
        server ??= new UsenetServer();
        Apply(server, values);
        if (input.ClearPassword)
        {
            server.PasswordProtected = null;
        }
        else if (!string.IsNullOrEmpty(input.Password))
        {
            server.PasswordProtected = protection.CreateProtector(Purpose).Protect(input.Password);
        }

        if (created)
        {
            db.UsenetServers.Add(server);
        }

        ActivityLog.Add(db, adminId, "server", server.Name, created ? "create" : "change");
        await db.SaveChangesAsync(ct);
        return AdminSaved.Done(server.Id);
    }

    public static async Task<bool> DeleteAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return false;
        }

        var server = await db.UsenetServers.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (server is null)
        {
            return false;
        }

        db.UsenetServers.Remove(server);
        ActivityLog.Add(db, adminId, "server", server.Name, "delete");
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Tests the values of the form (an empty password: the stored one) without saving them; for an existing server the outcome is kept.</summary>
    public static async Task<Outcome<(bool Ok, string Message)>> TestAsync(AppDbContext db, IDataProtectionProvider protection, long adminId, long? id, ServerInput input,
        CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return Outcome<(bool, string)>.Denied();
        }

        UsenetServer? stored = null;
        if (id is { } existing && (stored = await db.UsenetServers.FirstOrDefaultAsync(s => s.Id == existing, ct)) is null)
        {
            return Outcome<(bool, string)>.Denied();
        }

        var (values, errors) = Check(input);
        if (errors.Count > 0)
        {
            return Outcome<(bool, string)>.Fail(errors[0].Message, errors[0].Field);
        }

        var password = input.ClearPassword ? null : !string.IsNullOrEmpty(input.Password) ? input.Password : Unprotect(protection, stored?.PasswordProtected);
        var probe = new UsenetServer { Id = stored?.Id ?? 0 };
        Apply(probe, values);
        var result = await UsenetServerTester.TestAsync(probe, password, ct);
        if (stored is not null)
        {
            stored.LastCheckDate = DateTime.UtcNow;
            stored.LastProblem = result.Ok ? null : result.Message.Length > 500 ? result.Message[..500] : result.Message;
            await db.SaveChangesAsync(ct);
        }

        return Outcome<(bool, string)>.Success(result);
    }

    private static (ServerInput Values, List<FieldError> Errors) Check(ServerInput input)
    {
        var errors = new List<FieldError>();
        var host = AdminCommon.Clean(input.Host, 255);
        if (!AdminCommon.IsHost(host))
        {
            errors.Add(new FieldError(nameof(ServerInput.Host), Text.T("Servers.Error.Host")));
        }

        if (input.Port is < 1 or > 65535)
        {
            errors.Add(new FieldError(nameof(ServerInput.Port), Text.T("Servers.Error.Port")));
        }

        if (input.Connections is < 1 or > 100)
        {
            errors.Add(new FieldError(nameof(ServerInput.Connections), Text.T("Servers.Error.Connections")));
        }

        if (input.Priority is < 0 or > 99)
        {
            errors.Add(new FieldError(nameof(ServerInput.Priority), Text.T("Servers.Error.Priority")));
        }

        if (input.RetentionDays is < 0 or > 100_000)
        {
            errors.Add(new FieldError(nameof(ServerInput.RetentionDays), Text.T("Servers.Error.Retention")));
        }

        var values = input with
        {
            Name = AdminCommon.Clean(input.Name, 120) ?? host ?? string.Empty,
            Host = host ?? string.Empty,
            Username = AdminCommon.Clean(input.Username, 255),
            Note = AdminCommon.Clean(input.Note, 1000),
        };
        return (values, errors);
    }

    private static void Apply(UsenetServer server, ServerInput values)
    {
        server.Name = values.Name;
        server.Host = values.Host;
        server.Port = values.Port;
        server.UseSsl = values.UseSsl;
        server.AcceptAnyCertificate = values.AcceptAnyCertificate;
        server.Username = values.Username;
        server.Connections = values.Connections;
        server.Priority = values.Priority;
        server.RetentionDays = values.RetentionDays;
        server.IsEnabled = values.IsEnabled;
        server.Note = values.Note;
    }

    private static string? Unprotect(IDataProtectionProvider protection, string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return null;
        }

        try
        {
            return protection.CreateProtector(Purpose).Unprotect(secret);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
