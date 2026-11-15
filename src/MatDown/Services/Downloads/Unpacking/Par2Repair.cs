using System.Globalization;
using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Downloads.Usenet;
using MatDown.Services.Tools;

namespace MatDown.Services.Downloads.Unpacking;

/// <summary>
/// Verify and repair with par2cmdline: <c>par2 r</c> on the index of each par2 set in the work folder, with every other file of the folder named as well, so
/// par2 also finds files posted under obfuscated names and gives them their real names. Its progress lines become the stage and the share of the job.
/// </summary>
public static partial class Par2Repair
{
    [GeneratedRegex(@"(\d{1,3}(?:\.\d)?)%")]
    private static partial Regex PercentRegex();

    /// <summary>Runs par2 on every set; answers whether it ran. Without par2 files nothing happens (a log line when the download needed a repair).</summary>
    public static async Task<bool> RunAsync(JobContext context, bool needsRepair)
    {
        var folder = context.WorkFolder;
        var sets = MainFiles(folder);
        if (sets.Count == 0)
        {
            if (needsRepair)
            {
                context.Log("repair", Text.T("Usenet.Log.NoPar2"));
            }

            return false;
        }

        var progress = context.Progress;
        progress.Stage = DownloadStatus.Verifying;
        var others = Directory.EnumerateFiles(folder)
            .Where(f => !f.EndsWith(".par2", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(f).StartsWith(".matdown", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .OfType<string>()
            .ToList();

        foreach (var main in sets)
        {
            var name = Path.GetFileName(main);
            progress.Detail = Text.T("Usenet.Detail.Verifying", name);
            progress.StageShare = 0;
            var arguments = new List<string> { "r", name };
            arguments.AddRange(others);
            var result = await ProcessRunner.RunAsync(ToolPaths.Par2, arguments, line => OnLine(progress, line), folder, context.Cancellation);
            if (!result.Ok)
            {
                throw new DownloadException(Text.T("Usenet.Error.RepairFailed", result.Text(3)));
            }

            var text = string.Join(" ", result.Tail);
            context.Log("repair", text.Contains("Repair complete", StringComparison.OrdinalIgnoreCase)
                ? Text.T("Usenet.Log.Repaired", name)
                : Text.T("Usenet.Log.AllCorrect", name));
        }

        return true;
    }

    /// <summary>The index file of each par2 set: the par2 files that are no recovery volume; a set of volumes only is checked with its smallest volume.</summary>
    public static IReadOnlyList<string> MainFiles(string folder)
    {
        var all = Directory.EnumerateFiles(folder, "*.par2").Order(StringComparer.OrdinalIgnoreCase).ToList();
        var index = all.Where(f => NzbParser.RecoveryBlocks(Path.GetFileName(f)) is null).ToList();
        if (index.Count > 0 || all.Count == 0)
        {
            return index;
        }

        return [all.OrderBy(f => new FileInfo(f).Length).First()];
    }

    /// <summary>par2 keeps a copy of every file it repaired (<c>name.1</c>): those go once the repair worked.</summary>
    public static int DeleteBackups(string folder)
    {
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*.1"))
        {
            if (File.Exists(file[..^2]))
            {
                TryDelete(file, ref count);
            }
        }

        return count;
    }

    /// <summary>Deletes every par2 file of the folder (after a successful unpack).</summary>
    public static int DeleteParFiles(string folder)
    {
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*.par2"))
        {
            TryDelete(file, ref count);
        }

        return count;
    }

    private static void OnLine(JobProgress progress, string line)
    {
        var m = PercentRegex().Match(line);
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
        {
            progress.StageShare = Math.Clamp(percent / 100, 0, 1);
        }

        if (line.StartsWith("Repairing", StringComparison.OrdinalIgnoreCase))
        {
            progress.Detail = Text.T("Usenet.Detail.Repairing");
        }
    }

    internal static void TryDelete(string file, ref int count)
    {
        try
        {
            File.Delete(file);
            count++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the import leaves it in the work folder, which goes afterwards
        }
    }
}
