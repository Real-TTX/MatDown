using MatDown.Data;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Downloads;

/// <summary>The state of the queue as a whole: paused (and until when), the limit in force, the speed of the moment.</summary>
public sealed record QueueStatus(bool Paused, DateTime? PausedUntil, int SpeedLimitKbps, int LimitInForceKbps, long Speed, int Queued, int Running);

/// <summary>
/// The queue as a whole for the platform API, the MCP server and the SABnzbd API (scoped: it brings the database). It goes through the business layer
/// (<see cref="DownloadService"/>) as MatDown itself; the callers check who may.
/// </summary>
public sealed class DownloadQueue(AppDbContext db, DownloadManager manager)
{
    public async Task<SystemSetting> SettingsAsync(CancellationToken ct = default) => await DownloadService.SettingsAsync(db, ct);

    public async Task<QueueStatus> StatusAsync(CancellationToken ct = default)
    {
        var s = await DownloadService.SettingsAsync(db, ct);
        var queued = await db.DownloadJobs.CountAsync(j => j.Status == DownloadStatus.Queued || j.Status == DownloadStatus.Paused, ct);
        var running = await db.DownloadJobs.CountAsync(j => j.Status > DownloadStatus.Paused && j.Status < DownloadStatus.Completed, ct);
        return new QueueStatus(s.QueuePaused, s.QueuePausedUntil, s.SpeedLimitKbps, manager.LimitInForceKbps, manager.TotalSpeed, queued, running);
    }

    public Task PauseAllAsync(int? minutes, long? userId, CancellationToken ct = default)
        => DownloadService.PauseQueueAsync(db, manager, Actor.System("platform") with { UserId = userId }, minutes, ct);

    public Task ResumeAllAsync(long? userId, CancellationToken ct = default)
        => DownloadService.ResumeQueueAsync(db, manager, Actor.System("platform") with { UserId = userId }, ct);

    public Task SetSpeedLimitAsync(int kbps, long? userId, CancellationToken ct = default)
        => DownloadService.SetSpeedLimitAsync(db, manager, Actor.System("platform") with { UserId = userId }, kbps, ct);

    public Task SetParallelAsync(int parallel, CancellationToken ct = default)
        => DownloadService.SetParallelAsync(db, manager, Actor.System("platform"), parallel, ct);
}
