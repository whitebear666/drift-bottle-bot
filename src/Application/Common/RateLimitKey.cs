using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Application.Common;

public static class RateLimitKey
{
    public static long AdminLoginAccount(string? canonicalUsername)
        => From(canonicalUsername is null ? "admin-login-unknown" : "admin-login-user:" + canonicalUsername.ToUpperInvariant());

    public static long From(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A rate-limit key value is required.", nameof(value));

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var key = BinaryPrimitives.ReadInt64BigEndian(digest.AsSpan(0, sizeof(long))) & long.MaxValue;
        return Math.Max(1, key);
    }
}
