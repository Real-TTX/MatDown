using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Admin;

public sealed record FormatRow(long Id, string Name, string Pattern, bool Negate, int DefaultScore, int Profiles);

public sealed record FormatDetail(long Id, string Name, string Pattern, bool Negate, int DefaultScore, string? Note, int Profiles);

/// <summary>The form of a custom format as it comes from the page.</summary>
public sealed record FormatInput(string Name, string Pattern, bool Negate, int DefaultScore, string? Note);

/// <summary>
/// The custom formats, for administrators: a regular expression on the title of a release (case-insensitive), maybe negated. A pattern must compile and is run
/// with a timeout of 100 ms; the points come from the profiles. Deleting a format removes its points from every profile.
/// </summary>
public static class FormatAdmin
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);

    public static async Task<AdminList<FormatRow>?> ListAsync(AppDbContext db, long adminId, AdminCriteria criteria, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var all = await db.CustomFormats.AsNoTracking()
            .Select(f => new FormatRow(f.Id, f.Name, f.Pattern, f.Negate, f.DefaultScore,
                db.QualityProfileFormats.Count(p => p.CustomFormatId == f.Id && p.QualityProfile!.UpdateState != SoftEntity.Deleted)))
            .ToListAsync(ct);
        var query = all.Where(f => AdminCommon.Matches(criteria.Search, f.Name, f.Pattern))
            .Where(f => criteria.State switch
            {
                "positive" => f.DefaultScore > 0,
                "negative" => f.DefaultScore < 0,
                "unused" => f.Profiles == 0,
                _ => true,
            });
        query = (criteria.Sort, criteria.Descending) switch
        {
            ("score", false) => query.OrderBy(f => f.DefaultScore).ThenBy(f => f.Name),
            ("score", true) => query.OrderByDescending(f => f.DefaultScore).ThenBy(f => f.Name),
            (_, true) => query.OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase),
            _ => query.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
        };
        return AdminCommon.Page(all, query, criteria);
    }

    public static async Task<FormatDetail?> GetAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var profiles = await db.QualityProfileFormats.CountAsync(p => p.CustomFormatId == id && p.QualityProfile!.UpdateState != SoftEntity.Deleted, ct);
        return await db.CustomFormats.AsNoTracking().Where(f => f.Id == id)
            .Select(f => new FormatDetail(f.Id, f.Name, f.Pattern, f.Negate, f.DefaultScore, f.Note, profiles))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Why a pattern does not work (a sentence), or null when it compiles.</summary>
    public static string? PatternProblem(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return Text.T("Formats.Error.PatternRequired");
        }

        if (pattern.Length > 1000)
        {
            return Text.T("Formats.Error.PatternTooLong");
        }

        try
        {
            _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
            return null;
        }
        catch (ArgumentException ex)
        {
            return Text.T("Formats.Error.Pattern", ex.Message);
        }
    }

    /// <summary>Does a title match the format (the pattern, negated when asked)? Null when the pattern is broken or too slow for the title.</summary>
    public static bool? Matches(string pattern, bool negate, string title)
    {
        if (PatternProblem(pattern) is not null)
        {
            return null;
        }

        try
        {
            var match = Regex.IsMatch(title ?? string.Empty, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
            return negate ? !match : match;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>Creates (<paramref name="id"/> null) or changes a custom format.</summary>
    public static async Task<AdminSaved> SaveAsync(AppDbContext db, long adminId, long? id, FormatInput input, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return AdminSaved.Denied();
        }

        CustomFormat? format = null;
        if (id is { } existing && (format = await db.CustomFormats.FirstOrDefaultAsync(f => f.Id == existing, ct)) is null)
        {
            return AdminSaved.Denied();
        }

        var errors = new List<FieldError>();
        var name = AdminCommon.Clean(input.Name, 120);
        if (name is null)
        {
            errors.Add(new FieldError(nameof(FormatInput.Name), Text.T("Common.NameRequired")));
        }

        if (PatternProblem(input.Pattern) is { } problem)
        {
            errors.Add(new FieldError(nameof(FormatInput.Pattern), problem));
        }

        if (input.DefaultScore is < -100_000 or > 100_000)
        {
            errors.Add(new FieldError(nameof(FormatInput.DefaultScore), Text.T("Profiles.Error.Score")));
        }

        if (errors.Count > 0)
        {
            return AdminSaved.Invalid(errors);
        }

        var created = format is null;
        format ??= new CustomFormat();
        format.Name = name!;
        format.Pattern = input.Pattern.Trim();
        format.Negate = input.Negate;
        format.DefaultScore = input.DefaultScore;
        format.Note = AdminCommon.Clean(input.Note, 1000);
        if (created)
        {
            db.CustomFormats.Add(format);
        }

        ActivityLog.Add(db, adminId, "format", format.Name, created ? "create" : "change");
        await db.SaveChangesAsync(ct);
        return AdminSaved.Done(format.Id);
    }

    /// <summary>Deletes a custom format and its points in every profile.</summary>
    public static async Task<bool> DeleteAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return false;
        }

        var format = await db.CustomFormats.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (format is null)
        {
            return false;
        }

        // the points go for good; the format itself is deleted softly (set here, so no cascade of the context touches the rows a second time)
        db.QualityProfileFormats.RemoveRange(await db.QualityProfileFormats.Where(p => p.CustomFormatId == id).ToListAsync(ct));
        format.UpdateState = SoftEntity.Deleted;
        ActivityLog.Add(db, adminId, "format", format.Name, "delete");
        await db.SaveChangesAsync(ct);
        return true;
    }
}
