namespace PastFix.Api;

/// <summary>
/// The admin API's Microsoft Entra ID settings (<c>Admin:*</c>). With <see cref="TenantId"/> unset, the admin routes
/// are not mapped and <c>/api/admin/*</c> is a 404 (local runs, and tests by default).
/// </summary>
public sealed class AdminOptions
{
    public const string SectionName = "Admin";

    /// <summary>The Entra tenant that issues the tokens (single tenant).</summary>
    public string? TenantId { get; init; }

    /// <summary>The "PastFix API" app registration's client ID: the audience of the access tokens.</summary>
    public string? ApiClientId { get; init; }

    /// <summary>The object ID of the one user who may use the admin API (the token's <c>oid</c>).</summary>
    public string? ObjectId { get; init; }

    /// <summary>
    /// Maps <c>GET /api/admin/stream-test</c> (plan task 16), the scripted long SSE stream for checking App Service's
    /// limits. Off unless set; turn it off again after the test.
    /// </summary>
    public bool StreamTest { get; init; }

    public bool Configured => !string.IsNullOrWhiteSpace(TenantId);

    public string Authority => $"https://login.microsoftonline.com/{TenantId}/v2.0";

    public static AdminOptions From(IConfiguration config)
    {
        var options = config.GetSection(SectionName).Get<AdminOptions>() ?? new AdminOptions();
        if (options.Configured && (string.IsNullOrWhiteSpace(options.ApiClientId) || string.IsNullOrWhiteSpace(options.ObjectId)))
        {
            throw new InvalidOperationException(
                "Admin:TenantId is set, so Admin:ApiClientId and Admin:ObjectId are needed too (or unset all three to turn the admin API off).");
        }

        return options;
    }
}
