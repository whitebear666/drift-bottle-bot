using System.Security.Cryptography;

namespace Application.Administration;

public sealed record WebAdminAccount(string Username, string PasswordHash, bool Enabled, string SecurityStamp);

public static class WebAdminPasswords
{
    public static bool ValidUsername(string name)
        => name.Length is >= 3 and <= 48 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public static string Hash(string password)
    {
        if (password.Length is < 16 or > 256) throw new ArgumentException("密码长度须为 16 至 256 字符。");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256$600000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool TryParse(string encoded, out int iterations, out byte[] salt, out byte[] expected)
    {
        iterations = 0; salt = []; expected = [];
        if (encoded.Length > 1024) return false;
        try
        {
            var parts = encoded.Split('$');
            if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" ||
                !int.TryParse(parts[1], out iterations) || iterations is < 200_000 or > 2_000_000) return false;
            salt = Convert.FromBase64String(parts[2]); expected = Convert.FromBase64String(parts[3]);
            return salt.Length is >= 16 and <= 64 && expected.Length == 32;
        }
        catch (FormatException) { return false; }
    }

    public static bool Verify(string password, string encoded)
        => password.Length <= 256 && TryParse(encoded, out var iterations, out var salt, out var expected) &&
           CryptographicOperations.FixedTimeEquals(
               Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32), expected);
}
