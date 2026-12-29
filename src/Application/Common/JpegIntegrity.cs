using System.Security.Cryptography;

namespace Application.Common;

public static class JpegIntegrity
{
    public static bool Matches(byte[] bytes, string expectedSha256)
    {
        if (bytes.Length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8) return false;
        return MatchesHash(bytes, expectedSha256);
    }

    public static bool MatchesHash(byte[] bytes, string expectedSha256)
    {
        if (expectedSha256.Length != 64) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(expectedSha256));
        }
        catch (FormatException) { return false; }
    }
}
