using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Admin;
using MatDown.Services.Library;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Naming;

/// <summary>
/// A naming scheme: the templates of the folder and of the file name with their tokens, the replacements, and a preview with example values. "Preview" shows what the
/// templates of the form give without saving them; the help lists every token with an example.
/// </summary>
public sealed class EditModel(AppDbContext db) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty] public string Name { get; set; } = string.Empty;

    [BindProperty] public MediaType MediaType { get; set; } = MediaType.Other;

    [BindProperty] public string FolderTemplate { get; set; } = string.Empty;

    [BindProperty] public string FileTemplate { get; set; } = string.Empty;

    [BindProperty] public string SpaceReplacement { get; set; } = string.Empty;

    [BindProperty] public string InvalidReplacement { get; set; } = string.Empty;

    [BindProperty] public string Note { get; set; } = string.Empty;

    public bool IsNew => Id is null;

    public string Title => IsNew ? Text.T("Naming.New") : Name;

    /// <summary>How many categories name their files with the scheme.</summary>
    public int UsedBy { get; private set; }

    /// <summary>The example folder and file name; null while a template is wrong.</summary>
    public (string Folder, string? File)? Example { get; private set; }

    public List<Choice> MediaTypes { get; } = AdminChoices.MediaTypes();

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is { } id)
        {
            if (await NamingAdmin.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { } scheme)
            {
                return NotFound();
            }

            Name = scheme.Name;
            MediaType = scheme.MediaType;
            FolderTemplate = scheme.FolderTemplate ?? string.Empty;
            FileTemplate = scheme.FileTemplate ?? string.Empty;
            SpaceReplacement = scheme.SpaceReplacement ?? string.Empty;
            InvalidReplacement = scheme.InvalidReplacement ?? string.Empty;
            Note = scheme.Note ?? string.Empty;
            UsedBy = scheme.UsedBy;
        }

        Example = NamingAdmin.Preview(Input());
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var saved = await NamingAdmin.SaveAsync(db, UserId, Id, Input(), HttpContext.RequestAborted);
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
        return LocalRedirect($"/Admin/Naming/Edit?id={saved.Id}");
    }

    /// <summary>The page again with the example of the templates of the form (nothing is saved).</summary>
    public async Task<IActionResult> OnPostPreviewAsync()
    {
        foreach (var error in NamingAdmin.Check(Input()).Where(e => e.Field != nameof(NamingInput.Name)))
        {
            ModelState.AddModelError(error.Field, error.Message);
        }

        return await RedrawAsync();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        switch (await NamingAdmin.DeleteAsync(db, UserId, Id ?? 0, HttpContext.RequestAborted))
        {
            case NamingDeleted.Done:
                Flash(Text.T("Common.DeletedNamed", Name.Trim()));
                return LocalRedirect("/Admin/Naming");
            case NamingDeleted.InUse:
                FlashError(Text.T("Naming.InUse"));
                return LocalRedirect($"/Admin/Naming/Edit?id={Id}");
            default:
                return NotFound();
        }
    }

    public string HandlerUrl(string handler) => ButtonRowTagHelper.HandlerUrl(Request, handler);

    private NamingInput Input() => new(Name, MediaType, FolderTemplate, FileTemplate, SpaceReplacement, InvalidReplacement, Note);

    private async Task<IActionResult> RedrawAsync()
    {
        if (Id is { } id)
        {
            if (await NamingAdmin.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { } scheme)
            {
                return NotFound();
            }

            UsedBy = scheme.UsedBy;
        }

        var templatesWrong = ModelState.Keys.Any(k => k is nameof(FolderTemplate) or nameof(FileTemplate) or nameof(SpaceReplacement) or nameof(InvalidReplacement)
                                                       && ModelState[k]!.Errors.Count > 0);
        Example = templatesWrong ? null : NamingAdmin.Preview(Input());
        return Page();
    }
}
