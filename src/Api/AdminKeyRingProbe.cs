using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Api;

public static class AdminKeyRingProbe
{
    private const string Purpose = "DriftBottle.Admin.BackupProbe.v1";
    private const string Expected = "drift-bottle-admin-keyring-v1";

    private static ServiceProvider Provider(string path, bool readOnly)
    {
        var services = new ServiceCollection();
        var builder = services.AddDataProtection().SetApplicationName("DriftBottle.Admin")
            .PersistKeysToFileSystem(new DirectoryInfo(path));
        if (readOnly) builder.DisableAutomaticKeyGeneration();
        return services.BuildServiceProvider();
    }

    public static async Task EnsureAsync(Infrastructure.Sqlite.SqliteStore store, string keyPath)
    {
        // The store serializes creation and never overwrites the original probe after key loss.
        await store.EnsureAdminKeyProbeAsync(hasAdmins =>
        {
            if (hasAdmins && (!Directory.Exists(keyPath) || !Directory.EnumerateFiles(keyPath, "key-*.xml").Any()))
                throw new InvalidOperationException("Existing administrator accounts require the original key ring. Restore it before starting the API.");
            using var services = Provider(keyPath, hasAdmins);
            return services.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose).Protect(Expected);
        }, value =>
        {
            using var services = Provider(keyPath, true);
            return services.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose).Unprotect(value) == Expected;
        }, CancellationToken.None);
    }

    public static async Task<int> VerifyAsync(string[] args)
    {
        if (args.Length != 3 || !Path.IsPathFullyQualified(args[1]) || !Path.IsPathFullyQualified(args[2]) ||
            !File.Exists(args[1]) || !Directory.Exists(args[2])) return 2;
        try
        {
            var cs = new SqliteConnectionStringBuilder { DataSource = args[1], Mode = SqliteOpenMode.ReadOnly, Pooling = false };
            await using var db = new SqliteConnection(cs.ToString());
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT Details FROM AdminAudit WHERE Action='admin.keyring.probe' ORDER BY Id LIMIT 1";
            if (await cmd.ExecuteScalarAsync() is not string payload) return 1;
            using var services = Provider(args[2], true);
            var protector = services.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose);
            return protector.Unprotect(payload) == Expected ? 0 : 1;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or SqliteException or IOException or InvalidOperationException)
        {
            Console.Error.WriteLine("Administrator key ring verification failed (" + ex.GetType().Name + ").");
            return 1;
        }
    }
}
