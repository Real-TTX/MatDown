using MatDown.Data;

namespace MatDown.Services.Library;

/// <summary>How the library looks: the icon of a media type and the tone of a state (the words still say the state).</summary>
public static class LibraryUi
{
    public static string Icon(MediaType type, bool subscription = false) => subscription ? "tv" : type switch
    {
        MediaType.Book or MediaType.Comic or MediaType.Magazine => "book",
        MediaType.Audiobook or MediaType.Music => "volume",
        MediaType.Movie or MediaType.Series => "image",
        MediaType.Video => "progress-play",
        MediaType.Software => "box",
        _ => "file",
    };

    public static string Tone(LibraryStatus status) => status switch
    {
        LibraryStatus.Available => "ok",
        LibraryStatus.Downloading => "info",
        LibraryStatus.Wanted => "warn",
        _ => "plain",
    };
}
