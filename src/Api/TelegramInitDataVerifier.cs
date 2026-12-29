using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Api;

// Only the signed user ID may be used for authorization; never trust initDataUnsafe.
public sealed class TelegramInitDataVerifier(string botToken, TimeProvider clock)
{
    public long? Verify(string? initData)
    {
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(initData) || initData.Length > 16384)
            return null;

        try
        {
            var fields = QueryHelpers.ParseQuery(initData);
            if (fields.Count > 32 || fields.Any(p => p.Value.Count != 1 ||
                p.Key.Length == 0 || p.Key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
                p.Value[0] is not string value || value.Contains('\n') || value.Contains('\r')))
                return null;
            if (!fields.TryGetValue("hash", out var hash) || hash[0]?.Length != 64 ||
                !fields.TryGetValue("auth_date", out var date) ||
                !long.TryParse(date[0], NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp))
                return null;

            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (timestamp > now + 30 || timestamp < now - 300) return null;

            var check = string.Join("\n", fields.Where(p => p.Key != "hash")
                .OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value[0]}"));
            var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(botToken));
            var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(check));
            if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(hash[0]!))) return null;

            if (!fields.TryGetValue("user", out var user)) return null;
            using var doc = JsonDocument.Parse(user[0]!);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var ids = doc.RootElement.EnumerateObject().Where(p => p.NameEquals("id")).ToArray();
            return ids.Length == 1 && ids[0].Value.ValueKind == JsonValueKind.Number &&
                ids[0].Value.TryGetInt64(out var id) && id > 0 ? id : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }
}
