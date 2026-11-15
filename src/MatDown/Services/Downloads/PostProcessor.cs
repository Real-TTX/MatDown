using MatDown.Data;

namespace MatDown.Services.Downloads;

/// <summary>
/// What follows a download in its work folder (like SABnzbd): par2 verify and repair, unpack the archives (rar, 7z, zip), delete the archives and par2 files.
/// PLACEHOLDER: replaced by the real post-processing.
/// </summary>
public static class PostProcessor
{
    /// <summary>Runs the steps of <paramref name="mode"/>; throws <see cref="DownloadException"/> with a sentence when a step fails.</summary>
    public static Task RunAsync(JobContext context, PostProcessing mode, bool needsRepair) => Task.CompletedTask;
}
