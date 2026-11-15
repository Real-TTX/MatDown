using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using MatDown.Services.Indexers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Admin;

public sealed record IndexerRow(long Id, string Name, IndexerKind Kind, string? Url, int Priority, bool IsEnabled, bool EnableSearch, bool EnableAutomatic, DateTime? LastCheckDate,
    string? LastProblem);

/// <summary>An indexer for its edit page: everything but the key, of which only <see cref="HasKey"/> is told.</summary>
public sealed record IndexerDetail(long Id, string Name, IndexerKind Kind, string? Url, string? ApiPath, bool HasKey, string? Categories, int Priority, bool IsEnabled,
    bool EnableSearch, bool EnableAutomatic, DateTime? LastCheckDate, string? LastProblem, string? Capabilities, string? Note);

/// <summary>The form of an indexer as it comes from the page. An empty <see cref="ApiKey"/> keeps the stored one; <see cref="ClearKey"/> removes it.</summary>
public sealed record IndexerInput(string Name, IndexerKind Kind, string? Address, string? ApiPath, string? ApiKey, bool ClearKey, string? Categories, int Priority, bool IsEnabled,
    bool EnableSearch, bool EnableAutomatic, string? Note);

/// <summary>
/// The indexers (like those of Prowlarr), for administrators: list, edit, delete, test. The API key of a Newznab indexer and the member key of Anna's Archive are
/// encrypted with the protector <c>MatDown.Indexers</c> (the one the search uses) and never leave this class.
/// </summary>
public static class IndexerAdmin
{
    public const string Purpose = "MatDown.Indexers";

    public static async Task<AdminList<IndexerRow>?> ListAsync(AppDbContext db, long adminId, AdminCriteria criteria, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var all = await db.Indexers.AsNoTracking()
            .Select(i => new IndexerRow(i.Id, i.Name, i.Kind, i.Url, i.Priority, i.IsEnabled, i.EnableSearch, i.EnableAutomatic, i.LastCheckDate, i.LastProblem))
            .ToListAsync(ct);
        var query = all.Where(i => AdminCommon.Matches(criteria.Search, i.Name, i.Url))
            .Where(i => criteria.Kind is null || string.Equals(i.Kind.ToString(), criteria.Kind, StringComparison.OrdinalIgnoreCase))
            .Where(i => criteria.State switch
            {
                "enabled" => i.IsEnabled,
                "disabled" => !i.IsEnabled,
                "problem" => i.LastProblem is not null,
                _ => true,
            });
        query = (criteria.Sort, criteria.Descending) switch
        {
            ("kind", false) => query.OrderBy(i => i.Kind).ThenBy(i => i.Name),
            ("kind", true) => query.OrderByDescending(i => i.Kind).ThenBy(i => i.Name),
            ("priority", false) => query.OrderBy(i => i.Priority).ThenBy(i => i.Name),
            ("priority", true) => query.OrderByDescending(i => i.Priority).ThenBy(i => i.Name),
            (_, true) => query.OrderByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase),
            _ => query.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
        };
        return AdminCommon.Page(all, query, criteria);
    }

    public static async Task<IndexerDetail?> GetAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        return await db.Indexers.AsNoTracking().Where(i => i.Id == id)
            .Select(i => new IndexerDetail(i.Id, i.Name, i.Kind, i.Url, i.ApiPath, i.ApiKeyProtected != null, i.Categories, i.Priority, i.IsEnabled, i.EnableSearch,
                i.EnableAutomatic, i.LastCheckDate, i.LastProblem, i.Capabilities, i.Note))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Creates (<paramref name="id"/> null) or changes an indexer.</summary>
    public static async Task<AdminSaved> SaveAsync(AppDbContext db, IDataProtectionProvider protection, long adminId, long? id, IndexerInput input, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return AdminSaved.Denied();
        }

        Indexer? indexer = null;
        if (id is { } existing && (indexer = await db.Indexers.FirstOrDefaultAsync(i => i.Id == existing, ct)) is null)
        {
            return AdminSaved.Denied();
        }

        var (values, errors) = Check(input);
        if (errors.Count > 0)
        {
            return AdminSaved.Invalid(errors);
        }

        var created = indexer is null;
        indexer ??= new Indexer();
        Apply(indexer, values);
        if (input.ClearKey)
        {
            indexer.ApiKeyProtected = null;
        }
        else if (!string.IsNullOrWhiteSpace(input.ApiKey))
        {
            indexer.ApiKeyProtected = protection.CreateProtector(Purpose).Protect(input.ApiKey.Trim());
        }

        if (created)
        {
            db.Indexers.Add(indexer);
        }

        ActivityLog.Add(db, adminId, "indexer", indexer.Name, created ? "create" : "change");
        await db.SaveChangesAsync(ct);
        return AdminSaved.Done(indexer.Id);
    }

    public static async Task<bool> DeleteAsync(AppDbContext db, long adminId, long id, CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return false;
        }

        var indexer = await db.Indexers.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (indexer is null)
        {
            return false;
        }

        db.Indexers.Remove(indexer);
        ActivityLog.Add(db, adminId, "indexer", indexer.Name, "delete");
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Tests the values of the form (an empty key: the stored one) without saving them. For an existing indexer the outcome is kept (last check, problem, and the
    /// capabilities the indexer answered).
    /// </summary>
    public static async Task<Outcome<IndexerTest>> TestAsync(AppDbContext db, IDataProtectionProvider protection, SearchContext search, long adminId, long? id, IndexerInput input,
        CancellationToken ct = default)
    {
        if (!await AdminCommon.IsAdminAsync(db, adminId, ct))
        {
            return Outcome<IndexerTest>.Denied();
        }

        Indexer? stored = null;
        if (id is { } existing && (stored = await db.Indexers.FirstOrDefaultAsync(i => i.Id == existing, ct)) is null)
        {
            return Outcome<IndexerTest>.Denied();
        }

        var (values, errors) = Check(input);
        if (errors.Count > 0)
        {
            return Outcome<IndexerTest>.Fail(errors[0].Message, errors[0].Field);
        }

        var key = input.ClearKey ? null : !string.IsNullOrWhiteSpace(input.ApiKey) ? input.ApiKey.Trim() : Unprotect(protection, stored?.ApiKeyProtected);
        var probe = new Indexer { Id = stored?.Id ?? 0 };
        Apply(probe, values);
        IndexerTest result;
        try
        {
            var domain = await db.SystemSettings.AsNoTracking().Where(s => s.Id == 1).Select(s => s.AnnasArchiveDomain).FirstOrDefaultAsync(ct);
            result = await SearchService.TestAsync(search, probe, key, ct, domain);
        }
        catch (IndexerException ex)
        {
            result = new IndexerTest(false, ex.Message);
        }

        if (stored is not null)
        {
            stored.LastCheckDate = DateTime.UtcNow;
            stored.LastProblem = result.Ok ? null : Cut(result.Message, 500);
            if (result.Ok && result.Capabilities is not null)
            {
                stored.Capabilities = result.Capabilities;
            }

            await db.SaveChangesAsync(ct);
        }

        return Outcome<IndexerTest>.Success(result);
    }

    /// <summary>The name an indexer of a kind gets when the form leaves it empty (only kinds that have one site).</summary>
    public static string? DefaultName(IndexerKind kind) => kind switch
    {
        IndexerKind.AnnasArchive => "Anna's Archive",
        IndexerKind.InternetArchive => "Internet Archive",
        IndexerKind.YouTube => "YouTube",
        _ => null,
    };

    private static (IndexerInput Values, List<FieldError> Errors) Check(IndexerInput input)
    {
        var errors = new List<FieldError>();
        var kind = Enum.IsDefined(input.Kind) ? input.Kind : IndexerKind.Newznab;
        var name = AdminCommon.Clean(input.Name, 120) ?? DefaultName(kind);
        if (name is null)
        {
            errors.Add(new FieldError(nameof(IndexerInput.Name), Text.T("Common.NameRequired")));
        }

        var url = AdminCommon.Clean(input.Address, 500)?.TrimEnd('/');
        if (kind == IndexerKind.Newznab && url is null)
        {
            errors.Add(new FieldError(nameof(IndexerInput.Address), Text.T("Indexers.Error.UrlRequired")));
        }
        else if (url is not null && !AdminCommon.IsHttpUrl(url))
        {
            errors.Add(new FieldError(nameof(IndexerInput.Address), Text.T("Indexers.Error.Url")));
        }

        var apiPath = kind == IndexerKind.Newznab ? AdminCommon.Clean(input.ApiPath, 100) : null;
        if (apiPath is not null && !apiPath.StartsWith('/'))
        {
            apiPath = "/" + apiPath;
        }

        string? categories = null;
        if (kind == IndexerKind.Newznab)
        {
            categories = AdminCommon.NewznabCategories(input.Categories, out var valid);
            if (!valid)
            {
                errors.Add(new FieldError(nameof(IndexerInput.Categories), Text.T("Indexers.Error.Categories")));
            }
        }

        if (input.Priority is < 1 or > 50)
        {
            errors.Add(new FieldError(nameof(IndexerInput.Priority), Text.T("Indexers.Error.Priority")));
        }

        var values = input with
        {
            Name = name ?? string.Empty,
            Kind = kind,
            Address = kind is IndexerKind.Newznab or IndexerKind.AnnasArchive ? url : null,
            ApiPath = apiPath,
            Categories = categories,
            Note = AdminCommon.Clean(input.Note, 1000),
        };
        return (values, errors);
    }

    private static void Apply(Indexer indexer, IndexerInput values)
    {
        indexer.Name = values.Name;
        indexer.Kind = values.Kind;
        indexer.Url = values.Address;
        indexer.ApiPath = values.ApiPath;
        indexer.Categories = values.Categories;
        indexer.Priority = values.Priority;
        indexer.IsEnabled = values.IsEnabled;
        indexer.EnableSearch = values.EnableSearch;
        indexer.EnableAutomatic = values.EnableAutomatic;
        indexer.Note = values.Note;
    }

    private static string? Unprotect(IDataProtectionProvider protection, string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return null;
        }

        try
        {
            return protection.CreateProtector(Purpose).Unprotect(secret);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static string? Cut(string? text, int max) => text is null ? null : text.Length > max ? text[..max] : text;
}
