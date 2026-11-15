using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Admin;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin.Servers;

/// <summary>
/// A news server: address, SSL, account, connections, priority (0 = primary, higher = backup or fill server) and retention. "Test" connects and signs in with the values
/// of the form without saving them. The password never comes back to the browser: an empty field keeps the stored one.
/// </summary>
public sealed class EditModel(AppDbContext db, IDataProtectionProvider protection) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty] public string Name { get; set; } = string.Empty;

    [BindProperty] public string Host { get; set; } = string.Empty;

    [BindProperty] public int Port { get; set; } = 563;

    [BindProperty] public bool UseSsl { get; set; } = true;

    [BindProperty] public bool AcceptAnyCertificate { get; set; }

    [BindProperty] public string Username { get; set; } = string.Empty;

    [BindProperty] public string Password { get; set; } = string.Empty;

    [BindProperty] public bool ClearPassword { get; set; }

    [BindProperty] public int Connections { get; set; } = 8;

    [BindProperty] public int Priority { get; set; }

    [BindProperty] public int RetentionDays { get; set; }

    [BindProperty] public bool IsEnabled { get; set; } = true;

    [BindProperty] public string Note { get; set; } = string.Empty;

    public bool IsNew => Id is null;

    public bool HasPassword { get; private set; }

    public DateTime? LastCheckDate { get; private set; }

    public string? LastProblem { get; private set; }

    /// <summary>The outcome of "Test" (null: not tested in this request).</summary>
    public (bool Ok, string Message)? Tested { get; private set; }

    public string Title => IsNew ? Text.T("Servers.New") : Name;

    public string Zone => Me.TimeZone;

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is { } id)
        {
            if (await ServerAdmin.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { } server)
            {
                return NotFound();
            }

            Name = server.Name;
            Host = server.Host;
            Port = server.Port;
            UseSsl = server.UseSsl;
            AcceptAnyCertificate = server.AcceptAnyCertificate;
            Username = server.Username ?? string.Empty;
            Connections = server.Connections;
            Priority = server.Priority;
            RetentionDays = server.RetentionDays;
            IsEnabled = server.IsEnabled;
            Note = server.Note ?? string.Empty;
            Show(server);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var saved = await ServerAdmin.SaveAsync(db, protection, UserId, Id, Input(), HttpContext.RequestAborted);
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

        Flash(Text.T(IsNew ? "Common.CreatedNamed" : "Common.SavedNamed", Name.Trim().Length > 0 ? Name.Trim() : Host.Trim()));
        return LocalRedirect("/Admin/Servers");
    }

    public async Task<IActionResult> OnPostTestAsync()
    {
        var test = await ServerAdmin.TestAsync(db, protection, UserId, Id, Input(), HttpContext.RequestAborted);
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
        if (!await ServerAdmin.DeleteAsync(db, UserId, Id ?? 0, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        Flash(Text.T("Common.DeletedNamed", Name.Trim()));
        return LocalRedirect("/Admin/Servers");
    }

    public string HandlerUrl(string handler) => ButtonRowTagHelper.HandlerUrl(Request, handler);

    private ServerInput Input() => new(Name, Host, Port, UseSsl, AcceptAnyCertificate, Username, Password, ClearPassword, Connections, Priority, RetentionDays, IsEnabled, Note);

    private async Task<IActionResult> RedrawAsync()
    {
        if (Id is { } id)
        {
            if (await ServerAdmin.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { } server)
            {
                return NotFound();
            }

            Show(server);
        }

        return Page();
    }

    private void Show(ServerDetail server)
    {
        HasPassword = server.HasPassword;
        LastCheckDate = server.LastCheckDate;
        LastProblem = server.LastProblem;
    }
}
