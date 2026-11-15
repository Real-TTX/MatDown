using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using MatDown.Services.Downloads;
using MatDown.Services.Tools;
using Microsoft.AspNetCore.DataProtection;

namespace MatDown.Services.Admin;

/// <summary>The sections of the settings page of the downloader: each saves only its own values.</summary>
public enum DownloaderSection
{
    Queue,
    Usenet,
    Videos,
    Library,
    Anna,
}

/// <summary>The settings of the downloader as the page shows them (the cookies only as <see cref="HasCookies"/>).</summary>
public sealed record DownloaderSettings(
    int SpeedLimitKbps,
    int ScheduledSpeedLimitKbps,
    string? ScheduledFrom,
    string? ScheduledTo,
    string TimeZone,
    int MaxParallelDownloads,
    int Retries,
    int RetryFailedMinutes,
    int AbortMissingPercent,
    int HistoryDays,
    string AnnasArchiveDomain,
    string? YtDlpFormat,
    string? YtDlpMergeFormat,
    string? YtDlpSubtitles,
    bool HasCookies,
    int AutomaticSearchHours,
    int SubscriptionCheckHours,
    int AutomaticMinScore);

/// <summary>The form of one section as it comes from the page; the values of other sections are ignored. An empty <see cref="Cookies"/> keeps the stored ones.</summary>
public sealed record DownloaderInput(
    int SpeedLimitKbps,
    int ScheduledSpeedLimitKbps,
    string? ScheduledFrom,
    string? ScheduledTo,
    string? TimeZone,
    int MaxParallelDownloads,
    int Retries,
    int RetryFailedMinutes,
    int AbortMissingPercent,
    int HistoryDays,
    string? AnnasArchiveDomain,
    string? YtDlpFormat,
    string? YtDlpMergeFormat,
    string? YtDlpSubtitles,
    string? Cookies,
    bool ClearCookies,
    int AutomaticSearchHours,
    int SubscriptionCheckHours,
    int AutomaticMinScore);

/// <summary>
/// The settings of the downloader (the one row of <see cref="SystemSetting"/>), for administrators: the queue and the speed limit (with a window of the day), the
/// Usenet downloader, yt-dlp (format, container, subtitles, cookies), the automation of the library and the domain of Anna's Archive. A saved section is handed to
/// the engine at once (<see cref="DownloadManager.ApplySettings"/>). The cookies of yt-dlp are encrypted with the protector <c>MatDown.Downloader</c>.
/// </summary>
public static partial class DownloaderSettingsAdmin
{
    public const string Purpose = "MatDown.Downloader";

    /// <summary>The containers yt-dlp may merge into (empty = what it chooses).</summary>
    public static readonly IReadOnlyList<string> MergeFormats = ["", "mp4", "mkv", "webm"];

    [GeneratedRegex(@"^[A-Za-z0-9*,._+-]*$")]
    private static partial Regex SubtitlesRegex();

    public static async Task<DownloaderSettings?> GetAsync(AppDbContext db, long adminId, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var s = await DownloadService.SettingsAsync(db, ct);
        return new DownloaderSettings(s.SpeedLimitKbps, s.ScheduledSpeedLimitKbps, s.ScheduledFrom, s.ScheduledTo, s.TimeZone, s.MaxParallelDownloads, s.Retries,
            s.RetryFailedMinutes, s.AbortMissingPercent, s.HistoryDays, s.AnnasArchiveDomain, s.YtDlpFormat, s.YtDlpMergeFormat, s.YtDlpSubtitles,
            !string.IsNullOrEmpty(s.YtDlpCookiesProtected), s.AutomaticSearchHours, s.SubscriptionCheckHours, s.AutomaticMinScore);
    }

    /// <summary>Checks the values of a section. Answers the errors by field.</summary>
    public static List<FieldError> Check(DownloaderSection section, DownloaderInput input)
    {
        var errors = new List<FieldError>();
        void Range(string field, int value, int min, int max)
        {
            if (value < min || value > max)
            {
                errors.Add(new FieldError(field, Text.T("Downloader.Error.Range", min, max)));
            }
        }

        switch (section)
        {
            case DownloaderSection.Queue:
                Range(nameof(input.SpeedLimitKbps), input.SpeedLimitKbps, 0, 10_000_000);
                Range(nameof(input.ScheduledSpeedLimitKbps), input.ScheduledSpeedLimitKbps, 0, 10_000_000);
                Range(nameof(input.MaxParallelDownloads), input.MaxParallelDownloads, 1, 20);
                Range(nameof(input.Retries), input.Retries, 0, 10);
                Range(nameof(input.RetryFailedMinutes), input.RetryFailedMinutes, 0, 10_080);
                Range(nameof(input.HistoryDays), input.HistoryDays, 0, 3650);
                var from = Time(input.ScheduledFrom, out var fromValid);
                var to = Time(input.ScheduledTo, out var toValid);
                if (!fromValid)
                {
                    errors.Add(new FieldError(nameof(input.ScheduledFrom), Text.T("Downloader.Error.Time")));
                }

                if (!toValid)
                {
                    errors.Add(new FieldError(nameof(input.ScheduledTo), Text.T("Downloader.Error.Time")));
                }

                if (input.ScheduledSpeedLimitKbps > 0 && fromValid && toValid && (from is null || to is null || from == to))
                {
                    errors.Add(new FieldError(nameof(input.ScheduledFrom), Text.T("Downloader.Error.Window")));
                }

                if (!Dates.IsZone(input.TimeZone))
                {
                    errors.Add(new FieldError(nameof(input.TimeZone), Text.T("Downloader.Error.TimeZone")));
                }

                break;
            case DownloaderSection.Usenet:
                Range(nameof(input.AbortMissingPercent), input.AbortMissingPercent, 0, 100);
                break;
            case DownloaderSection.Videos:
                if ((input.YtDlpFormat?.Length ?? 0) > 300)
                {
                    errors.Add(new FieldError(nameof(input.YtDlpFormat), Text.T("Downloader.Error.TooLong")));
                }

                if (!MergeFormats.Contains(input.YtDlpMergeFormat ?? string.Empty))
                {
                    errors.Add(new FieldError(nameof(input.YtDlpMergeFormat), Text.T("Downloader.Error.Merge")));
                }

                if ((input.YtDlpSubtitles?.Length ?? 0) > 100 || !SubtitlesRegex().IsMatch(input.YtDlpSubtitles?.Trim() ?? string.Empty))
                {
                    errors.Add(new FieldError(nameof(input.YtDlpSubtitles), Text.T("Downloader.Error.Subtitles")));
                }

                if ((input.Cookies?.Length ?? 0) > 100_000)
                {
                    errors.Add(new FieldError(nameof(input.Cookies), Text.T("Downloader.Error.Cookies")));
                }

                break;
            case DownloaderSection.Library:
                Range(nameof(input.AutomaticSearchHours), input.AutomaticSearchHours, 0, 720);
                Range(nameof(input.SubscriptionCheckHours), input.SubscriptionCheckHours, 0, 720);
                Range(nameof(input.AutomaticMinScore), input.AutomaticMinScore, -100_000, 100_000);
                break;
            case DownloaderSection.Anna:
                var domain = input.AnnasArchiveDomain?.Trim();
                if (!AdminCommon.IsHost(domain) || domain!.Contains('/'))
                {
                    errors.Add(new FieldError(nameof(input.AnnasArchiveDomain), Text.T("Downloader.Error.Domain")));
                }

                break;
        }

        return errors;
    }

    /// <summary>Saves one section and hands the settings to the engine. Answers the errors by field (nothing is saved then); null when the actor may not.</summary>
    public static async Task<List<FieldError>?> SaveAsync(AppDbContext db, DownloadManager manager, IDataProtectionProvider protection, long adminId, DownloaderSection section,
        DownloaderInput input, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var errors = Check(section, input);
        if (errors.Count > 0)
        {
            return errors;
        }

        var s = await DownloadService.SettingsAsync(db, ct);
        switch (section)
        {
            case DownloaderSection.Queue:
                s.SpeedLimitKbps = input.SpeedLimitKbps;
                s.ScheduledSpeedLimitKbps = input.ScheduledSpeedLimitKbps;
                s.ScheduledFrom = Time(input.ScheduledFrom, out _);
                s.ScheduledTo = Time(input.ScheduledTo, out _);
                s.TimeZone = input.TimeZone!;
                s.MaxParallelDownloads = input.MaxParallelDownloads;
                s.Retries = input.Retries;
                s.RetryFailedMinutes = input.RetryFailedMinutes;
                s.HistoryDays = input.HistoryDays;
                break;
            case DownloaderSection.Usenet:
                s.AbortMissingPercent = input.AbortMissingPercent;
                break;
            case DownloaderSection.Videos:
                s.YtDlpFormat = AdminCommon.Clean(input.YtDlpFormat, 300);
                s.YtDlpMergeFormat = string.IsNullOrEmpty(input.YtDlpMergeFormat) ? null : input.YtDlpMergeFormat;
                s.YtDlpSubtitles = AdminCommon.Clean(input.YtDlpSubtitles, 100);
                if (input.ClearCookies)
                {
                    s.YtDlpCookiesProtected = null;
                }
                else if (!string.IsNullOrWhiteSpace(input.Cookies))
                {
                    s.YtDlpCookiesProtected = protection.CreateProtector(Purpose).Protect(input.Cookies.Trim() + "\n");
                }

                break;
            case DownloaderSection.Library:
                s.AutomaticSearchHours = input.AutomaticSearchHours;
                s.SubscriptionCheckHours = input.SubscriptionCheckHours;
                s.AutomaticMinScore = input.AutomaticMinScore;
                break;
            case DownloaderSection.Anna:
                s.AnnasArchiveDomain = input.AnnasArchiveDomain!.Trim().ToLowerInvariant();
                break;
        }

        ActivityLog.Add(db, adminId, "settings", Text.T("Downloader.Title"), section.ToString().ToLowerInvariant());
        await db.SaveChangesAsync(ct);
        manager.ApplySettings(s);
        manager.Wake();
        return [];
    }

    /// <summary>Fetches the newest yt-dlp (administrators only). Answers the version it reports, or a sentence why it failed.</summary>
    public static async Task<Outcome<string>> UpdateYtDlpAsync(AppDbContext db, IHttpClientFactory clients, DownloadFolders folders, long adminId, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return Outcome<string>.Denied();
        }

        try
        {
            var version = await YtDlpUpdater.UpdateAsync(clients.CreateClient("downloads"), folders, ct);
            ActivityLog.Add(db, adminId, "settings", "yt-dlp", version ?? "?");
            await db.SaveChangesAsync(ct);
            return Outcome<string>.Success(version ?? "?");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            return Outcome<string>.Fail(Text.T("Downloader.YtDlp.UpdateFailed", ex.Message));
        }
    }

    /// <summary>A time of day as <c>HH:mm</c>; null when empty, <c>false</c> in <paramref name="valid"/> when it is no time.</summary>
    private static string? Time(string? text, out bool valid)
    {
        valid = true;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (TimeOnly.TryParse(text.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var time))
        {
            return time.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        valid = false;
        return null;
    }
}
