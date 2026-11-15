using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Downloads;
using MatPlatform;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services;

/// <summary>The numbers of the installation (the dashboard, the platform tiles, the admin page System).</summary>
public sealed record InstanceSnapshot(
    int Users,
    int Admins,
    int Queued,
    int Running,
    int CompletedLast7Days,
    int FailedLast7Days,
    long DownloadedBytesLast7Days,
    int LibraryItems,
    int Wanted,
    int Subscriptions,
    int Indexers,
    int Servers,
    int Storages,
    long FreeBytes,
    DateTime? LastActivityUtc);

/// <summary>
/// The settings of the system (admin page System and the platform contract). <see cref="PublicUrl"/> is the address in force: the value of <c>MAT_PUBLIC_URL</c> while it
/// is set (then <see cref="PublicUrlFixed"/>), else the stored one.
/// </summary>
public sealed record SystemSettings(bool RegistrationOpen, string? PublicUrl, bool PublicUrlFixed = false);

/// <summary>What the housekeeping removed.</summary>
public sealed record CleanUpResult(int Sessions, int History, int Folders);

/// <summary>
/// The installation as a whole: its numbers, the settings of the system (registration, public address), the state of the database and the housekeeping. The admin page
/// System, the platform contract (<c>Platform/MatDownPlatform</c>) and the background housekeeping go through it. A broker such as Mattiverse may set the public address
/// (<c>MAT_PUBLIC_URL</c>): then it wins and the stored value stays as it is.
/// </summary>
public sealed class InstanceService(AppDbContext db, AccountService accounts, DownloadFolders folders, MatPlatformSettings platform)
{
    /// <summary>The public address in force: <c>MAT_PUBLIC_URL</c>, else the stored one; null = the address of the request.</summary>
    public static string? PublicUrlOf(SystemSetting s, MatPlatformSettings platform) => platform.AppPublicUrl ?? NormalizePublicUrl(s.PublicUrl);

    /// <summary>Can the database be reached (the health check)?</summary>
    public async Task<bool> CanConnectAsync(CancellationToken ct = default)
    {
        try
        {
            return await db.Database.CanConnectAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Can the download folders be written (the health check)?</summary>
    public bool CanWriteFiles() => folders.CanWrite();

    public async Task<InstanceSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        var weekAgo = DateTime.UtcNow.AddDays(-7);
        return new InstanceSnapshot(
            Users: await db.Users.CountAsync(u => u.IsActive, ct),
            Admins: await db.Users.CountAsync(u => u.IsActive && u.Role == UserRole.Admin, ct),
            Queued: await db.DownloadJobs.CountAsync(j => j.Status == DownloadStatus.Queued || j.Status == DownloadStatus.Paused, ct),
            Running: await db.DownloadJobs.CountAsync(j => j.Status > DownloadStatus.Paused && j.Status < DownloadStatus.Completed, ct),
            CompletedLast7Days: await db.DownloadJobs.CountAsync(j => j.Status == DownloadStatus.Completed && j.CompletedDate >= weekAgo, ct),
            FailedLast7Days: await db.DownloadJobs.CountAsync(j => j.Status == DownloadStatus.Failed && j.CompletedDate >= weekAgo, ct),
            DownloadedBytesLast7Days: await db.DownloadJobs.Where(j => j.CompletedDate >= weekAgo).SumAsync(j => j.DownloadedBytes, ct),
            LibraryItems: await db.LibraryItems.CountAsync(ct),
            Wanted: await db.LibraryItems.CountAsync(i => i.Status == LibraryStatus.Wanted && i.Monitored && i.SubscriptionUrl == null, ct),
            Subscriptions: await db.LibraryItems.CountAsync(i => i.SubscriptionUrl != null, ct),
            Indexers: await db.Indexers.CountAsync(i => i.IsEnabled, ct),
            Servers: await db.UsenetServers.CountAsync(s => s.IsEnabled, ct),
            Storages: await db.StorageLocations.CountAsync(l => l.IsActive, ct),
            FreeBytes: folders.FreeSpace(),
            LastActivityUtc: await db.Activities.MaxAsync(a => (DateTime?)a.OccurredDate, ct));
    }

    public Task<bool> AnyUserAsync() => accounts.AnyUserAsync();

    /// <summary>Where the data is: <c>PostgreSQL host:port/database</c> (for the admin page; never in the platform API).</summary>
    public string DatabaseName()
    {
        var cs = new Npgsql.NpgsqlConnectionStringBuilder(db.Database.GetConnectionString());
        return $"PostgreSQL {cs.Host}:{cs.Port}/{cs.Database}";
    }

    /// <summary>Whether sign-up is open and the public address in force (null = the address of the request).</summary>
    public async Task<(bool RegistrationOpen, string? PublicUrl)> SettingsAsync()
    {
        var s = await accounts.SettingsAsync();
        return (s.RegistrationOpen, PublicUrlOf(s, platform));
    }

    public async Task<SystemSettings> SystemSettingsAsync()
    {
        var s = await accounts.SettingsAsync();
        return new SystemSettings(s.RegistrationOpen, PublicUrlOf(s, platform), platform.AppPublicUrl is not null);
    }

    /// <summary>
    /// Saves the settings of the system; a <c>null</c> leaves a value as it is, an empty address clears it. An address that a variable sets (<c>MAT_PUBLIC_URL</c>) is left
    /// as it is. Answers the field and the message of the first wrong value (nothing is saved then), else <c>null</c>.
    /// </summary>
    public async Task<(string Field, string Message)?> SaveSettingsAsync(bool? registrationOpen, string? publicUrl)
    {
        publicUrl = platform.AppPublicUrl is null ? publicUrl : null;
        string? url = null;
        if (publicUrl is not null)
        {
            url = NormalizePublicUrl(publicUrl);
            if (url is not null && !IsPublicUrl(url))
            {
                return ("PublicUrl", Text.T("System.PublicUrl.Invalid"));
            }
        }

        var s = await accounts.SettingsAsync();
        if (registrationOpen is { } open)
        {
            s.RegistrationOpen = open;
        }

        if (publicUrl is not null)
        {
            s.PublicUrl = url;
        }

        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>The address without spaces and the last slash; <c>null</c> when empty.</summary>
    public static string? NormalizePublicUrl(string? url)
    {
        var trimmed = (url ?? string.Empty).Trim().TrimEnd('/');
        return trimmed.Length == 0 ? null : trimmed;
    }

    public static bool IsPublicUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    /// <summary>
    /// The housekeeping: ended sessions go; entries of the history older than its days go (the files they brought stay); work folders of downloads that are no longer
    /// in the queue go.
    /// </summary>
    public async Task<CleanUpResult> CleanUpAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var settings = await accounts.SettingsAsync();
        var sessions = await db.Sessions.Where(s => s.IsRevoked || s.ExpiresDate < now.AddDays(-1)).ExecuteDeleteAsync(ct);

        var history = 0;
        if (settings.HistoryDays > 0)
        {
            var limit = now.AddDays(-settings.HistoryDays);
            history = await db.DownloadJobs.Where(j => (j.Status == DownloadStatus.Completed || j.Status == DownloadStatus.Failed) && j.CompletedDate < limit).ExecuteDeleteAsync(ct);
        }

        var active = await db.DownloadJobs.Where(j => j.Status < DownloadStatus.Completed || j.Status == DownloadStatus.Failed).Select(j => j.Token).ToListAsync(ct);
        var removed = folders.RemoveOrphanWorkFolders(active.ToHashSet());
        return new CleanUpResult(sessions, history, removed);
    }
}
