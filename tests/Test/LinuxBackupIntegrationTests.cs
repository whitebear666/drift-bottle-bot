using System.Diagnostics;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;

namespace Test;

public sealed class LinuxBackupIntegrationTests
{
    [LinuxBackupFact]
    public async Task Migrated_wal_database_and_keyring_survive_encrypted_restore()
    {
        Assert.True(OperatingSystem.IsLinux(), "This integration test requires Linux.");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "DriftBottle.sln")))
            root = root.Parent ?? throw new DirectoryNotFoundException("Repository root not found.");

        var work = Directory.CreateTempSubdirectory("drift-linux-backup-").FullName;
        try
        {
            var database = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "data")).FullName, "live.sqlite");
            var connection = new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            await using var live = new SqliteConnection(connection);
            await live.OpenAsync();
            await using var command = live.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL;";
            Assert.Equal("wal", (string?)await command.ExecuteScalarAsync());
            command.CommandText = "PRAGMA wal_autocheckpoint=0; CREATE TABLE BackupProbe(Value TEXT); INSERT INTO BackupProbe VALUES('committed-in-wal');";
            await command.ExecuteNonQueryAsync();
            Assert.True(File.Exists(database + "-wal"));
            Assert.True(new FileInfo(database + "-wal").Length > 32);

            // A copy of only the main file must not contain the probe committed in WAL.
            var mainOnly = Path.Combine(work, "main-only.sqlite");
            File.Copy(database, mainOnly);
            await using (var baseline = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = mainOnly, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString()))
            {
                await baseline.OpenAsync();
                await using var probe = baseline.CreateCommand();
                probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='BackupProbe';";
                Assert.Equal(0L, (long)(await probe.ExecuteScalarAsync())!);
            }

            var keys = Directory.CreateDirectory(Path.Combine(work, "keys")).FullName;
            await Api.AdminKeyRingProbe.EnsureAsync(store, keys);
            using var originalProvider = CreateProtector(keys);
            var ticket = CreateTicketFormat(originalProvider).Protect(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "test-admin")], "Cookies")), "Cookies"));
            var originalKey = Assert.Single(Directory.GetFiles(keys, "key-*.xml"));
            var pass = Path.Combine(work, "pass");
            await File.WriteAllTextAsync(pass, "test-only-integration-passphrase\n");
            var backups = Path.Combine(work, "backups");
            var env = new Dictionary<string, string>
            {
                ["DATABASE_PATH"] = database, ["KEYRING_PATH"] = keys, ["BACKUP_DIR"] = backups,
                ["BACKUP_PASSPHRASE_FILE"] = pass, ["BACKUP_REQUIRE_MOUNT"] = "false",
                ["ADMIN_API_DLL"] = Path.Combine(root.FullName, "src", "Api", "bin", "Release", "net10.0", "Api.dll")
            };
            var scripts = Path.Combine(root.FullName, "scripts");
            await RunAsync(Path.Combine(scripts, "run-backup-drill.sh"), env);
            var dbBackup = Assert.Single(Directory.GetFiles(backups, "drift-bottle-*.sqlite.gpg"));
            var keyBackup = Assert.Single(Directory.GetFiles(backups, "drift-keyring-*.tar.gpg"));
            Assert.Equal(Path.GetFileName(dbBackup)["drift-bottle-".Length..^".sqlite.gpg".Length],
                Path.GetFileName(keyBackup)["drift-keyring-".Length..^".tar.gpg".Length]);
            await RunAsync(Path.Combine(scripts, "rehearse-restore.sh"), env, dbBackup, keyBackup);

            // A matching batch name must not make an unrelated key ring acceptable.
            var wrongKeys = Directory.CreateDirectory(Path.Combine(work, "wrong-keys")).FullName;
            using (var wrongProvider = CreateProtector(wrongKeys))
                wrongProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("test");
            var wrongBackups = Path.Combine(work, "wrong-backups");
            var stamp = Path.GetFileName(keyBackup)["drift-keyring-".Length..^".tar.gpg".Length];
            var wrongEnv = new Dictionary<string, string>(env)
            {
                ["KEYRING_PATH"] = wrongKeys, ["BACKUP_DIR"] = wrongBackups, ["BACKUP_RUN_STAMP"] = stamp
            };
            await RunAsync(Path.Combine(scripts, "backup-keyring.sh"), wrongEnv);
            var wrongBackup = Assert.Single(Directory.GetFiles(wrongBackups, "drift-keyring-*.tar.gpg"));
            await RunAsync(Path.Combine(scripts, "rehearse-restore.sh"), env, [dbBackup, wrongBackup], expectFailure: true);

            var restoredKeys = Path.Combine(work, "restored-keys");
            await RunAsync(Path.Combine(scripts, "restore-keyring.sh"), env, keyBackup, restoredKeys);
            Assert.Equal(await File.ReadAllBytesAsync(originalKey),
                await File.ReadAllBytesAsync(Path.Combine(restoredKeys, Path.GetFileName(originalKey))));
            using var restoredProvider = CreateProtector(restoredKeys);
            Assert.Equal("test-admin", CreateTicketFormat(restoredProvider).Unprotect(ticket)?.Principal.Identity?.Name);

            var restored = Path.Combine(work, "restored.sqlite");
            await RunAsync(Path.Combine(scripts, "restore-sqlite.sh"), env, dbBackup, restored);
            Assert.Equal(0, await Api.AdminKeyRingProbe.VerifyAsync(["verify-admin-keyring", restored, restoredKeys]));
            await using var read = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = restored, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await read.OpenAsync();
            await using var check = read.CreateCommand();
            check.CommandText = "SELECT Value FROM BackupProbe;";
            Assert.Equal("committed-in-wal", (string?)await check.ExecuteScalarAsync());
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static ServiceProvider CreateProtector(string keyDirectory)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("DriftBottle.Admin")
            .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));
        return services.BuildServiceProvider();
    }

    private static TicketDataFormat CreateTicketFormat(ServiceProvider provider)
        => new(provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(
            "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", "Cookies", "v2"));

    private static Task RunAsync(string script, Dictionary<string, string> env, params string[] args)
        => RunAsync(script, env, args, expectFailure: false);

    private static async Task RunAsync(string script, Dictionary<string, string> env, string[] args, bool expectFailure)
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(script);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var pair in env) start.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start bash.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        var output = await stdout;
        var error = await stderr;
        Assert.True(expectFailure ? process.ExitCode != 0 : process.ExitCode == 0,
            $"{Path.GetFileName(script)} returned {process.ExitCode}: {output}\n{error}");
        if (expectFailure) Assert.Contains("Administrator key ring verification failed", error);
    }
}

public sealed class LinuxBackupFactAttribute : FactAttribute
{
    public LinuxBackupFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RUN_LINUX_BACKUP_INTEGRATION") != "1")
            Skip = "Requires Linux CI with native sqlite3 and gpg.";
    }
}
