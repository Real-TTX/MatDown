using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Html;

namespace MatDown.Services;

/// <summary>Small helpers for the markup of the toolkit: icons, the logo, initials, sizes.</summary>
public static partial class Ui
{
    public const string AppId = "matdown";
    public const string AppName = "MatDown";

    /// <summary>The accent: an olive green (white text on it 5:1).</summary>
    public const string Accent = "#4d7c0f";

    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex NameRegex();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex ColourRegex();

    /// <summary>An icon from the page's inline sprite (the toolkit's and the app's own).</summary>
    public static IHtmlContent Icon(string name, string? extraClass = null, string? colour = null)
    {
        if (!NameRegex().IsMatch(name))
        {
            throw new ArgumentException($"'{name}' is not an icon name.", nameof(name));
        }

        var cls = string.IsNullOrEmpty(extraClass) ? "mat-icon" : $"mat-icon {extraClass}";
        var data = IsColour(colour) ? $" data-colour=\"{colour}\"" : string.Empty;
        return new HtmlString($"<svg class=\"{cls}\"{data} aria-hidden=\"true\" focusable=\"false\"><use href=\"#mat-i-{name}\"></use></svg>");
    }

    public static bool IsColour(string? value) => value is not null && ColourRegex().IsMatch(value);

    /// <summary>The logo of the menu and the sign-in: the mark of MatDown.</summary>
    public static IHtmlContent Logo(string size = "md")
        => new HtmlString($"<span class=\"mat-logo mat-logo--{size} md-logo\" role=\"img\" aria-label=\"{AppName}\"><svg class=\"mat-icon\" aria-hidden=\"true\" focusable=\"false\"><use href=\"#mat-i-matdown\"></use></svg></span>");

    public static string Initials(string name)
    {
        var letters = string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));
        return letters.Length == 0 ? "?" : letters;
    }

    /// <summary>A size for people: 812 B, 14.2 KB, 3.1 MB.</summary>
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        var culture = CultureInfo.CurrentUICulture;
        return unit == 0 ? $"{bytes} B" : value.ToString(value < 10 ? "0.0" : "0", culture) + " " + units[unit];
    }

    /// <summary>A speed for people: 812 B/s, 14.2 MB/s.</summary>
    public static string Speed(long bytesPerSecond) => Bytes(bytesPerSecond) + "/s";

    /// <summary>A duration for people: 45 s, 12 min, 3 h 20 min, 2 d 4 h.</summary>
    public static string Duration(long seconds)
    {
        if (seconds < 60)
        {
            return $"{Math.Max(0, seconds)} s";
        }

        if (seconds < 3600)
        {
            return $"{seconds / 60} min";
        }

        if (seconds < 86400)
        {
            var m = seconds % 3600 / 60;
            return m == 0 ? $"{seconds / 3600} h" : $"{seconds / 3600} h {m} min";
        }

        var h = seconds % 86400 / 3600;
        return h == 0 ? $"{seconds / 86400} d" : $"{seconds / 86400} d {h} h";
    }

    /// <summary>An age for people, as rough as it needs to be: 12 min, 5 h, 3 d, 14 mo, 2 y.</summary>
    public static string Age(TimeSpan age)
    {
        var seconds = (long)Math.Max(0, age.TotalSeconds);
        return seconds switch
        {
            < 3600 => $"{Math.Max(1, seconds / 60)} min",
            < 172800 => $"{seconds / 3600} h",
            < 5184000 => $"{seconds / 86400} d",
            < 63072000 => $"{seconds / 2592000} mo",
            _ => $"{seconds / 31536000} y",
        };
    }

    /// <summary>A share as a whole percent between 0 and 100.</summary>
    public static int Percent(long part, long whole) => whole <= 0 ? 0 : (int)Math.Clamp(part * 100 / whole, 0, 100);
}
