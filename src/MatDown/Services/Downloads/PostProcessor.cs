using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Downloads.Unpacking;
using MatDown.Services.Tools;

namespace MatDown.Services.Downloads;

/// <summary>
/// What follows a download in its work folder (like SABnzbd's +R +U +D): par2 verify and repair (which also gives obfuscated files their real names), unpack the
/// archives (rar, 7z, zip; nested archives once more), then delete the archives and par2 files. It runs for every kind of download: a folder without par2 files
/// or archives is left as it is. A missing tool fails the job only when there is something for it to do.
/// </summary>
public static class PostProcessor
{
    /// <summary>Runs the steps of <paramref name="mode"/>; throws <see cref="DownloadException"/> with a sentence when a step fails.</summary>
    public static async Task RunAsync(JobContext context, PostProcessing mode, bool needsRepair)
    {
        if (mode == PostProcessing.None || !Directory.Exists(context.WorkFolder))
        {
            return;
        }

        try
        {
            var repaired = await Par2Repair.RunAsync(context, needsRepair);
            if (mode == PostProcessing.Repair)
            {
                if (repaired)
                {
                    Par2Repair.DeleteBackups(context.WorkFolder);
                }

                return;
            }

            var unpacked = await Unpacker.RunAsync(context);
            Par2Repair.DeleteBackups(context.WorkFolder);
            if (mode == PostProcessing.Delete && unpacked.Count > 0)
            {
                var deleted = Unpacker.DeleteArchives(context.WorkFolder, unpacked) + Par2Repair.DeleteParFiles(context.WorkFolder);
                context.Log("unpack", Text.T("Usenet.Log.Deleted", deleted));
            }
        }
        catch (ToolMissingException ex)
        {
            throw new DownloadException(Text.T("Usenet.Error.ToolMissing", ex.Tool), inner: ex);
        }
        finally
        {
            context.Progress.Detail = null;
            context.Progress.StageShare = null;
        }
    }
}
