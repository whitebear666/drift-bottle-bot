using System.Text.RegularExpressions;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class RestoreSchemaTests
{
    [Fact]
    public async Task Restore_validator_matches_initialized_database()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DriftBottle.sln")))
            root = root.Parent;
        Assert.NotNull(root);
        var script = await File.ReadAllTextAsync(Path.Combine(root!.FullName, "scripts", "verify-restored-db.sh"));
        var migrationsSource = await File.ReadAllTextAsync(Path.Combine(root.FullName, "src", "Infrastructure", "Sqlite", "SqliteStore.cs"));
        var migrationIds = Regex.Matches(migrationsSource, "\\(\"(20[0-9]{6}_[a-z0-9_]+)\",\\s*\"")
            .Select(m => m.Groups[1].Value).ToArray();
        Assert.NotEmpty(migrationIds);
        var requiredBlock = Regex.Match(script, @"(?ms)^required_migrations=\((.*?)^\)");
        Assert.True(requiredBlock.Success);
        var requiredIds = Regex.Matches(requiredBlock.Groups[1].Value, @"20[0-9]{6}_[a-z0-9_]+")
            .Select(m => m.Value).ToArray();
        Assert.Equal(migrationIds.Order(StringComparer.Ordinal), requiredIds.Order(StringComparer.Ordinal));
        var latestMigration = migrationIds.Max(StringComparer.Ordinal);
        var rehearsal = await File.ReadAllTextAsync(Path.Combine(root.FullName, "scripts", "test-backup-restore.sh"));
        Assert.Contains($"INSERT INTO SchemaMigrations(MigrationId) VALUES('{latestMigration}')", rehearsal);
        var tableBlock = Regex.Match(script, @"(?ms)^tables=\((.*?)^\)");
        var columnBlock = Regex.Match(script, @"(?ms)^columns=\((.*?)^\)");
        Assert.True(tableBlock.Success && columnBlock.Success);
        var tables = Regex.Matches(tableBlock.Groups[1].Value, @"[A-Za-z][A-Za-z0-9]*")
            .Select(m => m.Value).ToArray();
        var columns = Regex.Matches(columnBlock.Groups[1].Value, "\"([A-Za-z0-9]+):([A-Za-z0-9]+)\"");
        Assert.Contains("WebAdminAccounts", tables);
        Assert.Contains("StorySegments", tables);
        Assert.Contains("BlindExchangePhotos", tables);
        Assert.Contains("ConversationRiskAlerts", tables);
        Assert.NotEmpty(columns);

        var directory = Directory.CreateTempSubdirectory("drift-restore-schema-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            await new SqliteStore(connection).InitializeAsync();
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM SchemaMigrations WHERE MigrationId=$id";
            command.Parameters.AddWithValue("$id", latestMigration);
            Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync()));
            command.Parameters.Clear();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
            var actualTables = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync()) actualTables.Add(reader.GetString(0));
            var missing = actualTables.Except(tables, StringComparer.Ordinal).Order().ToArray();
            Assert.True(missing.Length == 0, "Restore validator omits tables: " + string.Join(", ", missing));
            foreach (var table in tables)
            {
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$name", table);
                Assert.True(Convert.ToInt32(await command.ExecuteScalarAsync()) == 1, $"Missing table: {table}");
            }
            foreach (Match column in columns)
            {
                var table = column.Groups[1].Value;
                var name = column.Groups[2].Value;
                command.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name=$name";
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$table", table);
                command.Parameters.AddWithValue("$name", name);
                Assert.True(Convert.ToInt32(await command.ExecuteScalarAsync()) == 1, $"Missing column: {table}.{name}");
            }
            command.Parameters.Clear();
            command.CommandText = """
                SELECT group_concat(name || ':' || coll, ',') FROM (
                  SELECT name,coll FROM pragma_index_xinfo('IX_PhotoBottleRecords_Sha256_NoCase')
                  WHERE key=1 ORDER BY seqno)
                """;
            Assert.Equal("Sha256:NOCASE", await command.ExecuteScalarAsync());
            command.CommandText = """
                SELECT group_concat(name, ',') FROM (
                  SELECT name FROM pragma_index_info('IX_PhotoFingerprintBands_Value') ORDER BY seqno)
                """;
            Assert.Equal("BandIndex,BandValue,BottleId", await command.ExecuteScalarAsync());
            foreach (var (table, index, expected) in new[]
            {
                ("MessageReports", "IX_MessageReports_Pending", "MessageId,ReporterUserId"),
                ("StorySegmentReports", "IX_StorySegmentReports_Pending", "BottleId,Sequence,ReporterUserId"),
                ("BottleEvents", "IX_BottleEvents_OneActionPerActor", "BottleId,ActorUserId,EventType")
            })
            {
                command.Parameters.Clear();
                command.CommandText = "SELECT COUNT(*) FROM pragma_index_list($table) WHERE name=$index AND \"unique\"=1 AND partial=1";
                command.Parameters.AddWithValue("$table", table);
                command.Parameters.AddWithValue("$index", index);
                Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync()));
                command.Parameters.Clear();
                command.CommandText = "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_index_info($index) ORDER BY seqno)";
                command.Parameters.AddWithValue("$index", index);
                Assert.Equal(expected, await command.ExecuteScalarAsync());
                command.CommandText = "SELECT sql FROM sqlite_master WHERE type='index' AND name=$index";
                var sql = Assert.IsType<string>(await command.ExecuteScalarAsync());
                var normalized = Regex.Replace(sql, @"\s+", "").ToLowerInvariant();
                var predicate = normalized[(normalized.IndexOf("where", StringComparison.Ordinal) + 5)..];
                Assert.Equal(table == "BottleEvents" ? "eventtypein('publish','pickup','like')" : "status='pending'", predicate);
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
