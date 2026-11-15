using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Categories;

/// <summary>The categories (administrators): a toolbar (search, filter by media type, sort), the table with target, naming scheme and post-processing, and "New category" below.</summary>
public sealed class IndexModel(AppDbContext db) : AppPageModel
{
    private const int PageSize = 25;

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public IReadOnlyList<CategoryRow> Items { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        var search = ListQuery.Text(Request, "q");
        var media = ListQuery.Text(Request, "media");
        var sort = ListQuery.Text(Request, "sort") is { } s && s is "order" or "name" or "media" ? s : "order";
        var desc = ListQuery.Descending(Request);
        var page = ListQuery.Page(Request);
        var list = await CategoryAdmin.ListAsync(db, UserId, new AdminCriteria(search, media, null, sort, desc, page, PageSize), HttpContext.RequestAborted);
        if (list is null)
        {
            return NotFound();
        }

        Items = list.Items;
        Toolbar = new ToolbarModel
        {
            Id = "categories",
            Action = "/Admin/Categories",
            Label = Text.T("Categories.Title"),
            Search = search,
            SearchField = true,
            SearchPlaceholder = Text.T("Categories.Search"),
            Filters = [new FilterField("media", Text.T("Categories.Col.Media"), AdminChoices.MediaFilter(), media)],
            SortOptions = [new("order", Text.T("Categories.Col.Order")), new("name", Text.T("Common.Name")), new("media", Text.T("Categories.Col.Media"))],
            Sort = sort,
            Descending = desc,
            DefaultSort = "order",
            Total = list.Total,
            Matching = list.Matching,
            Noun = Text.T("Categories.Many"),
            NounOne = Text.T("Categories.One"),
        };
        Pager = new PagerModel { Page = page, PageSize = PageSize, Total = list.Matching, Url = Toolbar.UrlWithPage };
        return Page();
    }
}
