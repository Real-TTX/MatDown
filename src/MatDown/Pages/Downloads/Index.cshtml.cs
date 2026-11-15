using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Downloads;

namespace MatDown.Pages.Downloads;

/// <summary>
/// The queue (like the queue of SABnzbd): what waits and what runs, in the order it is worked on, with the live progress (queue.js asks every two seconds), and the
/// queue as a whole: pause (for a while), resume and the speed limit for administrators. Every person sees the whole queue and changes their own downloads.
/// </summary>
public sealed class IndexModel(AppDbContext db, DownloadManager manager, DownloadQueue queue) : AppPageModel
{
    public IReadOnlyList<QueueRow> Items { get; private set; } = [];

    public ToolbarModel Toolbar { get; private set; } = null!;

    public QueueStatus Status { get; private set; } = null!;

    public bool IsAdmin => Me.IsAdmin;

    public Actor Actor => Actor.Person(UserId, Me.IsAdmin);

    public async Task OnGetAsync()
    {
        var search = ListQuery.Text(Request, "q");
        var state = ListQuery.Text(Request, "state");
        var all = await DownloadService.QueueAsync(db, manager, Actor, search, HttpContext.RequestAborted);
        Items = state switch
        {
            "running" => all.Where(r => r.Status > DownloadStatus.Paused).ToList(),
            "waiting" => all.Where(r => r.Status == DownloadStatus.Queued).ToList(),
            "paused" => all.Where(r => r.Status == DownloadStatus.Paused).ToList(),
            _ => all,
        };
        Status = await queue.StatusAsync(HttpContext.RequestAborted);
        Toolbar = new ToolbarModel
        {
            Id = "queue",
            Action = "/Downloads",
            Label = Text.T("Queue.Title"),
            Search = search,
            SearchField = true,
            SearchPlaceholder = Text.T("Queue.Search"),
            Filters =
            [
                new FilterField("state", Text.T("Common.Status"),
                [
                    new("running", Text.T("Queue.State.Running")), new("waiting", Text.T("Queue.State.Waiting")), new("paused", Text.T("Queue.State.Paused")),
                ], state),
            ],
            Total = all.Count,
            Matching = Items.Count,
            Noun = Text.T("Downloads.Many"),
            NounOne = Text.T("Downloads.One"),
        };
    }
}
