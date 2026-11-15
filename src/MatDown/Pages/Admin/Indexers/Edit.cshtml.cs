using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Admin;
using MatDown.Services.Indexers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Indexers;

/// <summary>
/// An indexer: its kind, address, key, categories, priority and where it takes part (manual and automatic search). "Test" asks the indexer with the values of the
/// form without saving them. The key never comes back to the browser: an empty field keeps the stored one.
/// </summary>
public sealed class EditModel(AppDbContext db, IDataProtectionProvider protection, SearchContext search) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty] public string Name { get; set; } = string.Empty;

    [BindProperty] public IndexerKind Kind { get; set; } = IndexerKind.Newznab;

    [BindProperty] public string Address { get; set; } = string.Empty;

    [BindProperty] public string ApiPath { get; set; } = "/api";

    [BindProperty] public string ApiKey { get; set; } = string.Empty;

    [BindProperty] public bool ClearKey { get; set; }

    [BindProperty] public string Categories { get; set; } = string.Empty;

    [BindProperty] public int Priority { get; set; } = 25;

    [BindProperty] public bool IsEnabled { get; set; } = true;

    [BindProperty] public bool EnableSearch { get; set; } = true;

    [BindProperty] public bool EnableAutomatic { get; set; } = true;

    [BindProperty] public string Note { get; set; } = string.Empty;

    public bool IsNew => Id is null;

    public bool HasKey { get; private set; }

    public DateTime? LastCheckDate { get; private set; }

    public string? LastProblem { get; private set; }

    public IndexerTest? Tested { get; private set; }

    public string Title => IsNew ? Text.T("Indexers.New") : Name;

    public string Zone => Me.TimeZone;

    public List<Choice> Kinds { get; } = AdminChoices.IndexerKinds();

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is { } id)
        {
            if (await IndexerAdmin.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { } indexer)
            {
                return NotFound();
            }

            Name = indexer.Name;
            Kind = indexer.Kind;
            Address = indexer.Url ?? string.Empty;
            ApiPath = indexer.ApiPath ?? "/api";
            Categories = indexer.Categories ?? string.Empty;
            Priority = indexer.Priority;
            IsEnabled = indexer.IsEnabled;
            EnableSearch = indexer.EnableSearch;
            EnableAutomatic = indexer.EnableAutomatic;
            Note = indexer.Note ?? string.Empty;
            Show(indexer);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var saved = await IndexerAdmin.SaveAsync(db, protection, UserId, Id, Input(), HttpContext.RequestAborted);
        if (saved.NotAllowed)
        {
            return NotFound();
        }

        if (!saved.Ok)
        {
            foreach (var error in saved.Errors)
            {
                ModelState.AddModelError(error.Field, error.Message);
            }

            return await RedrawAsync();
        }

        Flash(Text.T(IsNew ? "Common.CreatedNamed" : "Common.SavedNamed", Name.Trim().Length > 0 ? Name.Trim() : IndexerAdmin.DefaultName(Kind) ?? string.Empty));
        return LocalRedirect("/Admin/Indexers");
    }

    public async Task<IActionResult> OnPostTestAsync()
    {
        var test = await IndexerAdmin.TestAsync(db, protection, search, UserId, Id, Input(), HttpContext.RequestAborted);
        if (test.NotAllowed)
        {
            return NotFound();
        }

        if (test.Error is not null)
        {
            ModelState.AddModelError(test.Field ?? string.Empty, test.Error);
        }
        else
        {
            Tested = test.Value;
        }

        return await RedrawAsync();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await IndexerAdmin.DeleteAsync(db, UserId, Id ?? 0, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        Flash(Text.T("Common.DeletedNamed", Name.Trim()));
        return LocalRedirect("/Admin/Indexers");
    }

    public string HandlerUrl(string handler) => ButtonRowTagHelper.HandlerUrl(Request, handler);

    private IndexerInput Input() => new(Name, Kind, Address, ApiPath, ApiKey, ClearKey, Categories, Priority, IsEnabled, EnableSearch, EnableAutomatic, Note);

    /// <summary>The page again after a post: the stored state (key, last check) comes from the business layer, the fields keep what was typed.</summary>
    private async Task<IActionResult> RedrawAsync()
    {
        if (Id is { } id)
        {
            if (await IndexerAdmin.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { } indexer)
            {
                return NotFound();
            }

            Show(indexer);
        }

        return Page();
    }

    private void Show(IndexerDetail indexer)
    {
        HasKey = indexer.HasKey;
        LastCheckDate = indexer.LastCheckDate;
        LastProblem = indexer.LastProblem;
    }
}
