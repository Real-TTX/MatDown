using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Admin;
using MatDown.Services.Ranking;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Profiles;

/// <summary>
/// The general area of a quality profile: the wanted qualities and languages (best first), the minimum score and the score that stops upgrades, the sizes, whether
/// suspicious releases are refused and whether it is the default of its media type.
/// </summary>
public sealed class EditModel(AppDbContext db) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty] public string Name { get; set; } = string.Empty;

    [BindProperty] public MediaType MediaType { get; set; } = MediaType.Movie;

    [BindProperty] public string Qualities { get; set; } = string.Empty;

    [BindProperty] public string Languages { get; set; } = string.Empty;

    [BindProperty] public int MinScore { get; set; }

    [BindProperty] public int CutoffScore { get; set; }

    [BindProperty] public long MinSizeMb { get; set; }

    [BindProperty] public long MaxSizeMb { get; set; }

    [BindProperty] public bool RejectSuspicious { get; set; } = true;

    [BindProperty] public bool IsDefault { get; set; }

    [BindProperty] public string Note { get; set; } = string.Empty;

    public bool IsNew => Id is null;

    public string Title => IsNew ? Text.T("Profiles.New") : Name;

    public List<Choice> MediaTypes { get; } = AdminChoices.MediaTypes();

    /// <summary>The known qualities of the media type, best first (the suggestions of the field).</summary>
    public List<Choice> KnownQualities => QualityCatalog.For(MediaType).Select(q => new Choice(q, q)).ToList();

    public List<Choice> KnownLanguages { get; } = new[] { "de", "en", "fr", "es", "it", "nl", "pl", "ru", "ja" }.Select(l => new Choice(l, l)).ToList();

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is { } id)
        {
            if (await ProfileAdmin.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { } profile)
            {
                return NotFound();
            }

            Name = profile.Name;
            MediaType = profile.MediaType;
            Qualities = profile.Qualities ?? string.Empty;
            Languages = profile.Languages ?? string.Empty;
            MinScore = profile.MinScore;
            CutoffScore = profile.CutoffScore;
            MinSizeMb = profile.MinSizeMb;
            MaxSizeMb = profile.MaxSizeMb;
            RejectSuspicious = profile.RejectSuspicious;
            IsDefault = profile.IsDefault;
            Note = profile.Note ?? string.Empty;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var input = new ProfileInput(Name, MediaType, Qualities, Languages, MinScore, CutoffScore, MinSizeMb, MaxSizeMb, RejectSuspicious, IsDefault, Note);
        var saved = await ProfileAdmin.SaveAsync(db, UserId, Id, input, HttpContext.RequestAborted);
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

            return Page();
        }

        Flash(Text.T(IsNew ? "Common.CreatedNamed" : "Common.SavedNamed", Name.Trim()));
        return LocalRedirect(IsNew ? $"/Admin/Profiles/Formats?id={saved.Id}" : "/Admin/Profiles");
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await ProfileAdmin.DeleteAsync(db, UserId, Id ?? 0, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        Flash(Text.T("Common.DeletedNamed", Name.Trim()));
        return LocalRedirect("/Admin/Profiles");
    }
}
