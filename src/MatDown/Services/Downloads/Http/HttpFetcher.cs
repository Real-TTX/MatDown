using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using MatDown.Localization;

namespace MatDown.Services.Downloads.Http;

/// <summary>What a fetch wrote: the file, its size, and the type the server named.</summary>
public sealed record FetchedFile(string Path, long Size, string? ContentType);

/// <summary>
/// Downloads one address into a folder: streamed in blocks of 128 KB through the speed limit, into <c>name.part</c> first and renamed when complete, resumed with a
/// range request when a <c>.part</c> is there (a paused job, a broken connection), tried again after network errors and answers 5xx/429 (waiting longer each time).
/// The file name comes from <c>Content-Disposition</c>, else from the address, else <paramref name="fallbackName"/>.
/// </summary>
public static class HttpFetcher
{
    private const int BlockSize = 128 * 1024;

    public static async Task<FetchedFile> FetchAsync(HttpClient http, string url, string folder, string? fileName, string fallbackName, JobContext context,
        bool countTotal = true, IReadOnlyDictionary<string, string>? headers = null)
    {
        var ct = context.Cancellation;
        var retries = Math.Clamp(context.Settings.Retries, 0, 10);
        string? name = fileName is null ? null : FileNames.Clean(fileName);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await FetchOnceAsync(http, url, folder, name, fallbackName, context, countTotal, headers, ct);
            }
            catch (RetryableException ex) when (attempt < retries)
            {
                context.Log("download", Text.T("Downloads.Log.RetryIn", ex.Message, attempt + 1, retries));
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, attempt))), ct);
            }
            catch (RetryableException ex)
            {
                throw new DownloadException(ex.Message, retry: true, ex);
            }
        }
    }

    private static async Task<FetchedFile> FetchOnceAsync(HttpClient http, string url, string folder, string? name, string fallbackName, JobContext context, bool countTotal,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        // a name known before the request (a file of an item): a .part of it may be resumed
        var known = name is not null ? Path.Combine(folder, name) : null;
        if (known is not null && File.Exists(known))
        {
            var size = new FileInfo(known).Length;
            return new FetchedFile(known, size, null);
        }

        var partial = known is not null ? known + ".part" : null;
        long offset = partial is not null && File.Exists(partial) ? new FileInfo(partial).Length : 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (key, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(key, value);
        }

        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new RetryableException(Text.T("Downloads.Error.Network", ex.Message), ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new RetryableException(Text.T("Downloads.Error.Timeout"), ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && partial is not null)
            {
                // the .part is complete already (or larger than the file): start again
                File.Delete(partial);
                throw new RetryableException(Text.T("Downloads.Error.Status", 416));
            }

            if ((int)response.StatusCode is 429 or >= 500)
            {
                throw new RetryableException(Text.T("Downloads.Error.Status", (int)response.StatusCode));
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new DownloadException(Text.T("Downloads.Error.Status", (int)response.StatusCode));
            }

            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is "text/html" && known is null && fallbackName.Length > 0 && !url.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                // a page instead of a file: a sign-in, a captcha, a waiting room
                throw new DownloadException(Text.T("Downloads.Error.Html"));
            }

            name ??= NameOf(response, url, fallbackName);
            var target = known ?? Path.Combine(folder, name);
            partial ??= target + ".part";
            var resumed = offset > 0 && response.StatusCode == HttpStatusCode.PartialContent;
            if (!resumed)
            {
                offset = 0;
            }

            var length = response.Content.Headers.ContentLength;
            var total = length is { } l ? l + offset : 0;
            if (countTotal && total > 0)
            {
                context.Progress.SetTotal(Math.Max(context.Progress.Total, total));
            }

            if (resumed && offset > 0)
            {
                context.Log("download", Text.T("Downloads.Log.Resumed", Ui.Bytes(offset)));
            }

            var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
            try
            {
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(partial, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, BlockSize, FileOptions.Asynchronous);
                while (true)
                {
                    int read;
                    try
                    {
                        read = await input.ReadAsync(buffer.AsMemory(0, BlockSize), ct);
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException && !ct.IsCancellationRequested)
                    {
                        throw new RetryableException(Text.T("Downloads.Error.Network", ex.Message), ex);
                    }

                    if (read == 0)
                    {
                        break;
                    }

                    await context.Limiter.WaitAsync(read, ct);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    context.Progress.Add(read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            var size = new FileInfo(partial).Length;
            if (length is { } expected && size < expected + offset)
            {
                throw new RetryableException(Text.T("Downloads.Error.Short", Ui.Bytes(size), Ui.Bytes(expected + offset)));
            }

            File.Move(partial, target, overwrite: true);
            return new FetchedFile(target, size, type);
        }
    }

    /// <summary>The file name of an answer: Content-Disposition (filename* first), else the last part of the address, else the fallback; always cleaned.</summary>
    public static string NameOf(HttpResponseMessage response, string url, string fallback)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        var candidate = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(candidate) && Uri.TryCreate(response.RequestMessage?.RequestUri?.ToString() ?? url, UriKind.Absolute, out var uri))
        {
            candidate = Uri.UnescapeDataString(uri.Segments.LastOrDefault()?.Trim('/') ?? string.Empty);
        }

        var clean = FileNames.Clean(candidate);
        if (string.IsNullOrEmpty(clean))
        {
            clean = FileNames.Clean(fallback) ?? "download";
        }

        // a name without an extension gets one from the type, so the library knows what it is
        if (!Path.HasExtension(clean) && response.Content.Headers.ContentType?.MediaType is { } type && ExtensionOf(type) is { } ext)
        {
            clean += ext;
        }

        return clean;
    }

    private static string? ExtensionOf(string type) => type switch
    {
        "application/epub+zip" => ".epub",
        "application/pdf" => ".pdf",
        "application/zip" => ".zip",
        "application/x-mobipocket-ebook" => ".mobi",
        "application/vnd.amazon.ebook" => ".azw3",
        "image/vnd.djvu" => ".djvu",
        "application/x-cbr" or "application/vnd.comicbook-rar" => ".cbr",
        "application/x-cbz" or "application/vnd.comicbook+zip" => ".cbz",
        "audio/mpeg" => ".mp3",
        "audio/flac" => ".flac",
        "video/mp4" => ".mp4",
        "video/x-matroska" => ".mkv",
        "application/x-nzb" => ".nzb",
        _ => null,
    };

    /// <summary>A failure a later try may fix (network, timeout, 5xx, 429, a short file).</summary>
    private sealed class RetryableException(string message, Exception? inner = null) : Exception(message, inner);
}
