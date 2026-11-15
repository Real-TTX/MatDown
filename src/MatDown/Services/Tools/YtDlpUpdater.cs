using System.Runtime.InteropServices;
using MatDown.Services.Downloads;

namespace MatDown.Services.Tools;

/// <summary>
/// Keeps yt-dlp current without a new image: the newest standalone build of the release (no Python needed) is fetched into <c>/data/tools</c>, where
/// <see cref="ToolPaths.YtDlp"/> finds it before the copy of the image. Sites change often; an old yt-dlp is the most common reason a video does not download.
/// </summary>
public static class YtDlpUpdater
{
    private const string Release = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";

    /// <summary>The file of the release for this machine: Linux x64 or arm64, or Windows (a development machine).</summary>
    public static string AssetName()
    {
        if (OperatingSystem.IsWindows())
        {
            return "yt-dlp.exe";
        }

        return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "yt-dlp_linux_aarch64" : "yt-dlp_linux";
    }

    /// <summary>The version of the yt-dlp in use (e.g. <c>2026.10.02</c>); null when it is not installed or does not answer.</summary>
    public static async Task<string?> VersionAsync(DownloadFolders folders, CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var result = await ProcessRunner.RunAsync(ToolPaths.YtDlp(folders), ["--version"], ct: timeout.Token);
            return result.Ok ? result.Tail.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() : null;
        }
        catch (ToolMissingException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Fetches the newest yt-dlp into the tools folder (a temporary file first, renamed when complete, executable on Unix). Answers the version it reports, or
    /// throws <see cref="HttpRequestException"/> / <see cref="IOException"/> when the download fails.
    /// </summary>
    public static async Task<string?> UpdateAsync(HttpClient http, DownloadFolders folders, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folders.Tools);
        var target = Path.Combine(folders.Tools, OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp");
        var temp = target + ".download";
        try
        {
            using (var response = await http.GetAsync(Release + AssetName(), HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                await input.CopyToAsync(output, ct);
            }

            if (new FileInfo(temp).Length < 1024 * 1024)
            {
                throw new IOException("The file that came is too small for yt-dlp.");
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        return await VersionAsync(folders, ct);
    }
}
