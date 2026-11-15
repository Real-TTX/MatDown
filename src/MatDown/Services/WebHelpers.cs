using Microsoft.AspNetCore.Antiforgery;

namespace MatDown.Services;

/// <summary>Small pieces the endpoints of the scripts share: the antiforgery check of a change and which file types may be shown inline.</summary>
public static class WebHelpers
{
    /// <summary>A change (every method but GET and HEAD) needs the antiforgery header <c>RequestVerificationToken</c>; without it the answer is 400.</summary>
    public static async ValueTask<object?> Antiforgery(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            try
            {
                await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.BadRequest();
            }
        }

        return await next(context);
    }

    /// <summary>Types a browser may show inline because they cannot run script (never HTML or SVG).</summary>
    public static bool IsSafeInline(string mime)
        => mime is "application/pdf" or "text/plain" or "text/csv" or "text/markdown" or "application/json"
           || (mime.StartsWith("image/", StringComparison.Ordinal) && mime != "image/svg+xml")
           || mime.StartsWith("video/", StringComparison.Ordinal) || mime.StartsWith("audio/", StringComparison.Ordinal);

    /// <summary>Uploads into a storage may be as large as the storage takes (checked while the bytes arrive).</summary>
    public static RouteHandlerBuilder DisableRequestSizeLimitFor(this RouteHandlerBuilder builder)
        => builder.WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute())
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestFormLimitsAttribute { MultipartBodyLengthLimit = long.MaxValue, ValueLengthLimit = int.MaxValue });
}
