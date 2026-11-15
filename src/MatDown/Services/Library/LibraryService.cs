using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Library;

/// <summary>What the list of the library shows and in which order (as it comes from the toolbar).</summary>
public sealed record LibraryCriteria(string? Search, MediaType? Type, LibraryStatus? Status, bool? Subscriptions, string Sort, bool Descending, int Page, int PageSize);

public sealed record LibraryRow(long Id, MediaType MediaType, string Title, string? Creator, int? Year, LibraryStatus Status, bool Monitored, bool Subscription, string? CoverUrl,
    int Files, long Bytes, DateTime? LastSearch, long? OwnerId);

public sealed record LibraryList(IReadOnlyList<LibraryRow> Items, int Total, int Matching);

/// <summary>The form of a library item as it comes from a page (not yet checked).</summary>
public sealed record LibraryInput(
    MediaType MediaType,
    string Title,
    string? Creator,
    int? Year,
    string? Series,
    string? SeriesIndex,
    string? Isbn,
    string? Language,
    string? Description,
    string? CoverUrl,
    string? ExternalIds,
    bool Monitored,
    long? QualityProfileId,
    long? CategoryId,
    string? SearchTerm,
    string? SubscriptionUrl,
    int SubscriptionMaxAgeDays,
    int SubscriptionKeepCount,
    string? Note,
    bool Ignored = false);

/// <summary>The choices of the search page and the library forms: profiles and indexers.</summary>
public sealed record SearchOptions(IReadOnlyList<(long Id, string Name, MediaType MediaType)> Profiles, IReadOnlyList<(long Id, string Name)> Indexers);

/// <summary>
/// THE business layer of the library (static): the list, an item, adding and changing (every person may add; an item is changed by who added it or an administrator),
/// removing (with or without its files), the files of an item and the wanted items for the automatic search. A subscription is an item with an address (a channel or
/// a playlist): <see cref="SubscriptionMonitor"/> downloads its new entries.
/// </summary>
public static class LibraryService
{
    public static async Task<SearchOptions> SearchOptionsAsync(AppDbContext db, CancellationToken ct = default)
    {
        var profiles = await db.QualityProfiles.AsNoTracking().OrderBy(p => p.MediaType).ThenBy(p => p.Name).Select(p => new { p.Id, p.Name, p.MediaType }).ToListAsync(ct);
        var indexers = await db.Indexers.AsNoTracking().Where(i => i.IsEnabled && i.EnableSearch).OrderBy(i => i.Priority).ThenBy(i => i.Name).Select(i => new { i.Id, i.Name }).ToListAsync(ct);
        return new SearchOptions(profiles.Select(p => (p.Id, p.Name, p.MediaType)).ToList(), indexers.Select(i => (i.Id, i.Name)).ToList());
    }

    public static async Task<LibraryList> ListAsync(AppDbContext db, Actor actor, LibraryCriteria criteria, CancellationToken ct = default)
    {
        var query = db.LibraryItems.AsNoTracking();
        if (criteria.Type is { } type)
        {
            query = query.Where(i => i.MediaType == type);
        }

        if (criteria.Status is { } status)
        {
            query = status == LibraryStatus.Wanted
                ? query.Where(i => i.Status == LibraryStatus.Wanted && i.Monitored && i.SubscriptionUrl == null)
                : query.Where(i => i.Status == status);
        }

        if (criteria.Subscriptions is { } subscriptions)
        {
            query = subscriptions ? query.Where(i => i.SubscriptionUrl != null) : query.Where(i => i.SubscriptionUrl == null);
        }

        if (!string.IsNullOrWhiteSpace(criteria.Search))
        {
            var pattern = "%" + criteria.Search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(i => EF.Functions.ILike(i.Title, pattern) || EF.Functions.ILike(i.Creator ?? string.Empty, pattern)
                || EF.Functions.ILike(i.Series ?? string.Empty, pattern) || EF.Functions.ILike(i.Isbn ?? string.Empty, pattern));
        }

        query = (criteria.Sort, criteria.Descending) switch
        {
            ("creator", false) => query.OrderBy(i => i.Creator).ThenBy(i => i.Title),
            ("creator", true) => query.OrderByDescending(i => i.Creator).ThenBy(i => i.Title),
            ("year", false) => query.OrderBy(i => i.Year).ThenBy(i => i.Title),
            ("year", true) => query.OrderByDescending(i => i.Year).ThenBy(i => i.Title),
            ("added", false) => query.OrderBy(i => i.CreateDate),
            ("added", true) => query.OrderByDescending(i => i.CreateDate),
            (_, true) => query.OrderByDescending(i => i.Title),
            _ => query.OrderBy(i => i.Title),
        };

        var total = await db.LibraryItems.CountAsync(ct);
        var matching = await query.CountAsync(ct);
        var rows = await query.Skip((criteria.Page - 1) * criteria.PageSize).Take(criteria.PageSize)
            .Select(i => new LibraryRow(i.Id, i.MediaType, i.Title, i.Creator, i.Year, i.Status, i.Monitored, i.SubscriptionUrl != null, i.CoverUrl,
                i.Files.Count, i.Files.Sum(f => (long?)f.Size) ?? 0, i.LastSearchDate, i.CreateUserId))
            .ToListAsync(ct);
        return new LibraryList(rows, total, matching);
    }

    /// <summary>An item with its files; null when it does not exist.</summary>
    public static Task<LibraryItem?> FindAsync(AppDbContext db, Actor actor, long id, CancellationToken ct = default)
        => db.LibraryItems.AsNoTracking().Include(i => i.Files).Include(i => i.Category).Include(i => i.QualityProfile).FirstOrDefaultAsync(i => i.Id == id, ct);

    /// <summary>Adds (<paramref name="id"/> null) or changes an item. Answers the item, or the field and message of what is wrong.</summary>
    public static async Task<Outcome<LibraryItem>> SaveAsync(AppDbContext db, Actor actor, long? id, LibraryInput input, CancellationToken ct = default)
    {
        if (!actor.CanWrite)
        {
            return Outcome<LibraryItem>.Denied();
        }

        LibraryItem item;
        if (id is { } existing)
        {
            var found = await db.LibraryItems.FirstOrDefaultAsync(i => i.Id == existing, ct);
            if (found is null || !actor.MayChange(found.CreateUserId))
            {
                return Outcome<LibraryItem>.Denied();
            }

            item = found;
        }
        else
        {
            item = new LibraryItem { CreateUserId = actor.UserId };
            db.LibraryItems.Add(item);
        }

        var title = (input.Title ?? string.Empty).Trim();
        var subscription = string.IsNullOrWhiteSpace(input.SubscriptionUrl) ? null : input.SubscriptionUrl.Trim();
        if (title.Length == 0 && subscription is null)
        {
            return Outcome<LibraryItem>.Fail(Text.T("Library.Error.Title"), nameof(LibraryInput.Title));
        }

        if (subscription is not null && (!Uri.TryCreate(subscription, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
        {
            return Outcome<LibraryItem>.Fail(Text.T("Library.Error.Subscription"), nameof(LibraryInput.SubscriptionUrl));
        }

        if (input.Year is < 0 or > 3000)
        {
            return Outcome<LibraryItem>.Fail(Text.T("Library.Error.Year"), nameof(LibraryInput.Year));
        }

        if (input.CoverUrl is { Length: > 0 } cover && (!Uri.TryCreate(cover, UriKind.Absolute, out var coverUri) || coverUri.Scheme != "https"))
        {
            return Outcome<LibraryItem>.Fail(Text.T("Library.Error.Cover"), nameof(LibraryInput.CoverUrl));
        }

        if (input.QualityProfileId is { } pid && !await db.QualityProfiles.AnyAsync(p => p.Id == pid, ct))
        {
            return Outcome<LibraryItem>.Fail(Text.T("Common.NotAllowed"), nameof(LibraryInput.QualityProfileId));
        }

        if (input.CategoryId is { } cid && !await db.Categories.AnyAsync(c => c.Id == cid, ct))
        {
            return Outcome<LibraryItem>.Fail(Text.T("Common.NotAllowed"), nameof(LibraryInput.CategoryId));
        }

        item.MediaType = input.MediaType;
        item.Title = Cut(title.Length == 0 ? subscription! : title, 500)!;
        item.Creator = Cut(Clean(input.Creator), 300);
        item.Year = input.Year;
        item.Series = Cut(Clean(input.Series), 300);
        item.SeriesIndex = Cut(Clean(input.SeriesIndex), 20);
        item.Isbn = Cut(Clean(input.Isbn)?.Replace("-", string.Empty).Replace(" ", string.Empty), 20);
        item.Language = Cut(Clean(input.Language)?.ToLowerInvariant(), 10);
        item.Description = Cut(Clean(input.Description), 10000);
        item.CoverUrl = Cut(Clean(input.CoverUrl), 1000);
        item.ExternalIds = Cut(Clean(input.ExternalIds), 2000);
        item.Monitored = input.Monitored;
        item.QualityProfileId = input.QualityProfileId;
        item.CategoryId = input.CategoryId;
        item.SearchTerm = Cut(Clean(input.SearchTerm), 500);
        item.SubscriptionUrl = Cut(subscription, 1000);
        item.SubscriptionMaxAgeDays = Math.Clamp(input.SubscriptionMaxAgeDays, 0, 3650);
        item.SubscriptionKeepCount = Math.Clamp(input.SubscriptionKeepCount, 0, 10000);
        item.Note = Cut(Clean(input.Note), 2000);
        if (input.Ignored)
        {
            item.Status = LibraryStatus.Ignored;
        }
        else if (item.Status == LibraryStatus.Ignored)
        {
            item.Status = await db.LibraryFiles.AnyAsync(f => f.LibraryItemId == item.Id, ct) ? LibraryStatus.Available : LibraryStatus.Wanted;
        }

        await db.SaveChangesAsync(ct);
        ActivityLog.Add(db, actor.UserId, subscription is null ? "library" : "subscription", item.Title, id is null ? "add" : "change");
        await db.SaveChangesAsync(ct);
        return Outcome<LibraryItem>.Success(item);
    }

    /// <summary>Removes an item (softly); its files stay in the storage.</summary>
    public static async Task<Outcome<bool>> DeleteAsync(AppDbContext db, Actor actor, long id, CancellationToken ct = default)
    {
        var item = await db.LibraryItems.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null || !actor.MayChange(item.CreateUserId))
        {
            return Outcome<bool>.Denied();
        }

        db.LibraryItems.Remove(item);
        ActivityLog.Add(db, actor.UserId, "library", item.Title, "delete");
        await db.SaveChangesAsync(ct);
        return Outcome<bool>.Success(true);
    }

    /// <summary>Monitors or stops monitoring items (the automatic search and the subscriptions look only at monitored ones).</summary>
    public static async Task<Outcome<int>> SetMonitoredAsync(AppDbContext db, Actor actor, IReadOnlyCollection<long> ids, bool monitored, CancellationToken ct = default)
    {
        var items = await db.LibraryItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        if (!actor.CanWrite || items.Count == 0 || items.Any(i => !actor.MayChange(i.CreateUserId)))
        {
            return Outcome<int>.Denied();
        }

        items.ForEach(i => i.Monitored = monitored);
        await db.SaveChangesAsync(ct);
        return Outcome<int>.Success(items.Count);
    }

    /// <summary>The downloads of an item (newest first).</summary>
    public static async Task<IReadOnlyList<(long Id, string Name, DownloadStatus Status, DateTime Created, int? Score)>> DownloadsAsync(AppDbContext db, long itemId, CancellationToken ct = default)
    {
        var rows = await db.DownloadJobs.AsNoTracking().Where(j => j.LibraryItemId == itemId).OrderByDescending(j => j.CreateDate).Take(100)
            .Select(j => new { j.Id, j.Name, j.Status, j.CreateDate, j.Score }).ToListAsync(ct);
        return rows.Select(r => (r.Id, r.Name, r.Status, r.CreateDate, r.Score)).ToList();
    }

    /// <summary>What the automatic search asks for an item: its own term, else the title and the creator.</summary>
    public static string QueryOf(LibraryItem item)
        => !string.IsNullOrWhiteSpace(item.SearchTerm) ? item.SearchTerm.Trim() : string.Join(' ', new[] { item.Title, item.Creator }.Where(s => !string.IsNullOrWhiteSpace(s)));

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string? Cut(string? text, int max) => text is null ? null : text.Length > max ? text[..max] : text;
}
