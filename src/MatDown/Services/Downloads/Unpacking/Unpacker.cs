using System.Globalization;
using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Tools;

namespace MatDown.Services.Downloads.Unpacking;

/// <summary>
/// Unpacks the archives of a work folder: rar (also RAR5 and old <c>.r00</c> sets) with unrar, 7z and zip with 7-Zip (<c>7zz</c>). Only the first volume of a set
/// is opened. Archives that come out of an archive are unpacked once more. A password comes from the NZB or the person; without one, the tools are told so
/// (never a prompt that waits). The password is passed as one argument, never through a shell.
/// </summary>
public static partial class Unpacker
{
    [GeneratedRegex(@"\.part0*(\d+)\.rar$", RegexOptions.IgnoreCase)]
    private static partial Regex PartRarRegex();

    [GeneratedRegex(@"\.7z\.0*1$", RegexOptions.IgnoreCase)]
    private static partial Regex FirstSplit7zRegex();

    [GeneratedRegex(@"(\d{1,3})%")]
    private static partial Regex PercentRegex();

    /// <summary>Words of unrar and 7-Zip that mean the archive is encrypted or the password is wrong.</summary>
    private static readonly string[] PasswordWords = ["password", "encrypted"];

    /// <summary>Unpacks every archive (two rounds for nested ones); answers the first volumes that were unpacked.</summary>
    public static async Task<IReadOnlyList<string>> RunAsync(JobContext context)
    {
        var done = new List<string>();
        for (var round = 0; round < 2; round++)
        {
            var archives = FirstVolumes(context.WorkFolder, recursive: round > 0).Where(a => !done.Contains(a, StringComparer.Ordinal)).ToList();
            if (archives.Count == 0)
            {
                break;
            }

            context.Progress.Stage = DownloadStatus.Extracting;
            for (var i = 0; i < archives.Count; i++)
            {
                await UnpackAsync(context, archives[i], i + 1, archives.Count);
                done.Add(archives[i]);
            }
        }

        return done;
    }

    /// <summary>The first volumes of the archives in a folder: <c>x.part01.rar</c>, <c>x.rar</c>, <c>x.7z</c>, <c>x.7z.001</c>, <c>x.zip</c>.</summary>
    public static IReadOnlyList<string> FirstVolumes(string folder, bool recursive = false)
        => Directory.EnumerateFiles(folder, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .Where(f => IsFirstVolume(Path.GetFileName(f)))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static bool IsFirstVolume(string name)
    {
        var part = PartRarRegex().Match(name);
        if (part.Success)
        {
            return int.TryParse(part.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n == 1;
        }

        return name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
               || FirstSplit7zRegex().IsMatch(name);
    }

    private static async Task UnpackAsync(JobContext context, string archive, int number, int count)
    {
        var name = Path.GetFileName(archive);
        var target = Path.GetDirectoryName(archive)!;
        var progress = context.Progress;
        progress.Detail = Text.T("Usenet.Detail.Unpacking", name, number, count);
        progress.StageShare = 0;

        var isRar = name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase);
        var tool = isRar ? ToolPaths.Unrar : ToolPaths.SevenZip;
        var arguments = isRar
            ? new List<string> { "x", "-o+", "-y", context.Password is { Length: > 0 } pw ? "-p" + pw : "-p-", name, target + Path.DirectorySeparatorChar }
            : ["x", "-y", "-aoa", "-bsp1", "-p" + (context.Password ?? string.Empty), "-o" + target, name];

        var result = await ProcessRunner.RunAsync(tool, arguments, line => OnLine(progress, line), target, context.Cancellation);

        // 7-Zip answers 1 for a warning (the files are there)
        var ok = result.ExitCode == 0 || (!isRar && result.ExitCode == 1);
        var text = string.Join(" ", result.Tail);
        if (!ok || (isRar && text.Contains("password is incorrect", StringComparison.OrdinalIgnoreCase)))
        {
            if (PasswordWords.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)))
            {
                throw new DownloadException(string.IsNullOrEmpty(context.Password)
                    ? Text.T("Usenet.Error.PasswordNeeded", name)
                    : Text.T("Usenet.Error.PasswordWrong", name));
            }

            throw new DownloadException(Text.T("Usenet.Error.UnpackFailed", name, result.Text(3)));
        }

        context.Log("unpack", Text.T("Usenet.Log.Unpacked", name));
    }

    /// <summary>Deletes the volumes of the archives that were unpacked; answers how many files went.</summary>
    public static int DeleteArchives(string folder, IReadOnlyList<string> firstVolumes)
    {
        var count = 0;
        foreach (var first in firstVolumes)
        {
            var dir = Path.GetDirectoryName(first) ?? folder;
            var name = Path.GetFileName(first);
            var pattern = VolumePattern(name);
            if (pattern is null || !Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(dir).Where(f => pattern.IsMatch(Path.GetFileName(f))).ToList())
            {
                Par2Repair.TryDelete(file, ref count);
            }
        }

        return count;
    }

    /// <summary>The names of every volume of the set of a first volume.</summary>
    private static Regex? VolumePattern(string firstVolume)
    {
        Regex Make(string stem, string suffix) => new("^" + Regex.Escape(stem) + suffix + "$", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));

        var part = PartRarRegex().Match(firstVolume);
        if (part.Success)
        {
            return Make(firstVolume[..part.Index], @"\.part\d+\.rar");
        }

        if (firstVolume.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
        {
            return Make(firstVolume[..^4], @"\.(rar|[r-z]\d{2})");
        }

        var split = FirstSplit7zRegex().Match(firstVolume);
        if (split.Success)
        {
            return Make(firstVolume[..split.Index], @"\.7z(\.\d+)?");
        }

        if (firstVolume.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
        {
            return Make(firstVolume[..^3], @"\.7z(\.\d+)?");
        }

        return firstVolume.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? Make(firstVolume[..^4], @"\.(zip|z\d{2})") : null;
    }

    private static void OnLine(JobProgress progress, string line)
    {
        var m = PercentRegex().Match(line);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent))
        {
            progress.StageShare = Math.Clamp(percent / 100.0, 0, 1);
        }
    }
}
