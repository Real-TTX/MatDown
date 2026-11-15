using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Accounts;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Account;

/// <summary>Keys for programs (an AI client through MCP, Sonarr/Radarr through the SABnzbd API, scripts through the API): made here, shown once, revoked here.</summary>
public sealed class ApiKeysModel(AppDbContext db) : AppPageModel
{
    [BindProperty] public string Name { get; set; } = string.Empty;

    [BindProperty] public bool CanWrite { get; set; } = true;

    [BindProperty] public int? Days { get; set; }

    public IReadOnlyList<ApiKeyRow> Items { get; private set; } = [];

    public string? NewKey { get; private set; }

    public string BaseAddress => $"{Request.Scheme}://{Request.Host}";

    public string Zone => Me.TimeZone;

    public async Task OnGetAsync()
    {
        NewKey = TempData["ApiKey"] as string;
        Items = await ApiKeys.ListAsync(db, UserId);
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var created = await ApiKeys.CreateAsync(db, UserId, Name, CanWrite, Days);
        if (!created.Ok)
        {
            ModelState.AddModelError(created.Field ?? nameof(Name), created.Error!);
            Items = await ApiKeys.ListAsync(db, UserId);
            return Page();
        }

        TempData["ApiKey"] = created.Value;
        Flash(Text.T("ApiKeys.Created"));
        return LocalRedirect("/Account/ApiKeys");
    }

    public async Task<IActionResult> OnPostDeleteAsync(long id)
    {
        if (!await ApiKeys.DeleteAsync(db, UserId, id))
        {
            return NotFound();
        }

        Flash(Text.T("ApiKeys.Deleted"));
        return LocalRedirect("/Account/ApiKeys");
    }
}
