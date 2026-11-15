using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using MatDown.Services.Library;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Admin;

public sealed record NamingRow(long Id, string Name, MediaType MediaType, string? FolderTemplate, string? FileTemplate, string PreviewFolder, string? PreviewFile, int UsedBy);

public sealed record NamingDetail(long Id, string Name, MediaType MediaType, string? FolderTemplate, string? FileTemplate, string? SpaceReplacement, string? InvalidReplacement,
    string? Note, int UsedBy);

/// <summary>The form of a naming scheme as it comes from the page.</summary>
public sealed record NamingInput(string Name, MediaType MediaType, string? FolderTemplate, string? FileTemplate, string? SpaceReplacement, string? InvalidReplacement, string? Note);

public enum NamingDeleted
{
    Done,
    NotFound,

    /// <summary>A category still names files with it.</summary>
    InUse,
}

/// <summary>
/// The naming schemes, for administrators: list, edit, preview, delete. A template may only use the tokens of <see cref="NamingEngine.Tokens"/>; a scheme that a
/// category uses cannot be deleted.
/// </summary>
public static class NamingAdmin
{
    public static async Task<AdminList<NamingRow>?> ListAsync(AppDbContext db, long adminId, AdminCriteria criteria, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var schemes = await db.NamingSchemes.AsNoTracking().ToListAsync(ct);
        var used = await db.Categories.AsNoTracking().Where(c => c.NamingSchemeId != null).GroupBy(c => c.NamingSchemeId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Id, g => g.Count, ct);
        var all = schemes.Select(s =>
        {
            var (folder, file) = NamingEngine.Preview(s);
            return new NamingRow(s.Id, s.Name, s.MediaType, s.FolderTemplate, s.FileTemplate, folder, file, used.GetValueOrDefault(s.Id));
        }).ToList();
        var query = all.Where(s => AdminCommon.Matches(criteria.Search, s.Name, s.FolderTemplate, s.FileTemplate))
            .Where(s => criteria.Kind is null || string.Equals(s.MediaType.ToString(), criteria.Kind, StringComparison.OrdinalIgnoreCase));
        query = (criteria.Sort, criteria.Descending) switch
        {
            ("media", false) => query.OrderBy(s => s.MediaType).ThenBy(s => s.Name),
            ("media", true) => query.OrderByDescending(s => s.MediaType).ThenBy(s => s.Name),
            (_, true) => query.OrderByDescending(s => s.Name, StringComparer.OrdinalIgnoreCase),
            _ => query.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
        };
        return AdminCommon.Page(all, query, criteria);
    }

    public static async Task<NamingDetail?> GetAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var used = await db.Categories.CountAsync(c => c.NamingSchemeId == id, ct);
        return await db.NamingSchemes.AsNoTracking().Where(s => s.Id == id)
            .Select(s => new NamingDetail(s.Id, s.Name, s.MediaType, s.FolderTemplate, s.FileTemplate, s.SpaceReplacement, s.InvalidReplacement, s.Note, used))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>The folder and the file name the values of a form give with the example values (nothing is saved).</summary>
    public static (string Folder, string? File) Preview(NamingInput input)
        => NamingEngine.Preview(new NamingScheme
        {
            FolderTemplate = input.FolderTemplate,
            FileTemplate = input.FileTemplate,
            SpaceReplacement = Replacement(input.SpaceReplacement),
            InvalidReplacement = Replacement(input.InvalidReplacement),
        });

    /// <summary>Checks a form: the name, the templates (balanced braces, known tokens) and the replacements. Answers the errors by field.</summary>
    public static List<FieldError> Check(NamingInput input)
    {
        var errors = new List<FieldError>();
        if (AdminCommon.Clean(input.Name, 120) is null)
        {
            errors.Add(new FieldError(nameof(NamingInput.Name), Text.T("Common.NameRequired")));
        }

        if (NamingEngine.Check(input.FolderTemplate) is { } folderToken)
        {
            errors.Add(new FieldError(nameof(NamingInput.FolderTemplate), Text.T("Naming.Error.Token", folderToken)));
        }
        else if ((input.FolderTemplate?.Length ?? 0) > 500)
        {
            errors.Add(new FieldError(nameof(NamingInput.FolderTemplate), Text.T("Naming.Error.TooLong")));
        }

        if (NamingEngine.Check(input.FileTemplate) is { } fileToken)
        {
            errors.Add(new FieldError(nameof(NamingInput.FileTemplate), Text.T("Naming.Error.Token", fileToken)));
        }
        else if ((input.FileTemplate?.Length ?? 0) > 500)
        {
            errors.Add(new FieldError(nameof(NamingInput.FileTemplate), Text.T("Naming.Error.TooLong")));
        }
        else if (input.FileTemplate?.Contains('/') == true || input.FileTemplate?.Contains('\\') == true)
        {
            errors.Add(new FieldError(nameof(NamingInput.FileTemplate), Text.T("Naming.Error.Slash")));
        }

        if (!IsReplacement(input.SpaceReplacement))
        {
            errors.Add(new FieldError(nameof(NamingInput.SpaceReplacement), Text.T("Naming.Error.Replacement")));
        }

        if (!IsReplacement(input.InvalidReplacement))
        {
            errors.Add(new FieldError(nameof(NamingInput.InvalidReplacement), Text.T("Naming.Error.Replacement")));
        }

        return errors;
    }

    /// <summary>Creates (<paramref name="id"/> null) or changes a naming scheme.</summary>
    public static async Task<AdminSaved> SaveAsync(AppDbContext db, long adminId, long? id, NamingInput input, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return AdminSaved.Denied();
        }

        NamingScheme? scheme = null;
        if (id is { } existing && (scheme = await db.NamingSchemes.FirstOrDefaultAsync(s => s.Id == existing, ct)) is null)
        {
            return AdminSaved.Denied();
        }

        var errors = Check(input);
        if (errors.Count > 0)
        {
            return AdminSaved.Invalid(errors);
        }

        var created = scheme is null;
        scheme ??= new NamingScheme();
        scheme.Name = AdminCommon.Clean(input.Name, 120)!;
        scheme.MediaType = Enum.IsDefined(input.MediaType) ? input.MediaType : MediaType.Other;
        scheme.FolderTemplate = AdminCommon.Clean(input.FolderTemplate, 500);
        scheme.FileTemplate = AdminCommon.Clean(input.FileTemplate, 500);
        scheme.SpaceReplacement = Replacement(input.SpaceReplacement);
        scheme.InvalidReplacement = Replacement(input.InvalidReplacement);
        scheme.Note = AdminCommon.Clean(input.Note, 1000);
        if (created)
        {
            db.NamingSchemes.Add(scheme);
        }

        ActivityLog.Add(db, adminId, "naming", scheme.Name, created ? "create" : "change");
        await db.SaveChangesAsync(ct);
        return AdminSaved.Done(scheme.Id);
    }

    /// <summary>Deletes a naming scheme; refused while a category uses it.</summary>
    public static async Task<NamingDeleted> DeleteAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return NamingDeleted.NotFound;
        }

        var scheme = await db.NamingSchemes.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (scheme is null)
        {
            return NamingDeleted.NotFound;
        }

        if (await db.Categories.AnyAsync(c => c.NamingSchemeId == id, ct))
        {
            return NamingDeleted.InUse;
        }

        db.NamingSchemes.Remove(scheme);
        ActivityLog.Add(db, adminId, "naming", scheme.Name, "delete");
        await db.SaveChangesAsync(ct);
        return NamingDeleted.Done;
    }

    /// <summary>A replacement keeps its spaces (a space is a fine replacement for a colon); empty = none.</summary>
    private static string? Replacement(string? text) => string.IsNullOrEmpty(text) ? null : text.Length > 5 ? text[..5] : text;

    private static bool IsReplacement(string? text)
        => string.IsNullOrEmpty(text) || (text.Length <= 5 && !text.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'));
}
