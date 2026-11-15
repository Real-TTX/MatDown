using MatDown.Data;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Activity;

public sealed record ActivityRow(long Id, DateTime Date, string Action, string? Target, string? Detail, string? UserName, long? JobId);

/// <summary>What happened: downloads, grabs, changes of the settings. Entries are added together with the change they describe (the same SaveChanges), or on their own.</summary>
public static class ActivityLog
{
    private static readonly AsyncLocal<string?> Source = new();

    /// <summary>
    /// Marks every entry written from here on in the current flow of work with where the changes come from (a call of the MCP server: <c>mcp</c>): it becomes the
    /// detail of the entry, or follows it (<c>… · mcp</c>). Dispose the answer to end it.
    /// </summary>
    public static IDisposable From(string source)
    {
        var before = Source.Value;
        Source.Value = source;
        return new SourceScope(before);
    }

    /// <summary>Adds an entry to the context (saved with the next SaveChanges).</summary>
    public static void Add(AppDbContext db, long? userId, string action, string? target = null, string? detail = null, long? jobId = null)
        => db.Activities.Add(new Data.Activity
        {
            UserId = userId,
            Action = Cut(action, 30)!,
            JobId = jobId is > 0 ? jobId : null,
            Target = Cut(target, 255),
            Detail = Cut(Source.Value is { } source ? (string.IsNullOrEmpty(detail) ? source : detail + " · " + source) : detail, 1000),
            OccurredDate = DateTime.UtcNow,
        });

    /// <summary>Writes an entry at once.</summary>
    public static async Task WriteAsync(AppDbContext db, long? userId, string action, string? target = null, string? detail = null, long? jobId = null, CancellationToken ct = default)
    {
        Add(db, userId, action, target, detail, jobId);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The whole log (administrators): who did what.</summary>
    public static async Task<(IReadOnlyList<ActivityRow> Rows, int Total)?> AllAsync(AppDbContext db, long adminId, string? search, string? action, int page, int pageSize, CancellationToken ct = default)
    {
        if (!await db.Users.AnyAsync(u => u.Id == adminId && u.Role == UserRole.Admin && u.IsActive, ct))
        {
            return null;
        }

        var query = db.Activities.AsQueryable();
        if (!string.IsNullOrWhiteSpace(action))
        {
            query = query.Where(a => a.Action == action);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(a => EF.Functions.ILike(a.Target ?? string.Empty, pattern) || EF.Functions.ILike(a.Detail ?? string.Empty, pattern)
                || db.Users.IgnoreQueryFilters().Any(u => u.Id == a.UserId && EF.Functions.ILike(u.DisplayName, pattern)));
        }

        var total = await query.CountAsync(ct);
        var rows = await Rows(db, query, pageSize, ct, (page - 1) * pageSize);
        return (rows, total);
    }

    /// <summary>The distinct actions of the log (the filter of the page).</summary>
    public static async Task<IReadOnlyList<string>> ActionsAsync(AppDbContext db, CancellationToken ct = default)
        => await db.Activities.Select(a => a.Action).Distinct().OrderBy(a => a).ToListAsync(ct);

    private static async Task<IReadOnlyList<ActivityRow>> Rows(AppDbContext db, IQueryable<Data.Activity> query, int count, CancellationToken ct, int skip = 0)
        => await query.OrderByDescending(a => a.OccurredDate).ThenByDescending(a => a.Id).Skip(skip).Take(count)
            .Select(a => new ActivityRow(a.Id, a.OccurredDate, a.Action, a.Target, a.Detail,
                db.Users.IgnoreQueryFilters().Where(u => u.Id == a.UserId).Select(u => u.DisplayName).FirstOrDefault(), a.JobId))
            .ToListAsync(ct);

    private static string? Cut(string? text, int max) => text is null ? null : text.Length > max ? text[..max] : text;

    private sealed class SourceScope(string? before) : IDisposable
    {
        public void Dispose() => Source.Value = before;
    }
}
