using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Services.Accounts;

namespace MatDown.Services.Admin;

/// <summary>What a list of the administration shows and in which order (as it comes from the toolbar).</summary>
public sealed record AdminCriteria(string? Search, string? Kind, string? State, string Sort, bool Descending, int Page, int PageSize);

/// <summary>A page of a list of the administration: the rows, how many there are in all and how many match the tools.</summary>
public sealed record AdminList<T>(IReadOnlyList<T> Items, int Total, int Matching);

/// <summary>The outcome of saving a form of the administration: the id of the record, or the errors by field; <see cref="NotAllowed"/> = not an administrator or no such record.</summary>
public sealed record AdminSaved(long? Id, IReadOnlyList<FieldError> Errors, bool NotAllowed = false)
{
    public bool Ok => !NotAllowed && Errors.Count == 0 && Id is not null;

    public static AdminSaved Denied() => new(null, [], true);

    public static AdminSaved Invalid(IReadOnlyList<FieldError> errors) => new(null, errors);

    public static AdminSaved Done(long id) => new(id, []);
}

/// <summary>What the administration pages share: the check of the administrator, the paging and the cleaning of small inputs.</summary>
public static partial class AdminCommon
{
    /// <summary>Is the actor an active administrator? Every function of the administration asks first.</summary>
    public static Task<bool> IsAdminAsync(AppDbContext db, long actorId, CancellationToken ct = default) => UserAdmin.IsAdminAsync(db, actorId, ct);

    /// <summary>A page of rows that were filtered and sorted in memory (the tables of the administration hold a few dozen rows).</summary>
    public static AdminList<T> Page<T>(IReadOnlyList<T> all, IEnumerable<T> matching, AdminCriteria criteria)
    {
        var list = matching.ToList();
        var page = Math.Max(1, criteria.Page);
        return new AdminList<T>(list.Skip((page - 1) * criteria.PageSize).Take(criteria.PageSize).ToList(), all.Count, list.Count);
    }

    /// <summary>Does a text contain the search (case-insensitive)? An empty search matches everything.</summary>
    public static bool Matches(string? search, params string?[] texts)
        => string.IsNullOrWhiteSpace(search) || texts.Any(t => t?.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>The text trimmed and cut to <paramref name="max"/>; null when empty.</summary>
    public static string? Clean(string? text, int max)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        return trimmed.Length > max ? trimmed[..max] : trimmed;
    }

    /// <summary>Newznab categories as <c>2000,5000</c> (spaces removed); null when empty, <c>false</c> in <paramref name="valid"/> when it is not a list of numbers.</summary>
    public static string? NewznabCategories(string? text, out bool valid)
    {
        var compact = string.Concat((text ?? string.Empty).Where(c => !char.IsWhiteSpace(c))).Trim(',');
        valid = compact.Length == 0 || CategoriesRegex().IsMatch(compact);
        return compact.Length == 0 ? null : compact;
    }

    /// <summary>An address with http or https.</summary>
    public static bool IsHttpUrl(string? text) => Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    /// <summary>A host name or an IP address (no scheme, no path).</summary>
    public static bool IsHost(string? text) => !string.IsNullOrWhiteSpace(text) && Uri.CheckHostName(text.Trim()) != UriHostNameType.Unknown;

    [GeneratedRegex(@"^\d{1,6}(,\d{1,6})*$")]
    private static partial Regex CategoriesRegex();
}
