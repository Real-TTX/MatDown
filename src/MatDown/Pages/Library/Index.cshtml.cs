using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Library;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Library;

/// <summary>
/// The library: books, movies, series, music, videos … and the subscriptions, with a toolbar (search, media type, state, kind, sort), as a table or as covers, and
/// below it "Add" and "Add a subscription". "Wanted" and "Subscriptions" of the menu are this list with a filter.
/// </summary>
public sealed class IndexModel(AppDbContext db) : AppPageModel
{
    private const int PageSize = 50;

    public LibraryList List { get; private set; } = new([], 0, 0);

    public ToolbarModel Toolbar { get; private set; } = null!;

    public PagerModel Pager { get; private set; } = null!;

    public string View { get; private set; } = "list";

    public Actor Actor => Actor.Person(UserId, Me.IsAdmin);

    [BindProperty] public List<long> Ids { get; set; } = [];

    public async Task OnGetAsync()
    {
        var search = ListQuery.Text(Request, "q");
        var type = ListQuery.Text(Request, "type");
        var status = ListQuery.Text(Request, "status");
        var kind = ListQuery.Text(Request, "kind");
        var sort = ListQuery.Text(Request, "sort") is { } s && s is "title" or "creator" or "year" or "added" ? s : "title";
        var desc = ListQuery.Descending(Request);
        var page = ListQuery.Page(Request);
        View = ListQuery.Text(Request, "view") == "covers" ? "covers" : "list";
        MediaType? mediaType = Enum.TryParse<MediaType>(type, out var t) ? t : null;
        LibraryStatus? libraryStatus = Enum.TryParse<LibraryStatus>(status, out var st) ? st : null;
        bool? subscriptions = kind switch { "subscriptions" => true, "items" => false, _ => null };
        List = await LibraryService.ListAsync(db, Actor, new LibraryCriteria(search, mediaType, libraryStatus, subscriptions, sort, desc, page, PageSize), HttpContext.RequestAborted);
        ViewData["NavKey"] = subscriptions == true ? "subscriptions" : libraryStatus == LibraryStatus.Wanted ? "wanted" : "library";
        Toolbar = new ToolbarModel
        {
            Id = "library",
            Action = "/Library",
            Label = Text.T("Library.Title"),
            Search = search,
            SearchField = true,
            SearchPlaceholder = Text.T("Library.Search"),
            Filters =
            [
                new FilterField("type", Text.T("Library.Col.Type"), Enum.GetValues<MediaType>().Select(m => new FilterOption(m.ToString(), Text.T("MediaType." + m))).ToList(), type),
                new FilterField("status", Text.T("Common.Status"), Enum.GetValues<LibraryStatus>().Select(x => new FilterOption(x.ToString(), Text.T("Library.Status." + x))).ToList(), status),
                new FilterField("kind", Text.T("Library.Kind"), [new("items", Text.T("Library.Kind.Items")), new("subscriptions", Text.T("Library.Subscriptions"))], kind),
            ],
            SortOptions = [new("title", Text.T("Library.Col.Title")), new("creator", Text.T("Library.Col.Creator")), new("year", Text.T("Library.Col.Year")), new("added", Text.T("Library.Col.Added"))],
            Sort = sort,
            Descending = desc,
            DefaultSort = "title",
            Views = [new ViewOption("list", Text.T("Lists.View.Table"), "list"), new ViewOption("covers", Text.T("Library.View.Covers"), "grid")],
            View = View,
            Total = List.Total,
            Matching = List.Matching,
            Noun = Text.T("Library.Many"),
            NounOne = Text.T("Library.One"),
        };
        Pager = new PagerModel { Page = page, PageSize = PageSize, Total = List.Matching, Url = Toolbar.UrlWithPage };
    }

    public async Task<IActionResult> OnPostMonitorAsync(bool on)
    {
        var result = await LibraryService.SetMonitoredAsync(db, Actor, Ids, on, HttpContext.RequestAborted);
        if (result.NotAllowed)
        {
            return NotFound();
        }

        Flash(Text.T(on ? "Library.Monitored" : "Library.Unmonitored", result.Value));
        return LocalRedirect("/Library" + Request.QueryString);
    }
}
