namespace MatDown.Services;

/// <summary>
/// Who does something, for the permission checks of the business layer: a person (signed in, or through one of their API keys), or MatDown itself (the automatic
/// search, a subscription, the platform API of a broker). <see cref="CanWrite"/> is false for a read-only API key. <see cref="Source"/> is written to the activity
/// log and the history (web, api, sabnzbd, mcp, library, subscription, platform).
/// </summary>
public sealed record Actor(long? UserId, bool IsAdmin, bool CanWrite = true, string Source = "web")
{
    /// <summary>MatDown itself: may do everything.</summary>
    public static Actor System(string source) => new(null, true, true, source);

    /// <summary>A person in the browser.</summary>
    public static Actor Person(long userId, bool isAdmin) => new(userId, isAdmin);

    /// <summary>May the actor change a download someone added (administrators and MatDown itself all, people their own)?</summary>
    public bool MayChange(long? ownerId) => CanWrite && (IsAdmin || (UserId is { } id && id == ownerId));

    /// <summary>May the actor change what belongs to the whole installation (the queue as a whole, the settings)?</summary>
    public bool MayAdminister => CanWrite && IsAdmin;
}
