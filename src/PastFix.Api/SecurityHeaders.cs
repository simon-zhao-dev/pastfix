namespace PastFix.Api;

/// <summary>Headers on every API response: it serves JSON and event streams, never pages.</summary>
public sealed class SecurityHeaders(RequestDelegate next, IHostEnvironment environment)
{
    public Task InvokeAsync(HttpContext context)
    {
        var development = environment.IsDevelopment();
        var admin = context.Request.Path.StartsWithSegments("/api/admin");
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
            if (!development)
            {
                headers.StrictTransportSecurity = "max-age=31536000";
            }

            if (admin)
            {
                headers.CacheControl = "no-store";
            }

            return Task.CompletedTask;
        });
        return next(context);
    }
}
