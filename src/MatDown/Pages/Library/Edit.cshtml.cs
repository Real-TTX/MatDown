using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Downloads;
using MatDown.Services.Library;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Library;

/// <summary>
/// A library item or a subscription: General (what it is, how it is searched, where it goes), Files (what is in the storage) and Downloads (what was grabbed for it).
/// A new book can be looked up in Open Library; "Search now" runs the automatic search for it at once, "Check now" looks for new entries of a subscription.
/// </summary>
public sealed class EditModel(AppDbContext db, IHttpClientFactory clients, IServiceProvider services) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty(SupportsGet = true)] public string Tab { get; set; } = "general";

    [BindProperty(SupportsGet = true)] public bool Subscription { get; set; }

    [BindProperty(SupportsGet = true)] public string? Lookup { get; set; }

    [BindProperty(SupportsGet = true)] public MediaType MediaType { get; set; } = MediaType.Book;

    [BindProperty(SupportsGet = true)] public string Title { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)] public string Creator { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)] public int? Year { get; set; }

    [BindProperty] public string Series { get; set; } = string.Empty;

    [BindProperty] public string SeriesIndex { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)] public string Isbn { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)] public string Language { get; set; } = string.Empty;

    [BindProperty] public string Description { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)] public string CoverUrl { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)] public string ExternalIds { get; set; } = string.Empty;

    [BindProperty] public bool Monitored { get; set; } = true;

    [BindProperty] public bool Ignored { get; set; }

    [BindProperty] public long? QualityProfileId { get; set; }

    [BindProperty] public long? CategoryId { get; set; }

    [BindProperty] public string SearchTerm { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)] public string SubscriptionUrl { get; set; } = string.Empty;

    [BindProperty] public int SubscriptionMaxAgeDays { get; set; } = 30;

    [BindProperty] public int SubscriptionKeepCount { get; set; }

    [BindProperty] public string Note { get; set; } = string.Empty;

    public LibraryItem? Item { get; private set; }

    public bool IsNew => Id is null;

    public bool CanChange { get; private set; } = true;

    public IReadOnlyList<BookCandidate> Candidates { get; private set; } = [];

    public IReadOnlyList<(long Id, string Name, DownloadStatus Status, DateTime Created, int? Score)> Downloads { get; private set; } = [];

    public List<Choice> Types { get; } = Enum.GetValues<MediaType>().Select(t => new Choice(t.ToString(), Text.T("MediaType." + t))).ToList();

    public List<Choice> Profiles { get; private set; } = [];

    public List<Choice> Categories { get; private set; } = [];

    public string Zone => Me.TimeZone;

    public string PageTitle => IsNew ? Text.T(Subscription ? "Library.AddSubscription" : "Library.Add") : Item?.Title ?? Title;

    private Actor Actor => Actor.Person(UserId, Me.IsAdmin);

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is { } id)
        {
            if (await LibraryService.FindAsync(db, Actor, id, HttpContext.RequestAborted) is not { } item)
            {
                return NotFound();
            }

            Fill(item);
        }
        else if (Subscription)
        {
            MediaType = MediaType.Video;
        }

        if (IsNew && !Subscription && !string.IsNullOrWhiteSpace(Lookup))
        {
            Candidates = await OpenLibrary.SearchAsync(clients.CreateClient("indexers"), Lookup, HttpContext.RequestAborted);
        }

        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var input = new LibraryInput(MediaType, Title, Creator, Year, Series, SeriesIndex, Isbn, Language, Description, CoverUrl, ExternalIds, Monitored, QualityProfileId,
            CategoryId, SearchTerm, Subscription || !string.IsNullOrWhiteSpace(SubscriptionUrl) ? SubscriptionUrl : null, SubscriptionMaxAgeDays, SubscriptionKeepCount, Note, Ignored);
        var saved = await LibraryService.SaveAsync(db, Actor, Id, input, HttpContext.RequestAborted);
        if (saved.NotAllowed)
        {
            return NotFound();
        }

        if (!saved.Ok)
        {
            ModelState.AddModelError(saved.Field ?? nameof(Title), saved.Error!);
            if (Id is { } id && await LibraryService.FindAsync(db, Actor, id, HttpContext.RequestAborted) is { } item)
            {
                Item = item;
            }

            await LoadAsync();
            return Page();
        }

        Flash(Text.T("Common.Saved"));
        return LocalRedirect($"/Library/Edit?id={saved.Value!.Id}");
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is not { } id || !(await LibraryService.DeleteAsync(db, Actor, id, HttpContext.RequestAborted)).Ok)
        {
            return NotFound();
        }

        Flash(Text.T("Common.DeletedNamed", Title));
        return LocalRedirect("/Library");
    }

    /// <summary>"Search now": the automatic search for this item at once; grabs the best release that fits.</summary>
    public async Task<IActionResult> OnPostSearchNowAsync()
    {
        if (Id is not { } id)
        {
            return NotFound();
        }

        var result = await AutomaticSearch.SearchItemAsync(services, Actor with { Source = "web" }, id, HttpContext.RequestAborted);
        if (result.NotAllowed)
        {
            return NotFound();
        }

        if (result.Ok && result.Value is { } job)
        {
            Flash(Text.T("Search.Grabbed", job.Name));
        }
        else if (result.Ok)
        {
            FlashError(Text.T("Library.NothingFitting"));
        }
        else
        {
            FlashError(result.Error!);
        }

        return LocalRedirect($"/Library/Edit?id={id}");
    }

    /// <summary>"Check now": new entries of a subscription become downloads at once.</summary>
    public async Task<IActionResult> OnPostCheckNowAsync()
    {
        if (Id is not { } id)
        {
            return NotFound();
        }

        var result = await SubscriptionMonitor.CheckAsync(services, Actor with { Source = "subscription" }, id, HttpContext.RequestAborted);
        if (result.NotAllowed)
        {
            return NotFound();
        }

        if (result.Ok)
        {
            Flash(Text.T("Library.Subscription.Checked", result.Value));
        }
        else
        {
            FlashError(result.Error!);
        }

        return LocalRedirect($"/Library/Edit?id={id}");
    }

    private void Fill(LibraryItem item)
    {
        Item = item;
        CanChange = Actor.MayChange(item.CreateUserId);
        Subscription = item.SubscriptionUrl is not null;
        MediaType = item.MediaType;
        Title = item.Title;
        Creator = item.Creator ?? string.Empty;
        Year = item.Year;
        Series = item.Series ?? string.Empty;
        SeriesIndex = item.SeriesIndex ?? string.Empty;
        Isbn = item.Isbn ?? string.Empty;
        Language = item.Language ?? string.Empty;
        Description = item.Description ?? string.Empty;
        CoverUrl = item.CoverUrl ?? string.Empty;
        ExternalIds = item.ExternalIds ?? string.Empty;
        Monitored = item.Monitored;
        Ignored = item.Status == LibraryStatus.Ignored;
        QualityProfileId = item.QualityProfileId;
        CategoryId = item.CategoryId;
        SearchTerm = item.SearchTerm ?? string.Empty;
        SubscriptionUrl = item.SubscriptionUrl ?? string.Empty;
        SubscriptionMaxAgeDays = item.SubscriptionMaxAgeDays;
        SubscriptionKeepCount = item.SubscriptionKeepCount;
        Note = item.Note ?? string.Empty;
    }

    private async Task LoadAsync()
    {
        var ct = HttpContext.RequestAborted;
        var options = await LibraryService.SearchOptionsAsync(db, ct);
        Profiles = [new(string.Empty, Text.T("Library.ProfileDefault")), .. options.Profiles.Select(p => new Choice(p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), p.Name, Text.T("MediaType." + p.MediaType)))];
        Categories = [new(string.Empty, Text.T("Library.CategoryDefault")), .. (await DownloadService.CategoriesAsync(db, ct)).Select(c => new Choice(c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), c.Name))];
        if (Id is { } id)
        {
            Downloads = await LibraryService.DownloadsAsync(db, id, ct);
        }
    }
}
