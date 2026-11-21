using SuperSimpleReceipts.Api.Services;

namespace SuperSimpleReceipts.Api.Middleware;

/// <summary>
/// Requires a verified Cursor Apps identity for /api/* when running on the published host.
/// Local/dev (no CURSOR_APP_ID / VERCEL) allows a simulated viewer.
/// </summary>
public sealed class CursorIdentityMiddleware
{
    private readonly RequestDelegate _next;

    public CursorIdentityMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, CursorIdentityService identity)
    {
        var path = context.Request.Path.Value ?? "";
        if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Health under /api is unused; /healthz is outside /api.
        var result = await identity.GetIdentityAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
        if (!result.Verified)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new
            {
                error = "unauthorized",
                reason = result.Reason ?? "missing_header",
            }).ConfigureAwait(false);
            return;
        }

        context.Items["CursorIdentity"] = result;
        context.Response.Headers.CacheControl = "private, no-store";
        await _next(context).ConfigureAwait(false);
    }
}
