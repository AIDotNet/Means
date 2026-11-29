namespace Means.Middleware;

/// <summary>
/// Hardening response headers for the browser console. API responses are marked non-cacheable so
/// authenticated payloads are never stored by shared proxies, and framing is denied to stop clickjacking.
/// </summary>
public static class ConsoleSecurityHeadersMiddleware
{
    public static IApplicationBuilder UseConsoleSecurityHeaders(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["X-Frame-Options"] = "DENY";
            headers["Referrer-Policy"] = "no-referrer";

            if (context.Request.Path.StartsWithSegments("/api/console"))
            {
                headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
                headers["Pragma"] = "no-cache";
            }

            await next();
        });
    }
}
