using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class ConcurrentInitializationTests
{
    [Fact]
    public async Task Api_and_bot_can_initialize_the_same_database_concurrently()
    {
        var directory = Directory.CreateTempSubdirectory("drift-concurrent-init-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "shared.db"),
                Pooling = false,
                DefaultTimeout = 30
            }.ToString();
            using var start = new ManualResetEventSlim();
            var initializers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                start.Wait();
                await new SqliteStore(connection).InitializeAsync();
            })).ToArray();
            start.Set();
            await Task.WhenAll(initializers);
            await new SqliteStore(connection).InitializeAsync();

            await using var db = new SqliteConnection(connection);
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", await command.ExecuteScalarAsync());
            command.CommandText = "SELECT COUNT(*) - COUNT(DISTINCT MigrationId) FROM SchemaMigrations";
            Assert.Equal(0L, await command.ExecuteScalarAsync());
        }
        finally { directory.Delete(recursive: true); }
    }
}
