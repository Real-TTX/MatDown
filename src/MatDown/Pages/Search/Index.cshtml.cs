using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Downloads;
using MatDown.Services.Indexers;
using MatDown.Services.Library;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Search;

/// <summary>
/// The manual search (like Prowlarr): one text over every enabled indexer at the same time, narrowed by a media type, ranked by a quality profile (the default of the
/// media type, or one chosen), each release with its score and the reasons for it, and "Grab" to download it into a category. A search for a library item comes
/// with its id and grabs for it.
/// </summary>
public sealed class IndexModel(AppDbContext db, SearchContext search, DownloadManager manager, DownloadFolders folders, IDataProtectionProvider protection) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }

    [BindProperty(SupportsGet = true)] public string? Type { get; set; }

    [BindProperty(SupportsGet = true)] public long? Profile { get; set; }

    [BindProperty(SupportsGet = true)] public long? Indexer { get; set; }

    [BindProperty(SupportsGet = true)] public long? Item { get; set; }

    [BindProperty(SupportsGet = true)] public string? Show { get; set; }

    public SearchResults? Results { get; private set; }

    public IReadOnlyList<Choice> Types { get; private set; } = [];

    public IReadOnlyList<Choice> Profiles { get; private set; } = [];

    public IReadOnlyList<Choice> Indexers { get; private set; } = [];

    public IReadOnlyList<Choice> Categories { get; private set; } = [];

    public long? DefaultCategory { get; private set; }

    public string? ItemTitle { get; private set; }

    public bool HasIndexers { get; private set; }

    public bool IsAdmin => Me.IsAdmin;

    public IReadOnlyList<RankedRelease> Shown { get; private set; } = [];

    public MediaType? MediaType => Enum.TryParse<MediaType>(Type, out var t) && t != Data.MediaType.Other ? t : null;

    public async Task OnGetAsync()
    {
        ViewData["SearchText"] = Q;
        await LoadAsync();
        if (string.IsNullOrWhiteSpace(Q))
        {
            return;
        }

        var query = new SearchQuery(Q.Trim(), MediaType, Limit: 100);
        Results = await SearchService.SearchAsync(db, search, Actor.Person(UserId, Me.IsAdmin), query, Profile, Indexer is { } i ? [i] : null, false, HttpContext.RequestAborted);
        Shown = Show == "all" ? Results.Releases : Results.Releases.Where(r => !r.Rejected).ToList();
        if (Shown.Count == 0 && Results.Releases.Count > 0)
        {
            Shown = Results.Releases;
            Show = "all";
        }
    }

    public async Task<IActionResult> OnPostGrabAsync(string release, long? category)
    {
        var parts = (release ?? string.Empty).Split('|');
        if (!Guid.TryParse(parts[0], out var id))
        {
            return BadRequest();
        }

        var context = new GrabContext(db, manager, folders, protection, search);
        var result = await GrabService.GrabAsync(context, Actor.Person(UserId, Me.IsAdmin), id, category is > 0 ? category : null, Item, MediaType, HttpContext.RequestAborted);
        if (result.NotAllowed)
        {
            return NotFound();
        }

        if (result.Ok)
        {
            if (parts.Length > 1 && int.TryParse(parts[1], out var score))
            {
                await DownloadService.SetScoreAsync(db, result.Value!.Id, score, HttpContext.RequestAborted);
            }

            Flash(Text.T("Search.Grabbed", result.Value!.Name));
        }
        else
        {
            FlashError(result.Error!);
        }

        return LocalRedirect("/Search" + Request.QueryString);
    }

    private async Task LoadAsync()
    {
        var ct = HttpContext.RequestAborted;
        Types = [new(string.Empty, Text.T("Search.AnyType")), .. Enum.GetValues<MediaType>().Where(t => t != Data.MediaType.Other).Select(t => new Choice(t.ToString(), Text.T("MediaType." + t)))];
        var options = await LibraryService.SearchOptionsAsync(db, ct);
        Profiles = [new(string.Empty, Text.T("Search.ProfileDefault")), .. options.Profiles.Select(p => new Choice(p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), p.Name, Text.T("MediaType." + p.MediaType)))];
        Indexers = [new(string.Empty, Text.T("Search.AllIndexers")), .. options.Indexers.Select(i => new Choice(i.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), i.Name))];
        HasIndexers = options.Indexers.Count > 0;
        var categories = await DownloadService.CategoriesAsync(db, ct);
        Categories = [new("0", Text.T("Search.CategoryAuto")), .. categories.Select(c => new Choice(c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), c.Name))];
        if (Item is { } itemId && await LibraryService.FindAsync(db, Actor.Person(UserId, Me.IsAdmin), itemId, ct) is { } item)
        {
            ItemTitle = item.Title;
            DefaultCategory = item.CategoryId;
            Type ??= item.MediaType.ToString();
            Profile ??= item.QualityProfileId;
        }
    }
}
