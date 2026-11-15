using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Downloads;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Downloads;

/// <summary>
/// One download: what it is, where it comes from and where it went, its state and its steps (the log). While it has not finished, its name, category, post-processing
/// and password can be changed; it can be paused, resumed, tried again and removed. Two tabs: General and Log.
/// </summary>
public sealed class ItemModel(AppDbContext db, DownloadManager manager, DownloadFolders folders, IDataProtectionProvider protection) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long Id { get; set; }

    [BindProperty(SupportsGet = true)] public string Tab { get; set; } = "general";

    [BindProperty] public string Name { get; set; } = string.Empty;

    [BindProperty] public long? CategoryId { get; set; }

    [BindProperty] public string PostProcessing { get; set; } = string.Empty;

    [BindProperty] public string Password { get; set; } = string.Empty;

    public DownloadJob Job { get; private set; } = null!;

    public JobProgress? Progress { get; private set; }

    public bool CanChange { get; private set; }

    public bool Finished => Job.Status is DownloadStatus.Completed or DownloadStatus.Failed;

    public string Zone => Me.TimeZone;

    public string? IndexerName { get; private set; }

    public string? LibraryTitle { get; private set; }

    public string? StorageName { get; private set; }

    public List<Choice> Categories { get; private set; } = [];

    public List<Choice> PostProcessings { get; } =
    [
        new(string.Empty, Text.T("Downloads.Post.Category")),
        new(nameof(Data.PostProcessing.None), Text.T("Downloads.Post.None")),
        new(nameof(Data.PostProcessing.Repair), Text.T("Downloads.Post.Repair")),
        new(nameof(Data.PostProcessing.Unpack), Text.T("Downloads.Post.Unpack")),
        new(nameof(Data.PostProcessing.Delete), Text.T("Downloads.Post.Delete")),
    ];

    public IReadOnlyList<(string Date, string Stage, string Text)> Log { get; private set; } = [];

    private Actor Actor => Actor.Person(UserId, Me.IsAdmin);

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAsync())
        {
            return NotFound();
        }

        Name = Job.Name;
        CategoryId = Job.CategoryId;
        PostProcessing = Job.PostProcessing?.ToString() ?? string.Empty;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        PostProcessing? post = Enum.TryParse<PostProcessing>(PostProcessing, out var p) ? p : null;
        var saved = await DownloadService.UpdateAsync(db, protection, Actor, Id, Name, CategoryId ?? 0, post, string.IsNullOrEmpty(Password) ? null : Password, HttpContext.RequestAborted);
        if (saved.NotAllowed)
        {
            return NotFound();
        }

        Flash(Text.T("Common.Saved"));
        return LocalRedirect($"/Downloads/Item/{Id}");
    }

    public async Task<IActionResult> OnPostActionAsync(string action)
    {
        var ids = new[] { Id };
        var ct = HttpContext.RequestAborted;
        Outcome<int> result = action switch
        {
            "pause" => await DownloadService.PauseAsync(db, manager, Actor, ids, ct),
            "resume" => await DownloadService.ResumeAsync(db, manager, Actor, ids, ct),
            "retry" => await DownloadService.RetryAsync(db, manager, Actor, ids, ct),
            "delete" => await DownloadService.DeleteAsync(db, manager, folders, Actor, ids, false, ct),
            "delete-files" => await DownloadService.DeleteAsync(db, manager, folders, Actor, ids, true, ct),
            _ => Outcome<int>.Denied(),
        };
        if (result.NotAllowed)
        {
            return NotFound();
        }

        if (action is "delete" or "delete-files")
        {
            Flash(Text.T("History.Removed", 1));
            return LocalRedirect("/Downloads/History");
        }

        Flash(Text.T("Downloads.Action.Done." + action));
        return LocalRedirect($"/Downloads/Item/{Id}");
    }

    private async Task<bool> LoadAsync()
    {
        var job = await DownloadService.FindAsync(db, Actor, Id, HttpContext.RequestAborted);
        if (job is null)
        {
            return false;
        }

        Job = job;
        Progress = manager.ProgressOf(job.Id);
        CanChange = Actor.MayChange(job.CreateUserId);
        var details = await DownloadService.DetailsAsync(db, job, HttpContext.RequestAborted);
        (IndexerName, LibraryTitle, StorageName) = (details.Indexer, details.LibraryItem, details.Storage);
        Categories = [new("0", Text.T("Downloads.Field.Category.None")), .. (await DownloadService.CategoriesAsync(db, HttpContext.RequestAborted))
            .Select(c => new Choice(c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), c.Name))];
        Log = (job.StageLog ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(ParseLine).Reverse().ToList();
        return true;
    }

    private (string, string, string) ParseLine(string line)
    {
        // "2026-11-15 21:44:57 [stage] text"
        if (line.Length > 21 && DateTime.TryParse(line[..19], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var date))
        {
            var rest = line[20..];
            var close = rest.IndexOf(']', StringComparison.Ordinal);
            if (rest.StartsWith('[') && close > 0)
            {
                return (Dates.Stamp(date, Zone), rest[1..close], rest[(close + 1)..].Trim());
            }

            return (Dates.Stamp(date, Zone), string.Empty, rest);
        }

        return (string.Empty, string.Empty, line);
    }
}
