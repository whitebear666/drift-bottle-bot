using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Application.Administration;

public static class AdminAuditIdentity
{
    public static long FromUsername(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("A username is required.", nameof(username));

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(username));
        var value = BinaryPrimitives.ReadInt64BigEndian(digest.AsSpan(0, sizeof(long))) & long.MaxValue;
        return -Math.Max(1, value);
    }
}
