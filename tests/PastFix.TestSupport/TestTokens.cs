using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace PastFix.TestSupport;

/// <summary>
/// Access tokens signed by a key made for the test run, so the admin API can be tested without Entra ID or any network:
/// the tests give JwtBearer <see cref="SigningKey"/> instead of the tenant's metadata. The claims are the ones Entra's
/// v2 access tokens carry for the admin API: <c>aud</c>, <c>iss</c>, <c>oid</c> and <c>roles</c>.
/// </summary>
public sealed class TestTokens : IDisposable
{
    public const string TenantId = "11111111-1111-1111-1111-111111111111";
    public const string ApiClientId = "22222222-2222-2222-2222-222222222222";
    public const string AdminObjectId = "33333333-3333-3333-3333-333333333333";
    public const string AdminRole = "PastFix.Admin";

    /// <summary>What Entra puts in <c>iss</c> for this tenant's v2 tokens.</summary>
    public static string Issuer => $"https://login.microsoftonline.com/{TenantId}/v2.0";

    private readonly RSA _rsa = RSA.Create(2048);

    public TestTokens() => SigningKey = new RsaSecurityKey(_rsa) { KeyId = "test-key" };

    /// <summary>The public side is enough to validate; the same key signs.</summary>
    public SecurityKey SigningKey { get; }

    /// <summary>A token for the admin: the role and the admin's object ID, for the API's audience.</summary>
    public string Admin() => Issue();

    /// <summary>A token with the given claims; every default is the admin's, so a test changes one thing.</summary>
    public string Issue(
        string audience = ApiClientId, string objectId = AdminObjectId, string[]? roles = null, string issuer = "",
        DateTime? expires = null, SecurityKey? key = null)
    {
        var now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer.Length == 0 ? Issuer : issuer,
            Audience = audience,
            NotBefore = now.AddMinutes(-1),
            Expires = expires ?? now.AddHours(1),
            Claims = new Dictionary<string, object>
            {
                ["oid"] = objectId,
                ["roles"] = roles ?? [AdminRole],
                ["name"] = "Test Admin",
            },
            SigningCredentials = new SigningCredentials(key ?? SigningKey, SecurityAlgorithms.RsaSha256),
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public void Dispose() => _rsa.Dispose();
}
