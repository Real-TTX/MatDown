using System.Net;
using MatDown.Services.Downloads.Usenet;

namespace MatDown.Services.Downloads;

public static class DownloaderRegistration
{
    /// <summary>The User-Agent of every request MatDown makes (no address or name of the installation in it).</summary>
    public const string UserAgent = "MatDown/1.0 (+https://github.com/Real-TTX/MatDown)";

    /// <summary>One downloader per kind and the http client of the downloads (redirects followed, decompression, long timeout: a stream may run for hours).</summary>
    public static IServiceCollection AddDownloaders(this IServiceCollection services)
    {
        services.AddHttpClient("downloads", c =>
            {
                c.Timeout = Timeout.InfiniteTimeSpan;
                c.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                ConnectTimeout = TimeSpan.FromSeconds(30),
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            });

        services.AddSingleton<IDownloader, UsenetDownloader>();
        return services;
    }
}
