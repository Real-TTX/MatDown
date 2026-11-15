using System.Globalization;
using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Categories;

/// <summary>
/// A category: its name (as programs send it), the media type, where finished downloads go (a storage and a folder in it), the naming scheme, the post-processing,
/// the priority and the Newznab categories a search for it asks for.
/// </summary>
public sealed class EditModel(AppDbContext db) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty] public string Name { get; set; } = string.Empty;

    [BindProperty] public MediaType MediaType { get; set; } = MediaType.Other;

    [BindProperty] public long? StorageLocationId { get; set; }

    [BindProperty] public string Folder { get; set; } = string.Empty;

    [BindProperty] public long? NamingSchemeId { get; set; }

    [BindProperty] public PostProcessing PostProcessing { get; set; } = PostProcessing.Delete;

    [BindProperty] public DownloadPriority Priority { get; set; } = DownloadPriority.Normal;

    [BindProperty] public string IndexerCategories { get; set; } = string.Empty;

    [BindProperty] public bool IsDefault { get; set; }

    [BindProperty] public int SortOrder { get; set; }

    [BindProperty] public string Note { get; set; } = string.Empty;

    public bool IsNew => Id is null;

    public string Title => IsNew ? Text.T("Categories.New") : Name;

    public List<Choice> MediaTypes { get; } = AdminChoices.MediaTypes();

    public List<Choice> PostProcessings { get; } = AdminChoices.PostProcessings();

    public List<Choice> Priorities { get; } = AdminChoices.Priorities();

    public List<Choice> Storages { get; private set; } = [];

    public List<Choice> Schemes { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is { } id)
        {
            if (await CategoryAdmin.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { } category)
            {
                return NotFound();
            }

            Name = category.Name;
            MediaType = category.MediaType;
            StorageLocationId = category.StorageLocationId;
            Folder = category.Folder ?? string.Empty;
            NamingSchemeId = category.NamingSchemeId;
            PostProcessing = category.PostProcessing;
            Priority = category.Priority;
            IndexerCategories = category.IndexerCategories ?? string.Empty;
            IsDefault = category.IsDefault;
            SortOrder = category.SortOrder;
            Note = category.Note ?? string.Empty;
        }
        else
        {
            SortOrder = await CategoryAdmin.NextSortOrderAsync(db, UserId, HttpContext.RequestAborted);
        }

        return await RedrawAsync();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var input = new CategoryInput(Name, MediaType, StorageLocationId, Folder, NamingSchemeId, PostProcessing, Priority, IndexerCategories, IsDefault, SortOrder, Note);
        var saved = await CategoryAdmin.SaveAsync(db, UserId, Id, input, HttpContext.RequestAborted);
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

        Flash(Text.T(IsNew ? "Common.CreatedNamed" : "Common.SavedNamed", Name.Trim().ToLowerInvariant()));
        return LocalRedirect("/Admin/Categories");
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await CategoryAdmin.DeleteAsync(db, UserId, Id ?? 0, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        Flash(Text.T("Common.DeletedNamed", Name.Trim()));
        return LocalRedirect("/Admin/Categories");
    }

    /// <summary>The choices of the selects (the storages and naming schemes the administrator may choose from).</summary>
    private async Task<IActionResult> RedrawAsync()
    {
        if (await CategoryAdmin.ChoicesAsync(db, UserId, HttpContext.RequestAborted) is not { } choices)
        {
            return NotFound();
        }

        Storages = [new(string.Empty, Text.T("Categories.DataVolume")), .. choices.Storages.Select(s => new Choice(s.Id.ToString(CultureInfo.InvariantCulture), s.Name))];
        Schemes =
        [
            new(string.Empty, Text.T("Categories.NoScheme")),
            .. choices.Schemes.Select(s => new Choice(s.Id.ToString(CultureInfo.InvariantCulture), s.Name, AdminChoices.Media(s.MediaType))),
        ];
        return Page();
    }
}
