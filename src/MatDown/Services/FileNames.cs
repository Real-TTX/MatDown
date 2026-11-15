namespace MatDown.Services;

/// <summary>Names of files and folders: what is allowed in a storage (every file system and share MatDown writes to).</summary>
public static class FileNames
{
    public const int MaxLength = 255;

    /// <summary>
    /// The name without control characters and the characters Windows, SMB and most NAS refuse (<c>/ \ : * ? " &lt; &gt; |</c>), trimmed, without dots at the end,
    /// at most <see cref="MaxLength"/> characters; null when nothing is left (or it is <c>.</c> / <c>..</c>).
    /// </summary>
    public static string? Clean(string? name)
    {
        var text = new string((name ?? string.Empty).Where(c => !char.IsControl(c) && c is not ('/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')).ToArray()).Trim().TrimEnd('.');
        if (text.Length == 0 || text is "." or "..")
        {
            return null;
        }

        return text.Length > MaxLength ? text[..MaxLength].TrimEnd() : text;
    }
}
