using Infrastructure.Sqlite;
using System.Security.Claims;

namespace Api;

internal static class WebAdminSession
{
    internal static async Task<bool> IsCurrentAsync(SqliteStore store, ClaimsPrincipal principal, CancellationToken ct)
    {
        var username = principal.Identity?.Name;
        var stamp = principal.FindFirstValue("credential_version");
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(stamp)) return false;
        var account = await store.FindWebAdminAsync(username, ct);
        return account is { Enabled: true } && account.Username == username && account.SecurityStamp == stamp;
    }
}
