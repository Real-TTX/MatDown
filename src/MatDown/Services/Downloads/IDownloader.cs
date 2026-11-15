using MatDown.Data;

namespace MatDown.Services.Downloads;

/// <summary>
/// One kind of download (Usenet, http, the Internet Archive, Anna's Archive, yt-dlp). The <see cref="DownloadManager"/> calls <see cref="RunAsync"/> with the job and
/// its work folder; the downloader writes the files there, reports its progress through the context and honours the speed limit (<see cref="JobContext.Limiter"/>)
/// and the cancellation (pause, delete, the app stops). It does not rename or move anything: post-processing and the import into the storage follow
/// (<see cref="PostProcessor"/>, <see cref="Importer"/>).
/// </summary>
public interface IDownloader
{
    DownloadKind Kind { get; }

    /// <summary>Downloads everything of the job into <see cref="JobContext.WorkFolder"/>. Throws <see cref="DownloadException"/> with a sentence for a person when it fails.</summary>
    Task<DownloadResult> RunAsync(JobContext context);
}

/// <summary>
/// What a downloader answers. <see cref="Name"/> may correct the name of the job (the title of a video, the file name an address answered with);
/// <see cref="Metadata"/> are values for the naming scheme (<c>Title</c>, <c>Channel</c>, <c>UploadDate</c> …); <see cref="NeedsRepair"/> asks the post-processing
/// to run par2 even when the category says only to unpack (Usenet: articles were missing).
/// </summary>
public sealed record DownloadResult(
    string? Name = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    bool NeedsRepair = false,
    string? Password = null);

/// <summary>A download failed: <see cref="Exception.Message"/> is a sentence for a person. <see cref="Retry"/>: a later try may work (a server was busy).</summary>
public sealed class DownloadException(string message, bool retry = false, Exception? inner = null) : Exception(message, inner)
{
    public bool Retry { get; } = retry;
}

/// <summary>Everything a downloader gets for one job.</summary>
public sealed class JobContext
{
    public required long JobId { get; init; }

    public required Guid Token { get; init; }

    public required string Name { get; init; }

    public required DownloadKind Kind { get; init; }

    /// <summary>The address, identifier, MD5 or (Usenet) the path of the stored NZB.</summary>
    public required string Source { get; init; }

    /// <summary>The JSON of <see cref="DownloadJob.SourceDetail"/>, if any.</summary>
    public string? SourceDetail { get; init; }

    /// <summary>The password of the archives, if known (decrypted).</summary>
    public string? Password { get; init; }

    /// <summary>The empty or half-filled folder to write into (a resumed job finds what it wrote before).</summary>
    public required string WorkFolder { get; init; }

    public required JobProgress Progress { get; init; }

    public required SpeedLimiter Limiter { get; init; }

    public required IServiceProvider Services { get; init; }

    /// <summary>The settings of the downloader at the start of the job.</summary>
    public required SystemSetting Settings { get; init; }

    /// <summary>Cancelled when the job is paused or deleted or the app stops.</summary>
    public required CancellationToken Cancellation { get; init; }

    /// <summary>Adds a line to the steps of the job (<c>[stage] text</c>), seen in the history.</summary>
    public required Action<string, string> Log { get; init; }
}
