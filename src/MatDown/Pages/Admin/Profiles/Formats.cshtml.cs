using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Profiles;

/// <summary>
/// The custom formats of a quality profile: every format with its points in this profile (0 = not used; negative points push a release down, very negative ones
/// refuse it through the minimum score). "Save scores" keeps them all at once.
/// </summary>
public sealed class FormatsModel(AppDbContext db) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long Id { get; set; }

    /// <summary>The points by the id of the custom format, as the form posts them (<c>Scores[12]=10</c>).</summary>
    [BindProperty] public Dictionary<long, int> Scores { get; set; } = [];

    public string Name { get; private set; } = string.Empty;

    public IReadOnlyList<ProfileFormatRow> Items { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync() => await LoadAsync() ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await ProfileAdmin.SaveFormatsAsync(db, UserId, Id, Scores, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        Flash(Text.T("Profiles.FormatsSaved"));
        return LocalRedirect($"/Admin/Profiles/Formats?id={Id}");
    }

    private async Task<bool> LoadAsync()
    {
        if (await ProfileAdmin.GetAsync(db, UserId, Id, HttpContext.RequestAborted) is not { } profile
            || await ProfileAdmin.FormatsAsync(db, UserId, Id, HttpContext.RequestAborted) is not { } formats)
        {
            return false;
        }

        Name = profile.Name;
        Items = formats;
        return true;
    }
}
