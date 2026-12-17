using Microsoft.AspNetCore.HttpOverrides;

namespace PastFix.Api;

/// <summary>Forwarded headers, Kestrel limits and CORS: how the API is exposed behind the App Service front end.</summary>
public static class HostingSetup
{
    public const string TrustForwardedHeadersSetting = "Proxy:TrustForwardedHeaders";

    public const int MaxBodyBytes = 16 * 1024;
    public const int MaxHeadersBytes = 16 * 1024;
    public const int MaxRequestLineBytes = 4 * 1024;

    public static void AddHosting(this WebApplicationBuilder builder)
    {
        // The platform's own switch would add a second, untested forwarded-headers setup, so it is turned off.
        builder.Configuration["FORWARDEDHEADERS_ENABLED"] = "false";
        builder.Configuration["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "false";

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaxBodyBytes;
            kestrel.Limits.MaxRequestHeadersTotalSize = MaxHeadersBytes;
            kestrel.Limits.MaxRequestLineSize = MaxRequestLineBytes;
        });

        // Only the rightmost X-Forwarded-For value counts: the front end is the only way in, and what a client
        // writes to the left of it is ignored.
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
        });

        builder.Services.AddSingleton<VisitorKey>();

        var origins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
        if (builder.Environment.IsDevelopment())
        {
            origins = [.. origins, "http://localhost:4200"];
        }

        builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
            policy.WithOrigins(origins)
                .WithHeaders("Content-Type", "Authorization", TurnstileOptions.HeaderName)
                .WithMethods("GET", "POST")
                .WithExposedHeaders("Retry-After")
                .SetPreflightMaxAge(TimeSpan.FromMinutes(10))));
    }

    /// <summary>First in the pipeline: forwarded headers (when trusted), then the security headers.</summary>
    public static void UseHosting(this WebApplication app)
    {
        // The forwarded-headers middleware consumes X-Forwarded-For, so the one admin route that shows it takes a copy of
        // this request's header first. It lives as long as the request.
        app.Use((context, next) =>
        {
            if (context.Request.Path.Equals(AdminEndpoints.RequestInfoPath, StringComparison.OrdinalIgnoreCase))
            {
                context.Items[AdminEndpoints.ForwardedForItem] = context.Request.Headers["X-Forwarded-For"].ToString();
            }

            return next(context);
        });

        if (app.Configuration.GetValue<bool>(TrustForwardedHeadersSetting))
        {
            app.UseForwardedHeaders();
        }

        app.UseMiddleware<SecurityHeaders>();
        app.UseMiddleware<QuotaCounting>();
    }
}
