using MatDown.Data;
using MatDown.Services;
using MatDown.Services.Downloads;
using MatDown.Services.Locations;

namespace MatDown.Pages;

/// <summary>
/// The overview: the key figures (queue, speed, the last seven days, the library), what runs now, what finished last, the state of the storages and a field to
/// add a download at once.
/// </summary>
public sealed class DashboardModel(AppDbContext db, DownloadManager manager, DownloadQueue queue, InstanceService instance, LocationMonitor monitor) : AppPageModel
{
    public InstanceSnapshot Counts { get; private set; } = null!;

    public QueueStatus Status { get; private set; } = null!;

    public IReadOnlyList<QueueRow> Running { get; private set; } = [];

    public IReadOnlyList<HistoryRow> Recent { get; private set; } = [];

    public (int Active, IReadOnlyList<string> Down) Storages { get; private set; }

    public string Zone => Me.TimeZone;

    public string Name => Me.Snapshot?.DisplayName ?? string.Empty;

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        var actor = Actor.Person(UserId, Me.IsAdmin);
        Counts = await instance.SnapshotAsync(ct);
        Status = await queue.StatusAsync(ct);
        Running = (await DownloadService.QueueAsync(db, manager, actor, null, ct)).Take(6).ToList();
        Recent = (await DownloadService.HistoryAsync(db, actor, null, null, null, 1, 6, ct)).Rows;
        var (active, down) = await monitor.HealthAsync(ct);
        Storages = (active, down);
    }
}
