using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Cryptography;
using System.Security.Claims;

namespace Test;

public sealed class KeyRingRecoveryTests
{
    [Fact]
    public async Task Existing_admin_can_enroll_original_key_ring_without_rotating_it()
    {
        var root = Directory.CreateTempSubdirectory("drift-legacy-keyring-ok-");
        try
        {
            var keys = root.CreateSubdirectory("keys");
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = Path.Combine(root.FullName, "legacy.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            await store.BootstrapWebAdminAsync("admin", Application.Administration.WebAdminPasswords.Hash("test-admin-password"), CancellationToken.None);
            using var original = CreateProvider(keys, "DriftBottle.Admin");
            var ticket = CreateTicketFormat(original).Protect(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "Cookies")), "Cookies"));
            var originalKey = Assert.Single(keys.GetFiles("key-*.xml"));
            await Api.AdminKeyRingProbe.EnsureAsync(store, keys.FullName);
            Assert.Equal(originalKey.Name, Assert.Single(keys.GetFiles("key-*.xml")).Name);
            using var restored = CreateProvider(keys, "DriftBottle.Admin");
            Assert.Equal("admin", CreateTicketFormat(restored).Unprotect(ticket)?.Principal.Identity?.Name);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Existing_admin_without_probe_cannot_bootstrap_an_empty_key_ring()
    {
        var root = Directory.CreateTempSubdirectory("drift-legacy-keyring-");
        try
        {
            var db = Path.Combine(root.FullName, "legacy.db");
            var keys = Path.Combine(root.FullName, "missing-keys");
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = db, Pooling = false }.ToString());
            await store.InitializeAsync();
            await store.BootstrapWebAdminAsync("admin", Application.Administration.WebAdminPasswords.Hash("test-admin-password"), CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Api.AdminKeyRingProbe.EnsureAsync(store, keys));
            Assert.False(Directory.Exists(keys));
            Assert.NotEqual(0, await Api.AdminKeyRingProbe.VerifyAsync(["verify-admin-keyring", db, root.FullName]));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Sqlite_backup_and_copied_keys_verify_as_a_pair()
    {
        var root = Directory.CreateTempSubdirectory("drift-pair-restore-");
        try
        {
            var liveDb = Path.Combine(root.FullName, "live.db");
            var restoredDb = Path.Combine(root.FullName, "restored.db");
            var liveKeys = root.CreateSubdirectory("live-keys").FullName;
            var restoredKeys = root.CreateSubdirectory("restored-keys").FullName;
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = liveDb, Pooling = false }.ToString());
            await store.InitializeAsync();
            await Api.AdminKeyRingProbe.EnsureAsync(store, liveKeys);
            await using (var source = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = liveDb, Pooling = false }.ToString()))
            await using (var target = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = restoredDb, Pooling = false }.ToString()))
            {
                await source.OpenAsync();
                await target.OpenAsync();
                source.BackupDatabase(target);
            }
            foreach (var key in Directory.GetFiles(liveKeys, "*.xml"))
                File.Copy(key, Path.Combine(restoredKeys, Path.GetFileName(key)));
            Assert.Equal(0, await Api.AdminKeyRingProbe.VerifyAsync(["verify-admin-keyring", restoredDb, restoredKeys]));
            Assert.NotEqual(0, await Api.AdminKeyRingProbe.VerifyAsync(["verify-admin-keyring", restoredDb, root.FullName]));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Database_probe_rejects_a_different_key_ring_without_replacing_it()
    {
        var root = Directory.CreateTempSubdirectory("drift-probe-");
        try
        {
            var db = Path.Combine(root.FullName, "test.db");
            var keys = root.CreateSubdirectory("keys").FullName;
            var other = root.CreateSubdirectory("other").FullName;
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = db, Pooling = false };
            var store = new Infrastructure.Sqlite.SqliteStore(connection.ToString());
            await store.InitializeAsync();
            await Api.AdminKeyRingProbe.EnsureAsync(store, keys);
            Assert.Empty(await store.ListAuditAsync(20, CancellationToken.None));
            Assert.Equal(0, await Api.AdminKeyRingProbe.VerifyAsync(["verify-admin-keyring", db, keys]));
            await Assert.ThrowsAnyAsync<Exception>(() => Api.AdminKeyRingProbe.EnsureAsync(store, other));
            Assert.Empty(Directory.GetFiles(other));
            Assert.NotEqual(0, await Api.AdminKeyRingProbe.VerifyAsync(["verify-admin-keyring", db, other]));
            Assert.Equal(0, await Api.AdminKeyRingProbe.VerifyAsync(["verify-admin-keyring", db, keys]));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Restored_key_ring_can_unprotect_admin_payload_but_not_with_another_application_name()
    {
        var root = Directory.CreateTempSubdirectory("drift-keyring-recovery-");
        try
        {
            var live = root.CreateSubdirectory("live");
            var restored = root.CreateSubdirectory("restored");
            using var originalServices = CreateProvider(live, "DriftBottle.Admin");
            var protector = originalServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("recovery-test");
            var protectedValue = protector.Protect("admin-session-fixture");
            var ticket = CreateTicketFormat(originalServices).Protect(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "test-admin")], "Cookies")), "Cookies"));
            var keys = live.GetFiles("*.xml");
            Assert.NotEmpty(keys);
            foreach (var key in keys) key.CopyTo(Path.Combine(restored.FullName, key.Name));

            using var restoredServices = CreateProvider(restored, "DriftBottle.Admin");
            var recovered = restoredServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("recovery-test");
            Assert.Equal("admin-session-fixture", recovered.Unprotect(protectedValue));
            Assert.Equal("test-admin", CreateTicketFormat(restoredServices).Unprotect(ticket)?.Principal.Identity?.Name);
            using var otherServices = CreateProvider(restored, "Other.Application");
            var other = otherServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("recovery-test");
            Assert.Throws<CryptographicException>(() => other.Unprotect(protectedValue));
        }
        finally { root.Delete(recursive: true); }
    }

    private static TicketDataFormat CreateTicketFormat(ServiceProvider provider)
        => new(provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(
            "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", "Cookies", "v2"));

    private static ServiceProvider CreateProvider(DirectoryInfo directory, string applicationName)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName(applicationName).PersistKeysToFileSystem(directory);
        return services.BuildServiceProvider();
    }
}
