using Api;
using Application.Administration;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using System.Security.Claims;

namespace Test;

public sealed class WebAdminSessionTests
{
    [Fact]
    public async Task Preview_session_is_invalid_after_reset_or_disable()
    {
        var directory = Directory.CreateTempSubdirectory("drift-session-recheck-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var hash = WebAdminPasswords.Hash("test-admin-password");
            await store.BootstrapWebAdminAsync("admin", hash, ct);
            var admin = (await store.FindWebAdminAsync("admin", ct))!;
            Assert.True(await store.ChangeWebAdminAsync("admin", admin.SecurityStamp, "second", "create", hash, ct));
            static ClaimsPrincipal Principal(string name, string stamp) => new(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, name), new Claim("credential_version", stamp)], "Cookies"));
            var original = Principal("admin", admin.SecurityStamp);
            Assert.True(await WebAdminSession.IsCurrentAsync(store, original, ct));
            Assert.False(await WebAdminSession.IsCurrentAsync(store, Principal("missing", admin.SecurityStamp), ct));
            Assert.True(await store.ChangeWebAdminAsync("admin", admin.SecurityStamp, "admin", "reset", hash, ct));
            Assert.False(await WebAdminSession.IsCurrentAsync(store, original, ct));
            var reset = (await store.FindWebAdminAsync("admin", ct))!;
            var refreshed = Principal("admin", reset.SecurityStamp);
            Assert.True(await WebAdminSession.IsCurrentAsync(store, refreshed, ct));
            var second = (await store.FindWebAdminAsync("second", ct))!;
            Assert.True(await store.ChangeWebAdminAsync("second", second.SecurityStamp, "admin", "disable", null, ct));
            Assert.False(await WebAdminSession.IsCurrentAsync(store, refreshed, ct));
        }
        finally { directory.Delete(recursive: true); }
    }
}
