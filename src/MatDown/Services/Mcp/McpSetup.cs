namespace MatDown.Services.Mcp;

/// <summary>MatDown as an MCP server at <c>/mcp</c>. PLACEHOLDER: the server follows.</summary>
public static class McpSetup
{
    public static IServiceCollection AddMatDownMcp(this IServiceCollection services) => services;

    public static void MapMatDownMcp(this WebApplication app)
    {
    }
}
