using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Servers;

/// <summary>The news servers (administrators): a toolbar (search, filter by state, sort), the table with address, connections, priority and state, and "New server" below.</summary>
public sealed class IndexModel(AppDbContext db) : AppPageModel
{
    private const int PageSize = 25;

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public IReadOnlyList<ServerRow> Items { get; private set; } = [];

    public string Zone => Me.TimeZone;

    public async Task<IActionResult> OnGetAsync()
    {
        var search = ListQuery.Text(Request, "q");
        var state = ListQuery.Text(Request, "state");
        var sort = ListQuery.Text(Request, "sort") is { } s && s is "name" or "priority" or "connections" ? s : "priority";
        var desc = ListQuery.Descending(Request);
        var page = ListQuery.Page(Request);
        var list = await ServerAdmin.ListAsync(db, UserId, new AdminCriteria(search, null, state, sort, desc, page, PageSize), HttpContext.RequestAborted);
        if (list is null)
        {
            return NotFound();
        }

        Items = list.Items;
        Toolbar = new ToolbarModel
        {
            Id = "servers",
            Action = "/Admin/Servers",
            Label = Text.T("Servers.Title"),
            Search = search,
            SearchField = true,
            SearchPlaceholder = Text.T("Servers.Search"),
            Filters =
            [
                new FilterField("state", Text.T("Common.Status"),
                    [new("enabled", Text.T("Servers.Enabled")), new("disabled", Text.T("Servers.Disabled")), new("problem", Text.T("Servers.Problem"))], state),
            ],
            SortOptions = [new("priority", Text.T("Servers.Col.Priority")), new("name", Text.T("Common.Name")), new("connections", Text.T("Servers.Col.Connections"))],
            Sort = sort,
            Descending = desc,
            DefaultSort = "priority",
            Total = list.Total,
            Matching = list.Matching,
            Noun = Text.T("Servers.Many"),
            NounOne = Text.T("Servers.One"),
        };
        Pager = new PagerModel { Page = page, PageSize = PageSize, Total = list.Matching, Url = Toolbar.UrlWithPage };
        return Page();
    }
}
