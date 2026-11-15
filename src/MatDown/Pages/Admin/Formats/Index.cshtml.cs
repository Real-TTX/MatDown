using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Formats;

/// <summary>The custom formats (administrators): a toolbar (search, filter by points, sort), the table with pattern, default points and the profiles that use it, and "New format" below.</summary>
public sealed class IndexModel(AppDbContext db) : AppPageModel
{
    private const int PageSize = 25;

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public IReadOnlyList<FormatRow> Items { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        var search = ListQuery.Text(Request, "q");
        var state = ListQuery.Text(Request, "points");
        var sort = ListQuery.Text(Request, "sort") is { } s && s is "name" or "score" ? s : "name";
        var desc = ListQuery.Descending(Request);
        var page = ListQuery.Page(Request);
        var list = await FormatAdmin.ListAsync(db, UserId, new AdminCriteria(search, null, state, sort, desc, page, PageSize), HttpContext.RequestAborted);
        if (list is null)
        {
            return NotFound();
        }

        Items = list.Items;
        Toolbar = new ToolbarModel
        {
            Id = "formats",
            Action = "/Admin/Formats",
            Label = Text.T("Formats.Title"),
            Search = search,
            SearchField = true,
            SearchPlaceholder = Text.T("Formats.Search"),
            Filters =
            [
                new FilterField("points", Text.T("Formats.Col.DefaultScore"),
                    [new("positive", Text.T("Formats.Positive")), new("negative", Text.T("Formats.Negative")), new("unused", Text.T("Formats.Unused"))], state),
            ],
            SortOptions = [new("name", Text.T("Common.Name")), new("score", Text.T("Formats.Col.DefaultScore"))],
            Sort = sort,
            Descending = desc,
            DefaultSort = "name",
            Total = list.Total,
            Matching = list.Matching,
            Noun = Text.T("Formats.Many"),
            NounOne = Text.T("Formats.One"),
        };
        Pager = new PagerModel { Page = page, PageSize = PageSize, Total = list.Matching, Url = Toolbar.UrlWithPage };
        return Page();
    }
}
