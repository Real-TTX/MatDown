using System.Text.Json;
using System.Text.Json.Serialization;
using MatDown.Data;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Auth;

/// <summary>
/// The data of a person under the GDPR: the export of everything that is about them (Art. 15 and 20, a JSON file), and the erasure of the account (Art. 17).
/// <para>
/// The export holds the account and its settings, the downloads the person added (name, source, state, size, dates), the library items they added, the names of
/// their API keys, their activity and their sessions. No secret: no password hash, no token, no hash of a key.
/// </para>
/// <para>
/// The erasure deletes the account with its sessions and API keys for good. Downloads and library items the person added stay (they belong to the installation),
/// without their name.
/// </para>
/// </summary>
public sealed class AccountDataService(AppDbContext db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The export as JSON (UTF-8).</summary>
    public async Task<byte[]> ExportAsync(long userId, CancellationToken ct = default)
    {
        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == userId, ct);
        var export = new
        {
            Format = "MatDown export 1",
            ExportedAt = DateTime.UtcNow,
            Account = new
            {
                user.Email,
                user.DisplayName,
                user.Role,
                user.TimeZone,
                user.Language,
                user.Theme,
                user.Scheme,
                user.MailOnComplete,
                user.MailOnFailure,
                user.CreateDate,
                user.LastLoginDate,
                LinkedWithMatIdentity = user.ExternalSubject != null,
            },
            Downloads = await db.DownloadJobs.AsNoTracking().Where(j => j.CreateUserId == userId).OrderBy(j => j.CreateDate)
                .Select(j => new { j.Name, j.Kind, j.Source, j.Status, j.TotalBytes, j.CreateDate, j.CompletedDate, j.StoragePath }).ToListAsync(ct),
            LibraryItems = await db.LibraryItems.AsNoTracking().Where(i => i.CreateUserId == userId).OrderBy(i => i.Title)
                .Select(i => new { i.MediaType, i.Title, i.Creator, i.Year, i.Status, i.SubscriptionUrl, i.CreateDate }).ToListAsync(ct),
            ApiKeys = await db.ApiKeys.AsNoTracking().Where(k => k.UserId == userId).Select(k => new { k.Name, k.CanWrite, k.CreateDate, k.LastUsedDate, k.ExpiresDate }).ToListAsync(ct),
            Activity = await db.Activities.AsNoTracking().Where(a => a.UserId == userId).OrderByDescending(a => a.OccurredDate).Take(5000)
                .Select(a => new { a.OccurredDate, a.Action, a.Target, a.Detail }).ToListAsync(ct),
            Sessions = await db.Sessions.AsNoTracking().Where(s => s.UserId == userId)
                .Select(s => new { s.CreateDate, s.LastSeenDate, s.ExpiresDate, s.IsRevoked, s.UserAgent, s.IpAddress }).ToListAsync(ct),
        };

        return JsonSerializer.SerializeToUtf8Bytes(export, Json);
    }

    /// <summary>Erases the account for good (see the class). The caller checks the password and that it is not the last administrator.</summary>
    public async Task EraseAsync(long userId, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // what the person added stays, without their name
        await db.DownloadJobs.Where(j => j.CreateUserId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreateUserId, (long?)null), ct);
        await db.LibraryItems.IgnoreQueryFilters().Where(i => i.CreateUserId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreateUserId, (long?)null), ct);
        await db.Activities.Where(a => a.UserId == userId).ExecuteDeleteAsync(ct);

        // the account (sessions, API keys and the access to storages go with it)
        await db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Is the person the last active administrator (who must not go, or nobody can run the installation)?</summary>
    public async Task<bool> IsLastAdminAsync(long userId)
        => await db.Users.AnyAsync(u => u.Id == userId && u.Role == UserRole.Admin && u.IsActive)
           && !await db.Users.AnyAsync(u => u.Id != userId && u.Role == UserRole.Admin && u.IsActive);
}
