using MatDown.Data;

namespace MatDown.Services.Downloads.Usenet;

/// <summary>Downloads the articles of an NZB from the news servers. PLACEHOLDER: replaced by the real engine.</summary>
public sealed class UsenetDownloader : IDownloader
{
    public DownloadKind Kind => DownloadKind.Usenet;

    public Task<DownloadResult> RunAsync(JobContext context) => throw new DownloadException("The Usenet downloader is not built yet.");
}

/// <summary>An NZB file: its files with their segments (articles) and the meta values of its head (password, title, category).</summary>
public sealed record NzbDocument(IReadOnlyList<NzbFile> Files, IReadOnlyDictionary<string, string> Meta)
{
    public long TotalBytes => Files.Sum(f => f.Bytes);
}

public sealed record NzbFile(string Subject, string FileName, string? Poster, DateTime? Date, IReadOnlyList<string> Groups, IReadOnlyList<NzbSegment> Segments)
{
    public long Bytes => Segments.Sum(s => s.Bytes);

    /// <summary>A par2 file (an index or recovery volumes).</summary>
    public bool IsPar2 => FileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase);
}

public sealed record NzbSegment(int Number, long Bytes, string MessageId);

/// <summary>Reads NZB files. PLACEHOLDER: replaced by the real parser.</summary>
public static class NzbParser
{
    /// <summary>Reads an NZB; throws <see cref="FormatException"/> with a sentence when it is none.</summary>
    public static NzbDocument Parse(Stream stream) => throw new FormatException("The NZB parser is not built yet.");
}

/// <summary>Checks a news server (connect, TLS, sign-in). PLACEHOLDER: replaced by the real test.</summary>
public static class UsenetServerTester
{
    public static Task<(bool Ok, string Message)> TestAsync(UsenetServer server, string? password, CancellationToken ct = default)
        => Task.FromResult((false, "Not implemented yet."));
}
