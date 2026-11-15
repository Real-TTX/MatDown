using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using MatDown.Services.Library;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Admin;

public sealed record CategoryRow(long Id, string Name, MediaType MediaType, string? Storage, string? Folder, string? Scheme, PostProcessing PostProcessing, DownloadPriority Priority,
    bool IsDefault, int SortOrder);

public sealed record CategoryDetail(long Id, string Name, MediaType MediaType, long? StorageLocationId, string? Folder, long? NamingSchemeId, PostProcessing PostProcessing,
    DownloadPriority Priority, string? IndexerCategories, bool IsDefault, int SortOrder, string? Note);

/// <summary>The form of a category as it comes from the page.</summary>
public sealed record CategoryInput(string Name, MediaType MediaType, long? StorageLocationId, string? Folder, long? NamingSchemeId, PostProcessing PostProcessing,
    DownloadPriority Priority, string? IndexerCategories, bool IsDefault, int SortOrder, string? Note);

/// <summary>What the edit page of a category offers: the active storages and the naming schemes.</summary>
public sealed record CategoryChoices(IReadOnlyList<(long Id, string Name)> Storages, IReadOnlyList<(long Id, string Name, MediaType MediaType)> Schemes);

/// <summary>
/// The categories (like those of SABnzbd), for administrators. A name is lower case (a-z, 0-9, - and _) and unique, as programs send it through the SABnzbd API; one
/// category at most is the default (setting it clears the others). The folder is a relative path inside the storage, cleaned part by part.
/// </summary>
public static partial class CategoryAdmin
{
    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,59}$")]
    private static partial Regex NameRegex();

    public static async Task<AdminList<CategoryRow>?> ListAsync(AppDbContext db, long adminId, AdminCriteria criteria, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var all = await db.Categories.AsNoTracking()
            .Select(c => new CategoryRow(c.Id, c.Name, c.MediaType, c.StorageLocation != null ? c.StorageLocation.Name : null, c.Folder,
                c.NamingScheme != null ? c.NamingScheme.Name : null, c.PostProcessing, c.Priority, c.IsDefault, c.SortOrder))
            .ToListAsync(ct);
        var query = all.Where(c => AdminCommon.Matches(criteria.Search, c.Name, c.Folder, c.Storage, c.Scheme))
            .Where(c => criteria.Kind is null || string.Equals(c.MediaType.ToString(), criteria.Kind, StringComparison.OrdinalIgnoreCase));
        query = (criteria.Sort, criteria.Descending) switch
        {
            ("name", false) => query.OrderBy(c => c.Name, StringComparer.Ordinal),
            ("name", true) => query.OrderByDescending(c => c.Name, StringComparer.Ordinal),
            ("media", false) => query.OrderBy(c => c.MediaType).ThenBy(c => c.Name, StringComparer.Ordinal),
            ("media", true) => query.OrderByDescending(c => c.MediaType).ThenBy(c => c.Name, StringComparer.Ordinal),
            (_, true) => query.OrderByDescending(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.Ordinal),
            _ => query.OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.Ordinal),
        };
        return AdminCommon.Page(all, query, criteria);
    }

    public static async Task<CategoryDetail?> GetAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        return await db.Categories.AsNoTracking().Where(c => c.Id == id)
            .Select(c => new CategoryDetail(c.Id, c.Name, c.MediaType, c.StorageLocationId, c.Folder, c.NamingSchemeId, c.PostProcessing, c.Priority, c.IndexerCategories,
                c.IsDefault, c.SortOrder, c.Note))
            .FirstOrDefaultAsync(ct);
    }

    public static async Task<CategoryChoices?> ChoicesAsync(AppDbContext db, long adminId, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var storages = await db.StorageLocations.AsNoTracking().Where(l => l.IsActive).OrderBy(l => l.Name).Select(l => new { l.Id, l.Name }).ToListAsync(ct);
        var schemes = await db.NamingSchemes.AsNoTracking().OrderBy(s => s.Name).Select(s => new { s.Id, s.Name, s.MediaType }).ToListAsync(ct);
        return new CategoryChoices(storages.Select(s => (s.Id, s.Name)).ToList(), schemes.Select(s => (s.Id, s.Name, s.MediaType)).ToList());
    }

    /// <summary>The next free sort order (a new category goes to the end).</summary>
    public static async Task<int> NextSortOrderAsync(AppDbContext db, long adminId, CancellationToken ct = default)
        => await AdminCommon.IsAdminAsync(db, adminId, ct) ? (await db.Categories.MaxAsync(c => (int?)c.SortOrder, ct) ?? 0) + 1 : 0;

    /// <summary>Creates (<paramref name="id"/> null) or changes a category.</summary>
    public static async Task<AdminSaved> SaveAsync(AppDbContext db, long adminId, long? id, CategoryInput input, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return AdminSaved.Denied();
        }

        Category? category = null;
        if (id is { } existing && (category = await db.Categories.FirstOrDefaultAsync(c => c.Id == existing, ct)) is null)
        {
            return AdminSaved.Denied();
        }

        var errors = new List<FieldError>();
        var name = (input.Name ?? string.Empty).Trim().ToLowerInvariant();
        if (!NameRegex().IsMatch(name))
        {
            errors.Add(new FieldError(nameof(CategoryInput.Name), Text.T("Categories.Error.Name")));
        }
        else if (await db.Categories.AnyAsync(c => c.Name == name && c.Id != (id ?? 0), ct))
        {
            errors.Add(new FieldError(nameof(CategoryInput.Name), Text.T("Categories.Error.NameTaken", name)));
        }

        if (input.StorageLocationId is { } storage && !await db.StorageLocations.AnyAsync(l => l.Id == storage && l.IsActive, ct))
        {
            errors.Add(new FieldError(nameof(CategoryInput.StorageLocationId), Text.T("Categories.Error.Storage")));
        }

        if (input.NamingSchemeId is { } scheme && !await db.NamingSchemes.AnyAsync(s => s.Id == scheme, ct))
        {
            errors.Add(new FieldError(nameof(CategoryInput.NamingSchemeId), Text.T("Categories.Error.Scheme")));
        }

        var folder = Folder(input.Folder, out var folderValid);
        if (!folderValid)
        {
            errors.Add(new FieldError(nameof(CategoryInput.Folder), Text.T("Categories.Error.Folder")));
        }

        var indexerCategories = AdminCommon.NewznabCategories(input.IndexerCategories, out var categoriesValid);
        if (!categoriesValid)
        {
            errors.Add(new FieldError(nameof(CategoryInput.IndexerCategories), Text.T("Indexers.Error.Categories")));
        }

        if (input.SortOrder is < 0 or > 10_000)
        {
            errors.Add(new FieldError(nameof(CategoryInput.SortOrder), Text.T("Categories.Error.SortOrder")));
        }

        if (errors.Count > 0)
        {
            return AdminSaved.Invalid(errors);
        }

        var created = category is null;
        category ??= new Category();
        category.Name = name;
        category.MediaType = Enum.IsDefined(input.MediaType) ? input.MediaType : MediaType.Other;
        category.StorageLocationId = input.StorageLocationId;
        category.Folder = folder;
        category.NamingSchemeId = input.NamingSchemeId;
        category.PostProcessing = Enum.IsDefined(input.PostProcessing) ? input.PostProcessing : PostProcessing.Delete;
        category.Priority = Enum.IsDefined(input.Priority) ? input.Priority : DownloadPriority.Normal;
        category.IndexerCategories = indexerCategories;
        category.SortOrder = input.SortOrder;
        category.Note = AdminCommon.Clean(input.Note, 1000);
        category.IsDefault = input.IsDefault;
        if (created)
        {
            db.Categories.Add(category);
        }

        // one default at most
        if (input.IsDefault)
        {
            foreach (var other in await db.Categories.Where(c => c.IsDefault && c.Id != (id ?? 0)).ToListAsync(ct))
            {
                other.IsDefault = false;
            }
        }

        ActivityLog.Add(db, adminId, "category", category.Name, created ? "create" : "change");
        await db.SaveChangesAsync(ct);
        return AdminSaved.Done(category.Id);
    }

    public static async Task<bool> DeleteAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return false;
        }

        var category = await db.Categories.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null)
        {
            return false;
        }

        db.Categories.Remove(category);
        ActivityLog.Add(db, adminId, "category", category.Name, "delete");
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>A relative folder, cleaned part by part (no <c>..</c>, no forbidden characters); null when empty.</summary>
    public static string? Folder(string? text, out bool valid)
    {
        valid = true;
        var parts = (text ?? string.Empty).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Any(p => p is "." or ".."))
        {
            valid = false;
            return null;
        }

        var clean = parts.Select(p => NamingEngine.CleanPart(p)).ToList();
        if (clean.Any(p => p is null))
        {
            valid = false;
            return null;
        }

        var folder = string.Join('/', clean);
        if (folder.Length > 500)
        {
            valid = false;
            return null;
        }

        return folder.Length == 0 ? null : folder;
    }
}
