using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace PastFix.Api;

/// <summary>
/// Who a visitor is, for rate limits: the caller's address (an IPv6 one masked to its /64) put through HMAC-SHA256 with
/// a 32-byte key made when the process starts. The key lives in memory only, so the result changes on restart, and
/// neither it nor the address is ever stored or logged.
/// </summary>
public sealed class VisitorKey
{
    private readonly byte[] _secret;

    public VisitorKey() : this(RandomNumberGenerator.GetBytes(32))
    {
    }

    internal VisitorKey(byte[] secret) => _secret = secret;

    /// <summary>The key for the request's caller (after forwarded headers, when they are trusted).</summary>
    public string For(HttpContext context) => From(context.Connection.RemoteIpAddress);

    /// <summary>The key for an address; no address (an in-memory test server) gets one shared key.</summary>
    public string From(IPAddress? address)
    {
        var bytes = address is null ? [] : Normalize(address);
        return Convert.ToBase64String(HMACSHA256.HashData(_secret, bytes)[..16]);
    }

    // An IPv4 address as is (also when it arrives IPv4-mapped); an IPv6 address with its last 64 bits cleared.
    private static byte[] Normalize(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        if (bytes.Length == 16)
        {
            Array.Clear(bytes, 8, 8);
        }

        return bytes;
    }
}
