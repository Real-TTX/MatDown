using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Admin;

public sealed record ProfileRow(long Id, string Name, MediaType MediaType, string? Qualities, string? Languages, int MinScore, int Formats, bool IsDefault);

public sealed record ProfileDetail(long Id, string Name, MediaType MediaType, string? Qualities, string? Languages, int MinScore, int CutoffScore, long MinSizeMb, long MaxSizeMb,
    bool RejectSuspicious, bool IsDefault, string? Note);

/// <summary>The form of a quality profile as it comes from the page. <see cref="Qualities"/> and <see cref="Languages"/> are comma separated, best first.</summary>
public sealed record ProfileInput(string Name, MediaType MediaType, string? Qualities, string? Languages, int MinScore, int CutoffScore, long MinSizeMb, long MaxSizeMb,
    bool RejectSuspicious, bool IsDefault, string? Note);

/// <summary>A custom format with its points in a profile (0 = not used).</summary>
public sealed record ProfileFormatRow(long FormatId, string Name, string Pattern, bool Negate, int DefaultScore, int Score);

/// <summary>
/// The quality profiles, for administrators: list, edit, delete, and the points of every custom format in a profile. One profile per media type at most is the
/// default (setting it clears the others of that type). A new profile starts with the custom formats that have default points.
/// </summary>
public static partial class ProfileAdmin
{
    [GeneratedRegex("^[a-z0-9][a-z0-9+._-]{0,39}$")]
    private static partial Regex QualityRegex();

    [GeneratedRegex("^[a-z]{2,3}$")]
    private static partial Regex LanguageRegex();

    public static async Task<AdminList<ProfileRow>?> ListAsync(AppDbContext db, long adminId, AdminCriteria criteria, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var all = await db.QualityProfiles.AsNoTracking()
            .Select(p => new ProfileRow(p.Id, p.Name, p.MediaType, p.Qualities, p.Languages, p.MinScore, p.Formats.Count(f => f.CustomFormat!.UpdateState != SoftEntity.Deleted), p.IsDefault))
            .ToListAsync(ct);
        var query = all.Where(p => AdminCommon.Matches(criteria.Search, p.Name, p.Qualities, p.Languages))
            .Where(p => criteria.Kind is null || string.Equals(p.MediaType.ToString(), criteria.Kind, StringComparison.OrdinalIgnoreCase));
        query = (criteria.Sort, criteria.Descending) switch
        {
            ("media", false) => query.OrderBy(p => p.MediaType).ThenBy(p => p.Name),
            ("media", true) => query.OrderByDescending(p => p.MediaType).ThenBy(p => p.Name),
            (_, true) => query.OrderByDescending(p => p.Name, StringComparer.OrdinalIgnoreCase),
            _ => query.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
        };
        return AdminCommon.Page(all, query, criteria);
    }

    public static async Task<ProfileDetail?> GetAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        return await db.QualityProfiles.AsNoTracking().Where(p => p.Id == id)
            .Select(p => new ProfileDetail(p.Id, p.Name, p.MediaType, p.Qualities, p.Languages, p.MinScore, p.CutoffScore, p.MinSizeMb, p.MaxSizeMb, p.RejectSuspicious,
                p.IsDefault, p.Note))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Creates (<paramref name="id"/> null) or changes a quality profile.</summary>
    public static async Task<AdminSaved> SaveAsync(AppDbContext db, long adminId, long? id, ProfileInput input, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return AdminSaved.Denied();
        }

        QualityProfile? profile = null;
        if (id is { } existing && (profile = await db.QualityProfiles.FirstOrDefaultAsync(p => p.Id == existing, ct)) is null)
        {
            return AdminSaved.Denied();
        }

        var errors = new List<FieldError>();
        var name = AdminCommon.Clean(input.Name, 120);
        if (name is null)
        {
            errors.Add(new FieldError(nameof(ProfileInput.Name), Text.T("Common.NameRequired")));
        }

        var qualities = List(input.Qualities);
        if (qualities.Any(q => !QualityRegex().IsMatch(q)) || string.Join(',', qualities).Length > 500)
        {
            errors.Add(new FieldError(nameof(ProfileInput.Qualities), Text.T("Profiles.Error.Qualities")));
        }

        var languages = List(input.Languages);
        if (languages.Any(l => !LanguageRegex().IsMatch(l)) || string.Join(',', languages).Length > 100)
        {
            errors.Add(new FieldError(nameof(ProfileInput.Languages), Text.T("Profiles.Error.Languages")));
        }

        if (input.MinScore is < -100_000 or > 100_000)
        {
            errors.Add(new FieldError(nameof(ProfileInput.MinScore), Text.T("Profiles.Error.Score")));
        }

        if (input.CutoffScore is < 0 or > 100_000)
        {
            errors.Add(new FieldError(nameof(ProfileInput.CutoffScore), Text.T("Profiles.Error.Score")));
        }

        if (input.MinSizeMb < 0 || input.MinSizeMb > 10_000_000)
        {
            errors.Add(new FieldError(nameof(ProfileInput.MinSizeMb), Text.T("Profiles.Error.Size")));
        }

        if (input.MaxSizeMb < 0 || input.MaxSizeMb > 10_000_000 || (input.MaxSizeMb > 0 && input.MaxSizeMb < input.MinSizeMb))
        {
            errors.Add(new FieldError(nameof(ProfileInput.MaxSizeMb), Text.T("Profiles.Error.MaxSize")));
        }

        if (errors.Count > 0)
        {
            return AdminSaved.Invalid(errors);
        }

        var created = profile is null;
        profile ??= new QualityProfile();
        profile.Name = name!;
        profile.MediaType = Enum.IsDefined(input.MediaType) ? input.MediaType : MediaType.Other;
        profile.Qualities = qualities.Count == 0 ? null : string.Join(',', qualities);
        profile.Languages = languages.Count == 0 ? null : string.Join(',', languages);
        profile.MinScore = input.MinScore;
        profile.CutoffScore = input.CutoffScore;
        profile.MinSizeMb = input.MinSizeMb;
        profile.MaxSizeMb = input.MaxSizeMb;
        profile.RejectSuspicious = input.RejectSuspicious;
        profile.IsDefault = input.IsDefault;
        profile.Note = AdminCommon.Clean(input.Note, 1000);
        if (created)
        {
            foreach (var format in await db.CustomFormats.Where(f => f.DefaultScore != 0).ToListAsync(ct))
            {
                profile.Formats.Add(new QualityProfileFormat { CustomFormat = format, Score = format.DefaultScore });
            }

            db.QualityProfiles.Add(profile);
        }

        if (input.IsDefault)
        {
            foreach (var other in await db.QualityProfiles.Where(p => p.IsDefault && p.MediaType == profile.MediaType && p.Id != (id ?? 0)).ToListAsync(ct))
            {
                other.IsDefault = false;
            }
        }

        ActivityLog.Add(db, adminId, "profile", profile.Name, created ? "create" : "change");
        await db.SaveChangesAsync(ct);
        return AdminSaved.Done(profile.Id);
    }

    public static async Task<bool> DeleteAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return false;
        }

        var profile = await db.QualityProfiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is null)
        {
            return false;
        }

        db.QualityProfiles.Remove(profile);
        ActivityLog.Add(db, adminId, "profile", profile.Name, "delete");
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Every custom format with its points in the profile (0 = not used); null when the profile does not exist.</summary>
    public static async Task<IReadOnlyList<ProfileFormatRow>?> FormatsAsync(AppDbContext db, long adminId, long profileId, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct) || !await db.QualityProfiles.AnyAsync(p => p.Id == profileId, ct))
        {
            return null;
        }

        var scores = await db.QualityProfileFormats.AsNoTracking().Where(f => f.QualityProfileId == profileId).ToDictionaryAsync(f => f.CustomFormatId, f => f.Score, ct);
        var formats = await db.CustomFormats.AsNoTracking().OrderBy(f => f.Name).ToListAsync(ct);
        return formats.Select(f => new ProfileFormatRow(f.Id, f.Name, f.Pattern, f.Negate, f.DefaultScore, scores.GetValueOrDefault(f.Id))).ToList();
    }

    /// <summary>Saves the points of the custom formats in a profile: 0 removes a format from it. Unknown formats are ignored.</summary>
    public static async Task<bool> SaveFormatsAsync(AppDbContext db, long adminId, long profileId, IReadOnlyDictionary<long, int> scores, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return false;
        }

        var profile = await db.QualityProfiles.Include(p => p.Formats).FirstOrDefaultAsync(p => p.Id == profileId, ct);
        if (profile is null)
        {
            return false;
        }

        var known = await db.CustomFormats.Select(f => f.Id).ToListAsync(ct);
        foreach (var formatId in known)
        {
            var score = Math.Clamp(scores.GetValueOrDefault(formatId), -100_000, 100_000);
            var row = profile.Formats.FirstOrDefault(f => f.CustomFormatId == formatId);
            if (score == 0 && row is not null)
            {
                db.QualityProfileFormats.Remove(row);
            }
            else if (score != 0 && row is null)
            {
                profile.Formats.Add(new QualityProfileFormat { CustomFormatId = formatId, Score = score });
            }
            else if (row is not null)
            {
                row.Score = score;
            }
        }

        // a change counts as a change of the profile (its UpdateDate, the activity)
        profile.UpdateDate = DateTime.UtcNow;
        db.Entry(profile).State = EntityState.Modified;
        ActivityLog.Add(db, adminId, "profile", profile.Name, "formats");
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>A comma separated list in lower case, trimmed, without empty or doubled entries, in its order.</summary>
    private static List<string> List(string? text)
        => (text ?? string.Empty).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
}
