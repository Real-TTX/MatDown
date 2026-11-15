using MatDown.Data;

namespace MatDown.Services.Downloads.Http;

/// <summary>A plain address (http, https): one file, resumable, through the speed limit (<see cref="HttpFetcher"/>).</summary>
public sealed class HttpDownloader(IHttpClientFactory clients) : IDownloader
{
    public DownloadKind Kind => DownloadKind.Http;

    public async Task<DownloadResult> RunAsync(JobContext context)
    {
        var http = clients.CreateClient("downloads");
        context.Progress.Detail = new Uri(context.Source).Host;

        // a resumed job finds its .part again: the name it had is the only .part in the folder
        var part = Directory.EnumerateFiles(context.WorkFolder, "*.part").FirstOrDefault();
        var name = part is null ? null : Path.GetFileNameWithoutExtension(part);
        var file = await HttpFetcher.FetchAsync(http, context.Source, context.WorkFolder, name, context.Name, context);
        context.Log("download", $"{Path.GetFileName(file.Path)} ({Ui.Bytes(file.Size)})");
        return new DownloadResult(
            Name: context.Name.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(file.Path) : null,
            Metadata: new Dictionary<string, string> { ["Format"] = Path.GetExtension(file.Path).TrimStart('.').ToLowerInvariant() });
    }
}
