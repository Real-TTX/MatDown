using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Formats;

/// <summary>
/// A custom format: its pattern (a regular expression on the title of a release), whether it is negated and the points a new profile gives it. "Try" shows whether a
/// release title matches, without saving.
/// </summary>
public sealed class EditModel(AppDbContext db) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty] public string Name { get; set; } = string.Empty;

    [BindProperty] public string Pattern { get; set; } = string.Empty;

    [BindProperty] public bool Negate { get; set; }

    [BindProperty] public int DefaultScore { get; set; }

    [BindProperty] public string Note { get; set; } = string.Empty;

    /// <summary>A release title to try the pattern on.</summary>
    [BindProperty] public string Sample { get; set; } = string.Empty;

    public bool IsNew => Id is null;

    public string Title => IsNew ? Text.T("Formats.New") : Name;

    public int Profiles { get; private set; }

    /// <summary>The outcome of "Try": matches, does not match, or null (not tried, or the pattern is broken).</summary>
    public bool? Tried { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is { } id)
        {
            if (await FormatAdmin.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { } format)
            {
                return NotFound();
            }

            Name = format.Name;
            Pattern = format.Pattern;
            Negate = format.Negate;
            DefaultScore = format.DefaultScore;
            Note = format.Note ?? string.Empty;
            Profiles = format.Profiles;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var saved = await FormatAdmin.SaveAsync(db, UserId, Id, new FormatInput(Name, Pattern, Negate, DefaultScore, Note), HttpContext.RequestAborted);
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

        Flash(Text.T(IsNew ? "Common.CreatedNamed" : "Common.SavedNamed", Name.Trim()));
        return LocalRedirect("/Admin/Formats");
    }

    public async Task<IActionResult> OnPostTryAsync()
    {
        if (FormatAdmin.PatternProblem(Pattern) is { } problem)
        {
            ModelState.AddModelError(nameof(Pattern), problem);
        }
        else if (string.IsNullOrWhiteSpace(Sample))
        {
            ModelState.AddModelError(nameof(Sample), Text.T("Formats.Error.SampleRequired"));
        }
        else
        {
            Tried = FormatAdmin.Matches(Pattern, Negate, Sample);
        }

        return await RedrawAsync();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await FormatAdmin.DeleteAsync(db, UserId, Id ?? 0, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        Flash(Text.T("Common.DeletedNamed", Name.Trim()));
        return LocalRedirect("/Admin/Formats");
    }

    public string HandlerUrl(string handler) => ButtonRowTagHelper.HandlerUrl(Request, handler);

    private async Task<IActionResult> RedrawAsync()
    {
        if (Id is { } id)
        {
            if (await FormatAdmin.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { } format)
            {
                return NotFound();
            }

            Profiles = format.Profiles;
        }

        return Page();
    }
}
