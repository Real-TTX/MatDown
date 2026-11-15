using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Indexers;

/// <summary>The indexers (administrators): a toolbar (search, filter by kind and state, sort), the table with kind, priority, state and the last check, and "New indexer" below.</summary>
public sealed class IndexModel(AppDbContext db) : AppPageModel
{
    private const int PageSize = 25;

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public IReadOnlyList<IndexerRow> Items { get; private set; } = [];

    public string Zone => Me.TimeZone;

    public async Task<IActionResult> OnGetAsync()
    {
        var search = ListQuery.Text(Request, "q");
        var kind = ListQuery.Text(Request, "kind");
        var state = ListQuery.Text(Request, "state");
        var sort = ListQuery.Text(Request, "sort") is { } s && s is "name" or "kind" or "priority" ? s : "name";
        var desc = ListQuery.Descending(Request);
        var page = ListQuery.Page(Request);
        var list = await IndexerAdmin.ListAsync(db, UserId, new AdminCriteria(search, kind, state, sort, desc, page, PageSize), HttpContext.RequestAborted);
        if (list is null)
        {
            return NotFound();
        }

        Items = list.Items;
        Toolbar = new ToolbarModel
        {
            Id = "indexers",
            Action = "/Admin/Indexers",
            Label = Text.T("Indexers.Title"),
            Search = search,
            SearchField = true,
            SearchPlaceholder = Text.T("Indexers.Search"),
            Filters =
            [
                new FilterField("kind", Text.T("Indexers.Col.Kind"), Enum.GetValues<IndexerKind>().Select(k => new FilterOption(k.ToString().ToLowerInvariant(), AdminChoices.Kind(k))).ToList(), kind),
                new FilterField("state", Text.T("Common.Status"),
                    [new("enabled", Text.T("Indexers.Enabled")), new("disabled", Text.T("Indexers.Disabled")), new("problem", Text.T("Indexers.Problem"))], state),
            ],
            SortOptions = [new("name", Text.T("Common.Name")), new("kind", Text.T("Indexers.Col.Kind")), new("priority", Text.T("Indexers.Col.Priority"))],
            Sort = sort,
            Descending = desc,
            DefaultSort = "name",
            Total = list.Total,
            Matching = list.Matching,
            Noun = Text.T("Indexers.Many"),
            NounOne = Text.T("Indexers.One"),
        };
        Pager = new PagerModel { Page = page, PageSize = PageSize, Total = list.Matching, Url = Toolbar.UrlWithPage };
        return Page();
    }
}
