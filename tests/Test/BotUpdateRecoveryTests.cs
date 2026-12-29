using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class BotUpdateRecoveryTests
{
    [Fact]
    public async Task Authorization_is_scoped_expiring_and_auditable_across_connections()
    {
        var directory = Directory.CreateTempSubdirectory("drift-update-recovery-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            Assert.False(await store.AuthorizeSkipAsync(0, 42, "operator", ct));
            Assert.False(await store.AuthorizeSkipAsync(1, 42, "", ct));
            Assert.True(await store.AuthorizeSkipAsync(1, 42, "operator", ct));
            var restarted = new SqliteStore(connection);
            Assert.False(await restarted.TryApplySkipAsync(2, 42, ct));
            Assert.False(await restarted.TryApplySkipAsync(1, 43, ct));
            Assert.True(await restarted.TryApplySkipAsync(1, 42, ct));
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var command = db.CreateCommand();
            command.CommandText = "SELECT AppliedAtUtc IS NOT NULL AND OperatorName='operator' FROM BotUpdateRecovery";
            Assert.Equal(1L, await command.ExecuteScalarAsync(ct));
            command.CommandText = "UPDATE BotUpdateRecovery SET AuthorizedAtUtc='2000-01-01T00:00:00.0000000+00:00'";
            await command.ExecuteNonQueryAsync(ct);
            Assert.True(await new SqliteStore(connection).TryApplySkipAsync(1, 42, ct));
            command.CommandText = "UPDATE BotUpdateRecovery SET AppliedAtUtc='2000-01-01T00:00:00.0000000+00:00'";
            await command.ExecuteNonQueryAsync(ct);
            Assert.False(await restarted.TryApplySkipAsync(1, 42, ct));
            command.CommandText = "UPDATE BotUpdateRecovery SET AppliedAtUtc=NULL";
            await command.ExecuteNonQueryAsync(ct);
            Assert.False(await restarted.TryApplySkipAsync(1, 42, ct));
        }
        finally { directory.Delete(recursive: true); }
    }
}
