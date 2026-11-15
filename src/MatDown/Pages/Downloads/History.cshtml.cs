using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Downloads;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Downloads;

/// <summary>
/// The history (like the history of SABnzbd): finished and failed downloads, newest first, with where they went; failed ones can be tried again, entries removed (with
/// or without the files they brought), the history emptied by state.
/// </summary>
public sealed class HistoryModel(AppDbContext db, DownloadManager manager, DownloadFolders folders) : AppPageModel
{
    private const int PageSize = 50;

    public IReadOnlyList<HistoryRow> Items { get; private set; } = [];

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public string Zone => Me.TimeZone;

    public Actor Actor => Actor.Person(UserId, Me.IsAdmin);

    [BindProperty] public List<long> Ids { get; set; } = [];

    public async Task OnGetAsync()
    {
        var search = ListQuery.Text(Request, "q");
        var state = ListQuery.Text(Request, "state");
        var category = ListQuery.Text(Request, "category");
        var page = ListQuery.Page(Request);
        DownloadStatus? status = state switch { "completed" => DownloadStatus.Completed, "failed" => DownloadStatus.Failed, _ => null };
        long? categoryId = long.TryParse(category, out var c) ? c : null;
        var (rows, total) = await DownloadService.HistoryAsync(db, Actor, search, status, categoryId, page, PageSize, HttpContext.RequestAborted);
        var all = search is null && status is null && categoryId is null ? total : (await DownloadService.HistoryAsync(db, Actor, null, null, null, 1, 1, HttpContext.RequestAborted)).Total;
        Items = rows;
        var categories = await DownloadService.CategoriesAsync(db, HttpContext.RequestAborted);
        Toolbar = new ToolbarModel
        {
            Id = "history",
            Action = "/Downloads/History",
            Label = Text.T("History.Title"),
            Search = search,
            SearchField = true,
            SearchPlaceholder = Text.T("History.Search"),
            Filters =
            [
                new FilterField("state", Text.T("Common.Status"), [new("completed", Text.T("Downloads.Status.Completed")), new("failed", Text.T("Downloads.Status.Failed"))], state),
                new FilterField("category", Text.T("Downloads.Field.Category"), categories.Select(x => new FilterOption(x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), x.Name)).ToList(), category),
            ],
            Total = all,
            Matching = total,
            Noun = Text.T("Downloads.Many"),
            NounOne = Text.T("Downloads.One"),
        };
        Pager = new PagerModel { Page = page, PageSize = PageSize, Total = total, Url = Toolbar.UrlWithPage };
    }

    public async Task<IActionResult> OnPostRetryAsync() => Done(await DownloadService.RetryAsync(db, manager, Actor, Ids, HttpContext.RequestAborted), "History.Retried");

    public async Task<IActionResult> OnPostDeleteAsync() => Done(await DownloadService.DeleteAsync(db, manager, folders, Actor, Ids, false, HttpContext.RequestAborted), "History.Removed");

    public async Task<IActionResult> OnPostDeleteFilesAsync() => Done(await DownloadService.DeleteAsync(db, manager, folders, Actor, Ids, true, HttpContext.RequestAborted), "History.RemovedWithFiles");

    public async Task<IActionResult> OnPostClearAsync(string? state)
    {
        DownloadStatus? status = state switch { "completed" => DownloadStatus.Completed, "failed" => DownloadStatus.Failed, _ => null };
        return Done(await DownloadService.ClearHistoryAsync(db, Actor, status, HttpContext.RequestAborted), "History.ClearedCount");
    }

    private IActionResult Done(Outcome<int> result, string message)
    {
        if (result.NotAllowed)
        {
            return NotFound();
        }

        if (result.Ok)
        {
            Flash(Text.T(message, result.Value));
        }
        else
        {
            FlashError(result.Error!);
        }

        return LocalRedirect("/Downloads/History" + Request.QueryString);
    }
}
