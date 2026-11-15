using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Mail;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin;

/// <summary>
/// The settings of the installation (registration, public address) and what is in it; the same values as the platform API. An address a variable sets
/// (<c>MAT_PUBLIC_URL</c>) is shown read-only. The settings of the downloader are on their own page (<c>/Admin/Downloader</c>).
/// </summary>
public sealed class SystemModel(InstanceService instance, MailService mail) : AppPageModel
{
    [BindProperty] public bool RegistrationOpen { get; set; }

    [BindProperty] public string PublicUrl { get; set; } = string.Empty;

    /// <summary><c>MAT_PUBLIC_URL</c> sets the public address.</summary>
    public bool PublicUrlFixed { get; private set; }

    public InstanceSnapshot Counts { get; private set; } = null!;

    public string Database { get; private set; } = string.Empty;

    /// <summary>Where the mail goes (MatSMTP), or null when the installation sends none.</summary>
    public string? MailText => mail.Describe(Languages.Current);

    public async Task OnGetAsync()
    {
        var s = await instance.SystemSettingsAsync();
        RegistrationOpen = s.RegistrationOpen;
        PublicUrl = s.PublicUrl ?? string.Empty;
        await LoadAsync();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        // a fixed address is not posted (the field is read-only) and stays as it is
        if (await instance.SaveSettingsAsync(RegistrationOpen, PublicUrl) is { } problem)
        {
            ModelState.AddModelError(problem.Field, problem.Message);
            await LoadAsync();
            return Page();
        }

        Flash(Text.T("Common.Saved"));
        return LocalRedirect("/Admin/System");
    }

    public async Task<IActionResult> OnPostCleanUpAsync()
    {
        var result = await instance.CleanUpAsync(HttpContext.RequestAborted);
        Flash(Text.T("System.CleanedUp", result.Sessions, result.History, result.Folders));
        return LocalRedirect("/Admin/System");
    }

    private async Task LoadAsync()
    {
        Counts = await instance.SnapshotAsync();
        Database = instance.DatabaseName();
        var s = await instance.SystemSettingsAsync();
        PublicUrlFixed = s.PublicUrlFixed;
        if (PublicUrlFixed)
        {
            PublicUrl = s.PublicUrl ?? string.Empty;
        }
    }
}
