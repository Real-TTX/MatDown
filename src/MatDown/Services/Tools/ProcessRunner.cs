using System.Diagnostics;
using System.Text;
using MatDown.Services.Downloads;

namespace MatDown.Services.Tools;

/// <summary>Where the external tools are: on the PATH of the image, yt-dlp preferably the newer copy fetched at run time into <c>/data/tools</c>.</summary>
public static class ToolPaths
{
    public const string Par2 = "par2";
    public const string Unrar = "unrar";
    /// <summary>7-Zip as the upstream build names it (7-Zip 21 and newer).</summary>
    public const string SevenZipModern = "7zz";

    /// <summary>7-Zip as the packages of Debian and Ubuntu name it.</summary>
    public const string SevenZipClassic = "7z";

    /// <summary>The 7-Zip of this machine: <c>7zz</c> when it is on the PATH, else <c>7z</c>.</summary>
    public static string SevenZip => SevenZipOnPath.Value;

    private static readonly Lazy<string> SevenZipOnPath = new(() => OnPath(SevenZipModern) ? SevenZipModern : SevenZipClassic);

    /// <summary>Is a tool on the PATH (with .exe on Windows)?</summary>
    public static bool OnPath(string tool)
        => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, tool)) || (OperatingSystem.IsWindows() && File.Exists(Path.Combine(dir, tool + ".exe"))));
    public const string Ffmpeg = "ffmpeg";

    /// <summary>The yt-dlp to run: <c>/data/tools/yt-dlp</c> when it was updated there, else the one of the image.</summary>
    public static string YtDlp(DownloadFolders folders)
    {
        var own = Path.Combine(folders.Tools, OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp");
        return File.Exists(own) ? own : "yt-dlp";
    }
}

/// <summary>The end of a process: its exit code and the last lines it wrote (stdout and stderr, at most 200).</summary>
public sealed record ProcessResult(int ExitCode, IReadOnlyList<string> Tail)
{
    public bool Ok => ExitCode == 0;

    /// <summary>The last lines as one text (for an error message).</summary>
    public string Text(int lines = 5) => string.Join(" ", Tail.TakeLast(lines)).Trim();
}

/// <summary>
/// Runs an external tool (yt-dlp, par2, unrar, 7zz) without a shell: the arguments are passed one by one (never joined into a command line), every line of its
/// output goes to a callback (progress), a cancellation kills the whole process tree. A tool that is not installed throws <see cref="ToolMissingException"/>.
/// </summary>
public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments, Action<string>? onLine = null, string? workingDirectory = null,
        CancellationToken ct = default, IReadOnlyDictionary<string, string>? environment = null, string? standardInput = null)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        if (workingDirectory is not null)
        {
            info.WorkingDirectory = workingDirectory;
        }

        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            info.Environment[key] = value;
        }

        var tail = new Queue<string>();
        var gate = new object();
        void Line(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (gate)
            {
                tail.Enqueue(line);
                while (tail.Count > 200)
                {
                    tail.Dequeue();
                }
            }

            onLine?.Invoke(line);
        }

        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => Line(e.Data);
        process.ErrorDataReceived += (_, e) => Line(e.Data);
        try
        {
            if (!process.Start())
            {
                throw new ToolMissingException(fileName);
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ToolMissingException(fileName, ex);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (standardInput is not null)
        {
            await process.StandardInput.WriteAsync(standardInput);
            process.StandardInput.Close();
        }

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // already gone
            }

            throw;
        }

        // the last lines of the output arrive after the exit
        process.WaitForExit();
        lock (gate)
        {
            return new ProcessResult(process.ExitCode, tail.ToList());
        }
    }
}

/// <summary>A tool is not installed (outside the image, e.g. a development machine).</summary>
public sealed class ToolMissingException(string tool, Exception? inner = null) : Exception($"The tool '{tool}' is not installed.", inner)
{
    public string Tool { get; } = tool;
}
