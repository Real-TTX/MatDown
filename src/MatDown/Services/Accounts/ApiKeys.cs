using System.Security.Cryptography;
using System.Text;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Activity;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Services.Accounts;

public sealed record ApiKeyRow(long Id, string Name, string Prefix, bool CanWrite, DateTime CreateDate, DateTime? LastUsedDate, DateTime? ExpiresDate);

/// <summary>Who an API key belongs to and what it may: the key of a request, checked.</summary>
public sealed record ApiCaller(long KeyId, string KeyName, long UserId, bool IsAdmin, bool CanWrite)
{
    /// <summary>The actor of the business layer for a call through this key.</summary>
    public Actor Actor(string source) => new(UserId, IsAdmin, CanWrite, source);
}

/// <summary>
/// Keys for programs: the MCP server, the API and the SABnzbd-compatible API (Sonarr, Radarr, Readarr, LazyLibrarian …). Made by a person for themselves, shown
/// once, kept as a SHA-256 hash; a key acts as its person (an administrator's key may do what an administrator may) and is either read-only or full.
/// </summary>
public static class ApiKeys
{
    public const string KeyPrefix = "md_";

    public static async Task<IReadOnlyList<ApiKeyRow>> ListAsync(AppDbContext db, long userId, CancellationToken ct = default)
        => await db.ApiKeys.AsNoTracking().Where(k => k.UserId == userId).OrderByDescending(k => k.CreateDate)
            .Select(k => new ApiKeyRow(k.Id, k.Name, k.Prefix, k.CanWrite, k.CreateDate, k.LastUsedDate, k.ExpiresDate)).ToListAsync(ct);

    /// <summary>Makes a new key for the person; answers it (the only time it can be seen).</summary>
    public static async Task<Outcome<string>> CreateAsync(AppDbContext db, long userId, string name, bool canWrite, int? days, CancellationToken ct = default)
    {
        var clean = (name ?? string.Empty).Trim();
        if (clean.Length == 0)
        {
            return Outcome<string>.Fail(Text.T("Common.NameRequired"), "Name");
        }

        if (days is < 1 or > 3650)
        {
            return Outcome<string>.Fail(Text.T("ApiKeys.Days.Invalid"), "Days");
        }

        if (await db.ApiKeys.CountAsync(k => k.UserId == userId, ct) >= 50)
        {
            return Outcome<string>.Fail(Text.T("ApiKeys.TooMany"), "Name");
        }

        // 32 characters of a-z and 2-7 (160 bits): md_ + the key, as programs expect a plain token
        const string alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        var key = KeyPrefix + new string(RandomNumberGenerator.GetItems<char>(alphabet, 32));
        db.ApiKeys.Add(new ApiKey
        {
            UserId = userId,
            Name = clean.Length > 80 ? clean[..80] : clean,
            Hash = Hash(key),
            Prefix = key[..8],
            CanWrite = canWrite,
            ExpiresDate = days is { } d ? DateTime.UtcNow.AddDays(d) : null,
        });
        ActivityLog.Add(db, userId, "apikey", clean, canWrite ? "full" : "read");
        await db.SaveChangesAsync(ct);
        return Outcome<string>.Success(key);
    }

    public static async Task<bool> DeleteAsync(AppDbContext db, long userId, long id, CancellationToken ct = default)
    {
        var key = await db.ApiKeys.FirstOrDefaultAsync(k => k.Id == id && k.UserId == userId, ct);
        if (key is null)
        {
            return false;
        }

        db.ApiKeys.Remove(key);
        ActivityLog.Add(db, userId, "apikey", key.Name, "revoked");
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>The caller of a key (its person active, the key not expired), or null. Remembers the last use (at most every 5 minutes).</summary>
    public static async Task<ApiCaller?> AuthenticateAsync(AppDbContext db, string? key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200)
        {
            return null;
        }

        var hash = Hash(key.Trim());
        var found = await db.ApiKeys.Include(k => k.User).FirstOrDefaultAsync(k => k.Hash == hash, ct);
        if (found?.User is not { IsActive: true } user || (found.ExpiresDate is { } exp && exp < DateTime.UtcNow))
        {
            return null;
        }

        if (found.LastUsedDate is null || found.LastUsedDate < DateTime.UtcNow.AddMinutes(-5))
        {
            found.LastUsedDate = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        return new ApiCaller(found.Id, found.Name, user.Id, user.Role == UserRole.Admin, found.CanWrite);
    }

    /// <summary>The key of a request: <c>Authorization: Bearer</c>, <c>X-Api-Key</c>, or the query <c>apikey</c> (what the SABnzbd API and Newznab clients send).</summary>
    public static string? KeyOf(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return header[7..].Trim();
        }

        if (http.Request.Headers.TryGetValue("X-Api-Key", out var x) && !string.IsNullOrWhiteSpace(x))
        {
            return x.ToString();
        }

        return http.Request.Query.TryGetValue("apikey", out var q) && !string.IsNullOrWhiteSpace(q) ? q.ToString() : null;
    }

    private static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
