using MatDown.Data;
using MatDown.Services.Accounts;

namespace MatDown.Services.Api;

/// <summary>
/// The key check of the programs: every request to <c>/api/v1</c>, <c>/sabnzbd/api</c> and <c>/mcp</c> carries an API key (<c>Authorization: Bearer</c>,
/// <c>X-Api-Key</c> or <c>?apikey=</c>); the caller is kept in the request for the endpoints and the tools. Without a valid key the REST API and MCP answer 401, the
/// SABnzbd API its own answer (<c>{"status":false,"error":"API Key Incorrect"}</c>, as programs expect it).
/// </summary>
public static class ApiAuth
{
    private const string Key = "MatDown.ApiCaller";

    /// <summary>The caller of the request (set by <see cref="UseApiKeys"/>); null without a valid key.</summary>
    public static ApiCaller? Caller(HttpContext http) => http.Items.TryGetValue(Key, out var value) ? value as ApiCaller : null;

    public static void UseApiKeys(this WebApplication app)
    {
        app.UseWhen(IsApi, branch => branch.Use(async (http, next) =>
        {
            var db = http.RequestServices.GetRequiredService<AppDbContext>();
            var caller = await ApiKeys.AuthenticateAsync(db, ApiKeys.KeyOf(http), http.RequestAborted);
            if (caller is null)
            {
                if (http.Request.Path.StartsWithSegments("/sabnzbd"))
                {
                    await http.Response.WriteAsJsonAsync(new { status = false, error = "API Key Incorrect" });
                    return;
                }

                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                http.Response.Headers.WWWAuthenticate = "Bearer realm=\"matdown\"";
                await http.Response.WriteAsJsonAsync(new { error = "A valid API key is needed (Authorization: Bearer, X-Api-Key or ?apikey=)." });
                return;
            }

            http.Items[Key] = caller;
            await next();
        }));
    }

    private static bool IsApi(HttpContext http)
        => http.Request.Path.StartsWithSegments("/api/v1") || http.Request.Path.StartsWithSegments("/sabnzbd") || http.Request.Path.StartsWithSegments("/mcp");
}
