using MatDown.Data;
using MatDown.Services.Locations;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services;

/// <summary>What the menu shows: the storages the person may browse, the numbers of the queue and the library.</summary>
public sealed class MenuModel
{
    public IReadOnlyList<(long Id, string Name, LocationKind Kind)> Locations { get; init; } = [];

    /// <summary>Downloads in the queue (waiting, running or paused).</summary>
    public int Queue { get; init; }

    /// <summary>Failed downloads of the last day (a red badge on the history).</summary>
    public int Failed { get; init; }

    /// <summary>Wanted library items.</summary>
    public int Wanted { get; init; }

    public bool QueuePaused { get; init; }

    public int SpeedLimitKbps { get; init; }
}

/// <summary>One menu of the switcher at the foot of the menu.</summary>
public sealed record MenuArea(string Id, string Title, string Icon);

public sealed class MenuService(AppDbContext db, CurrentUser me)
{
    private MenuModel? _model;

    /// <summary>The menus of the switcher: the downloads, the settings of the person and, for an administrator, the administration.</summary>
    public static IReadOnlyList<MenuArea> Areas(bool admin)
    {
        var list = new List<MenuArea>
        {
            new("main", Localization.Text.T("Shell.Area.Main"), "download"),
            new("settings", Localization.Text.T("Settings.Title"), "user"),
        };
        if (admin)
        {
            list.Add(new MenuArea("admin", Localization.Text.T("Admin.Title"), "shield"));
        }

        return list;
    }

    /// <summary>The menu a page belongs to, by its address.</summary>
    public static string AreaOf(string? path)
    {
        path ??= "/";
        bool Under(string prefix) => path.Equals(prefix, StringComparison.OrdinalIgnoreCase) || path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
        if (Under("/Admin"))
        {
            return "admin";
        }

        return Under("/Account") ? "settings" : "main";
    }

    public async Task<MenuModel> GetAsync()
    {
        if (_model is not null)
        {
            return _model;
        }

        var userId = me.RequiredId;
        var settings = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1);
        var dayAgo = DateTime.UtcNow.AddDays(-1);
        _model = new MenuModel
        {
            Locations = await LocationAccess.ListForMenuAsync(db, userId),
            Queue = await db.DownloadJobs.CountAsync(j => j.Status < DownloadStatus.Completed),
            Failed = await db.DownloadJobs.CountAsync(j => j.Status == DownloadStatus.Failed && j.CompletedDate >= dayAgo),
            Wanted = await db.LibraryItems.CountAsync(i => i.Status == LibraryStatus.Wanted && i.Monitored && i.SubscriptionUrl == null),
            QueuePaused = settings?.QueuePaused ?? false,
            SpeedLimitKbps = settings?.SpeedLimitKbps ?? 0,
        };
        return _model;
    }
}
