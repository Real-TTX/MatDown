using System.Net;
using MatDown.Services.Downloads;

namespace MatDown.Services.Indexers;

public static class IndexerRegistration
{
    /// <summary>The search sources (one per kind of indexer), the context of the search and the http client of the indexers (30 s, redirects followed).</summary>
    public static IServiceCollection AddIndexers(this IServiceCollection services)
    {
        services.AddHttpClient("indexers", c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
                c.DefaultRequestHeaders.UserAgent.ParseAdd(DownloaderRegistration.UserAgent);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                ConnectTimeout = TimeSpan.FromSeconds(15),
            });

        services.AddSingleton<ISearchSource, NewznabSource>();
        services.AddSingleton<ISearchSource, AnnasArchiveSource>();
        services.AddSingleton<ISearchSource, InternetArchiveSource>();
        services.AddSingleton<ISearchSource, YouTubeSource>();
        services.AddSingleton<SearchContext>();
        return services;
    }
}
