using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;
using MatDown.Services.Admin;
using MatDown.Services.Downloads;
using MatDown.Services.Tools;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace MatDown.Pages.Admin;

/// <summary>
/// The settings of the downloader, in tabs (one form each, each saves only its own values): the queue and the speed limit with a window of the day, Usenet, the videos
/// of yt-dlp (with its version and an update), the automation of the library and Anna's Archive. A saved tab applies at once to the running downloads.
/// </summary>
public sealed class DownloaderModel(AppDbContext db, DownloadManager manager, IDataProtectionProvider protection, DownloadFolders folders, IHttpClientFactory clients)
    : AppPageModel
{
    [BindProperty(SupportsGet = true)] public string Tab { get; set; } = "queue";

    [BindProperty] public int SpeedLimitKbps { get; set; }

    [BindProperty] public int ScheduledSpeedLimitKbps { get; set; }

    [BindProperty] public string ScheduledFrom { get; set; } = string.Empty;

    [BindProperty] public string ScheduledTo { get; set; } = string.Empty;

    [BindProperty] public string TimeZone { get; set; } = "Europe/Berlin";

    [BindProperty] public int MaxParallelDownloads { get; set; } = 3;

    [BindProperty] public int Retries { get; set; } = 3;

    [BindProperty] public int RetryFailedMinutes { get; set; }

    [BindProperty] public int AbortMissingPercent { get; set; } = 10;

    [BindProperty] public int HistoryDays { get; set; } = 90;

    [BindProperty] public string AnnasArchiveDomain { get; set; } = "annas-archive.org";

    [BindProperty] public string YtDlpFormat { get; set; } = string.Empty;

    [BindProperty] public string YtDlpMergeFormat { get; set; } = string.Empty;

    [BindProperty] public string YtDlpSubtitles { get; set; } = string.Empty;

    [BindProperty] public string Cookies { get; set; } = string.Empty;

    [BindProperty] public bool ClearCookies { get; set; }

    [BindProperty] public int AutomaticSearchHours { get; set; } = 12;

    [BindProperty] public int SubscriptionCheckHours { get; set; } = 6;

    [BindProperty] public int AutomaticMinScore { get; set; }

    public bool HasCookies { get; private set; }

    /// <summary>The version of yt-dlp (only on the tab of the videos); null when it is not installed.</summary>
    public string? YtDlpVersion { get; private set; }

    public DownloaderSection Section => Tab switch
    {
        "usenet" => DownloaderSection.Usenet,
        "videos" => DownloaderSection.Videos,
        "library" => DownloaderSection.Library,
        "anna" => DownloaderSection.Anna,
        _ => DownloaderSection.Queue,
    };

    public List<Choice> Zones { get; } = Dates.ZoneIds.Select(z => new Choice(z, z)).ToList();

    public List<Choice> MergeFormats { get; } = DownloaderSettingsAdmin.MergeFormats
        .Select(f => new Choice(f, f.Length == 0 ? Text.T("Downloader.Merge.Auto") : f)).ToList();

    public async Task<IActionResult> OnGetAsync()
    {
        if (await DownloaderSettingsAdmin.GetAsync(db, UserId, HttpContext.RequestAborted) is not { } s)
        {
            return NotFound();
        }

        SpeedLimitKbps = s.SpeedLimitKbps;
        ScheduledSpeedLimitKbps = s.ScheduledSpeedLimitKbps;
        ScheduledFrom = s.ScheduledFrom ?? string.Empty;
        ScheduledTo = s.ScheduledTo ?? string.Empty;
        TimeZone = s.TimeZone;
        MaxParallelDownloads = s.MaxParallelDownloads;
        Retries = s.Retries;
        RetryFailedMinutes = s.RetryFailedMinutes;
        AbortMissingPercent = s.AbortMissingPercent;
        HistoryDays = s.HistoryDays;
        AnnasArchiveDomain = s.AnnasArchiveDomain;
        YtDlpFormat = s.YtDlpFormat ?? string.Empty;
        YtDlpMergeFormat = s.YtDlpMergeFormat ?? string.Empty;
        YtDlpSubtitles = s.YtDlpSubtitles ?? string.Empty;
        AutomaticSearchHours = s.AutomaticSearchHours;
        SubscriptionCheckHours = s.SubscriptionCheckHours;
        AutomaticMinScore = s.AutomaticMinScore;
        return await RedrawAsync(s);
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var input = new DownloaderInput(SpeedLimitKbps, ScheduledSpeedLimitKbps, ScheduledFrom, ScheduledTo, TimeZone, MaxParallelDownloads, Retries, RetryFailedMinutes,
            AbortMissingPercent, HistoryDays, AnnasArchiveDomain, YtDlpFormat, YtDlpMergeFormat, YtDlpSubtitles, Cookies, ClearCookies, AutomaticSearchHours,
            SubscriptionCheckHours, AutomaticMinScore);
        var errors = await DownloaderSettingsAdmin.SaveAsync(db, manager, protection, UserId, Section, input, HttpContext.RequestAborted);
        if (errors is null)
        {
            return NotFound();
        }

        if (errors.Count > 0)
        {
            errors.ForEach(e => ModelState.AddModelError(e.Field, e.Message));
            return await RedrawAsync(await DownloaderSettingsAdmin.GetAsync(db, UserId, HttpContext.RequestAborted));
        }

        Flash(Text.T("Common.Saved"));
        return LocalRedirect($"/Admin/Downloader?tab={Tab}");
    }

    public async Task<IActionResult> OnPostUpdateYtDlpAsync()
    {
        var updated = await DownloaderSettingsAdmin.UpdateYtDlpAsync(db, clients, folders, UserId, HttpContext.RequestAborted);
        if (updated.NotAllowed)
        {
            return NotFound();
        }

        if (updated.Ok)
        {
            Flash(Text.T("Downloader.YtDlp.Updated", updated.Value!));
        }
        else
        {
            FlashError(updated.Error!);
        }

        return LocalRedirect("/Admin/Downloader?tab=videos");
    }

    public string HandlerUrl(string handler) => ButtonRowTagHelper.HandlerUrl(Request, handler);

    private async Task<IActionResult> RedrawAsync(DownloaderSettings? stored)
    {
        if (stored is null)
        {
            return NotFound();
        }

        HasCookies = stored.HasCookies;
        if (Section == DownloaderSection.Videos)
        {
            YtDlpVersion = await YtDlpUpdater.VersionAsync(folders, HttpContext.RequestAborted);
        }

        return Page();
    }
}
