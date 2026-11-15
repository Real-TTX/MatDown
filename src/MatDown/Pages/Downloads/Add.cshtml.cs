using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Downloads;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Downloads;

/// <summary>
/// Adds downloads by hand: one source per line (an address, an NZB link, the MD5 of Anna's Archive, an identifier or page of the Internet Archive, a video, a playlist
/// or a channel) or NZB files from the device, with the category, priority, post-processing and password. The kind is found by itself (and shown while typing) or chosen.
/// </summary>
public sealed class AddModel(AppDbContext db, DownloadManager manager, DownloadFolders folders, IDataProtectionProvider protection) : AppPageModel
{
    public const int MaxLines = 100;

    [BindProperty] public string Source { get; set; } = string.Empty;

    [BindProperty] public string Kind { get; set; } = string.Empty;

    [BindProperty] public string Name { get; set; } = string.Empty;

    [BindProperty] public long? CategoryId { get; set; }

    [BindProperty] public DownloadPriority? Priority { get; set; }

    [BindProperty] public string PostProcessing { get; set; } = string.Empty;

    [BindProperty] public string Password { get; set; } = string.Empty;

    [BindProperty] public bool Paused { get; set; }

    [BindProperty] public List<IFormFile> Files { get; set; } = [];

    public List<Choice> Kinds { get; } =
    [
        new(string.Empty, Text.T("Downloads.Kind.Auto")),
        new(nameof(DownloadKind.Usenet), Text.T("Downloads.Kind.Usenet")),
        new(nameof(DownloadKind.Http), Text.T("Downloads.Kind.Http")),
        new(nameof(DownloadKind.InternetArchive), Text.T("Downloads.Kind.InternetArchive")),
        new(nameof(DownloadKind.AnnasArchive), Text.T("Downloads.Kind.AnnasArchive")),
        new(nameof(DownloadKind.YouTube), Text.T("Downloads.Kind.YouTube")),
    ];

    public List<Choice> Categories { get; private set; } = [];

    public List<Choice> Priorities { get; } = Enum.GetValues<DownloadPriority>().Reverse().Select(p => new Choice(p.ToString(), Text.T("Downloads.Priority." + p))).ToList();

    public List<Choice> PostProcessings { get; } =
    [
        new(string.Empty, Text.T("Downloads.Post.Category")),
        new(nameof(Data.PostProcessing.None), Text.T("Downloads.Post.None")),
        new(nameof(Data.PostProcessing.Repair), Text.T("Downloads.Post.Repair")),
        new(nameof(Data.PostProcessing.Unpack), Text.T("Downloads.Post.Unpack")),
        new(nameof(Data.PostProcessing.Delete), Text.T("Downloads.Post.Delete")),
    ];

    public async Task OnGetAsync(string? source, long? category)
    {
        Source = source ?? string.Empty;
        CategoryId = category;
        await LoadAsync();
        CategoryId ??= DefaultCategory;
    }

    private long? DefaultCategory { get; set; }

    public async Task<IActionResult> OnPostAsync()
    {
        var actor = Actor.Person(UserId, Me.IsAdmin);
        var lines = Source.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
        if (lines.Count == 0 && Files.Count == 0)
        {
            ModelState.AddModelError(nameof(Source), Text.T("Downloads.Error.Nothing"));
            await LoadAsync();
            return Page();
        }

        if (lines.Count > MaxLines)
        {
            ModelState.AddModelError(nameof(Source), Text.T("Downloads.Error.TooMany", MaxLines));
            await LoadAsync();
            return Page();
        }

        DownloadKind? kind = Enum.TryParse<DownloadKind>(Kind, out var k) ? k : null;
        PostProcessing? post = Enum.TryParse<PostProcessing>(PostProcessing, out var pp) ? pp : null;
        var name = lines.Count + Files.Count == 1 && !string.IsNullOrWhiteSpace(Name) ? Name.Trim() : null;
        var request = new AddDownload(string.Empty)
        {
            Kind = kind,
            Name = name,
            CategoryId = CategoryId,
            Priority = Priority,
            PostProcessing = post,
            Password = string.IsNullOrEmpty(Password) ? null : Password,
            Paused = Paused,
        };

        var added = 0;
        var errors = new List<string>();
        foreach (var file in Files.Where(f => f.Length > 0))
        {
            if (file.Length > 100L * 1024 * 1024 || !file.FileName.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{file.FileName}: {Text.T("Downloads.Error.NzbFile")}");
                continue;
            }

            using var memory = new MemoryStream();
            await file.CopyToAsync(memory, HttpContext.RequestAborted);
            var result = await DownloadService.AddAsync(db, manager, folders, protection, actor,
                request with { Source = Path.GetFileName(file.FileName), Kind = DownloadKind.Usenet, NzbContent = memory.ToArray() }, HttpContext.RequestAborted);
            Count(result, file.FileName);
        }

        foreach (var line in lines)
        {
            var result = await DownloadService.AddAsync(db, manager, folders, protection, actor, request with { Source = line }, HttpContext.RequestAborted);
            Count(result, line);
        }

        void Count(Outcome<DownloadJob> result, string what)
        {
            if (result.Ok)
            {
                added++;
            }
            else
            {
                errors.Add($"{(what.Length > 80 ? what[..80] + "…" : what)}: {result.Error ?? Text.T("Common.NotAllowed")}");
            }
        }

        if (added == 0)
        {
            foreach (var error in errors)
            {
                ModelState.AddModelError(nameof(Source), error);
            }

            await LoadAsync();
            return Page();
        }

        Flash(errors.Count == 0 ? Text.T("Downloads.Added", added) : Text.T("Downloads.AddedSome", added, string.Join("; ", errors)));
        return LocalRedirect("/Downloads");
    }

    private async Task LoadAsync()
    {
        var categories = await DownloadService.CategoriesAsync(db, HttpContext.RequestAborted);
        Categories = categories.Select(c => new Choice(c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), c.Name, Text.T("MediaType." + c.MediaType))).ToList();
        DefaultCategory = categories.FirstOrDefault(c => c.IsDefault)?.Id;
    }
}
