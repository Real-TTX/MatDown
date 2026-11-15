using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Naming;

/// <summary>The naming schemes (administrators): a toolbar (search, filter by media type, sort), the table with the templates and an example of each, and "New scheme" below.</summary>
public sealed class IndexModel(AppDbContext db) : AppPageModel
{
    private const int PageSize = 25;

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public IReadOnlyList<NamingRow> Items { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        var search = ListQuery.Text(Request, "q");
        var media = ListQuery.Text(Request, "media");
        var sort = ListQuery.Text(Request, "sort") is { } s && s is "name" or "media" ? s : "name";
        var desc = ListQuery.Descending(Request);
        var page = ListQuery.Page(Request);
        var list = await NamingAdmin.ListAsync(db, UserId, new AdminCriteria(search, media, null, sort, desc, page, PageSize), HttpContext.RequestAborted);
        if (list is null)
        {
            return NotFound();
        }

        Items = list.Items;
        Toolbar = new ToolbarModel
        {
            Id = "naming",
            Action = "/Admin/Naming",
            Label = Text.T("Naming.Title"),
            Search = search,
            SearchField = true,
            SearchPlaceholder = Text.T("Naming.Search"),
            Filters = [new FilterField("media", Text.T("Categories.Col.Media"), AdminChoices.MediaFilter(), media)],
            SortOptions = [new("name", Text.T("Common.Name")), new("media", Text.T("Categories.Col.Media"))],
            Sort = sort,
            Descending = desc,
            DefaultSort = "name",
            Total = list.Total,
            Matching = list.Matching,
            Noun = Text.T("Naming.Many"),
            NounOne = Text.T("Naming.One"),
        };
        Pager = new PagerModel { Page = page, PageSize = PageSize, Total = list.Matching, Url = Toolbar.UrlWithPage };
        return Page();
    }
}
