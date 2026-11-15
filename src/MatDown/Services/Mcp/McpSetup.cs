using System.Reflection;
using System.Text.Json;
using MatDown.Data;
using MatDown.Services.Accounts;
using MatDown.Services.Activity;
using MatDown.Services.Api;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MatDown.Services.Mcp;

/// <summary>
/// MatDown as an MCP server at <c>/mcp</c> (streamable HTTP, stateless) for an AI client such as Claude: the tools of <c>Mcp/*Tools.cs</c> read the queue, the history,
/// the library and the indexers, search releases and grab them, add downloads and control the queue. Every request carries an API key of a person (checked by
/// <see cref="ApiAuth"/>); a read-only key sees and calls only the tools that change nothing. Every call of a tool that changes something is written to the activity log.
/// </summary>
public static class McpSetup
{
    public const string Path = "/mcp";

    public static IServiceCollection AddMatDownMcp(this IServiceCollection services)
    {
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "matdown", Version = AppInfo.Version };
                options.ServerInstructions = Instructions;
            })
            .WithHttpTransport(options => options.Stateless = true)
            .WithToolsFromAssembly(typeof(McpSetup).Assembly, ToolJson)
            .WithRequestFilters(filters =>
            {
                // a read-only key does not even see the tools that change something
                filters.AddListToolsFilter(next => async (context, ct) =>
                {
                    var result = await next(context, ct);
                    if (Caller(context.Services) is not { CanWrite: true })
                    {
                        result.Tools = result.Tools.Where(t => McpToolCatalog.IsReadOnly(t.Name)).ToList();
                    }

                    return result;
                });
                filters.AddCallToolFilter(next => async (context, ct) =>
                {
                    var name = context.Params?.Name ?? string.Empty;
                    if (McpToolCatalog.IsReadOnly(name))
                    {
                        return await next(context, ct);
                    }

                    var caller = Caller(context.Services);
                    if (caller is not { CanWrite: true })
                    {
                        return Error($"The key '{caller?.KeyName}' may only read: '{name}' changes something.");
                    }

                    using (ActivityLog.From("mcp"))
                    {
                        var result = await next(context, ct);
                        await AuditAsync(context.Services, caller, name, result);
                        return result;
                    }
                });
            });
        return services;
    }

    public static void MapMatDownMcp(this WebApplication app)
    {
        // anonymous at the cookie level: the key checked by ApiAuth is the guard
        app.MapMcp(Path).AllowAnonymous().DisableAntiforgery();
    }

    private static readonly JsonSerializerOptions ToolJson = CreateToolJson();

    private static JsonSerializerOptions CreateToolJson()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private const string Instructions =
        "MatDown is a downloader with a library: Usenet (NZB), Anna's Archive (books by MD5), the Internet Archive, YouTube and other video sites (yt-dlp) and plain http. " +
        "Start with get_status. To get something: search_releases (all indexers at once, each release with a score and the reasons; refused ones are marked), then " +
        "grab_release with its id (and a category if the automatic one does not fit). add_download takes any source directly: an address, an NZB link, a 32-digit MD5 " +
        "of Anna's Archive, an identifier of archive.org or a video address. list_queue and list_history show what runs and what finished (with where the files went). " +
        "The library keeps wanted items (books, movies …) that are searched by themselves and subscriptions (YouTube channels, playlists) whose new videos are downloaded. " +
        "Deleting a download with delete_files removes its files from the storage and cannot be undone: say what you are about to do first.";

    internal static ApiCaller? Caller(IServiceProvider? services)
        => services?.GetService<IHttpContextAccessor>()?.HttpContext is { } http ? ApiAuth.Caller(http) : null;

    /// <summary>The actor of a tool call (the person of the key).</summary>
    internal static Actor ActorOf(IHttpContextAccessor http)
        => (http.HttpContext is { } ctx ? ApiAuth.Caller(ctx) : null)?.Actor("mcp") ?? throw new McpException("No API key.");

    private static CallToolResult Error(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };

    private static async Task AuditAsync(IServiceProvider? services, ApiCaller caller, string tool, CallToolResult result)
    {
        if (services?.GetService<AppDbContext>() is not { } db)
        {
            return;
        }

        var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        var message = text is null ? null : text.Length > 300 ? text[..300] + "…" : text;
        try
        {
            ActivityLog.Add(db, caller.UserId, "mcp", "MCP · " + tool, (result.IsError == true ? "error: " : string.Empty) + message);
            await db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            services.GetService<ILoggerFactory>()?.CreateLogger("Mcp").LogWarning(ex, "Writing the activity log failed for the tool {Tool}.", tool);
        }
    }
}

/// <summary>Which tools change nothing (<see cref="McpServerToolAttribute.ReadOnly"/>), read once from the tool classes.</summary>
public static class McpToolCatalog
{
    private static readonly Lazy<IReadOnlyDictionary<string, bool>> Tools = new(() =>
        typeof(McpToolCatalog).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .Where(a => a?.Name is not null)
            .ToDictionary(a => a!.Name!, a => a!.ReadOnly, StringComparer.Ordinal));

    public static IReadOnlyDictionary<string, bool> All => Tools.Value;

    /// <summary>An unknown name counts as one that changes something (never wider than it should be).</summary>
    public static bool IsReadOnly(string name) => Tools.Value.TryGetValue(name, out var readOnly) && readOnly;
}
