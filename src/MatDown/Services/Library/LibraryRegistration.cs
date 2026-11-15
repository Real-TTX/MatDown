namespace MatDown.Services.Library;

public static class LibraryRegistration
{
    /// <summary>The background work of the library: the automatic search of wanted items and the check of the subscriptions; the lookup of books (Open Library).</summary>
    public static IServiceCollection AddLibrary(this IServiceCollection services)
    {
        services.AddSingleton<AutomaticSearch>();
        services.AddHostedService(sp => sp.GetRequiredService<AutomaticSearch>());
        services.AddSingleton<SubscriptionMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<SubscriptionMonitor>());
        return services;
    }
}
