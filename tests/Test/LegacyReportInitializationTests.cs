using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class LegacyReportInitializationTests
{
    [Fact]
    public async Task Feedback_notification_index_upgrade_preserves_pending_and_accepts_new_items()
    {
        var directory = Directory.CreateTempSubdirectory("drift-feedback-upgrade-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            var first = await store.AddFeedbackAsync(11, "建议", "旧反馈", now, ct, [90]);
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    DROP INDEX IX_FeedbackNotification_Active;
                    DROP INDEX IX_FeedbackNotification_Admin_Queue;
                    CREATE UNIQUE INDEX IX_FeedbackNotification_Active ON FeedbackNotificationOutbox(AdminUserId)
                      WHERE Status IN ('Pending','Sending');
                    DELETE FROM SchemaMigrations WHERE MigrationId='20270220_feedback_notice_per_item';
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await store.InitializeAsync();
            await store.InitializeAsync();
            var second = await store.AddFeedbackAsync(12, "建议", "新反馈", now, ct, [90]);
            var notice = Assert.Single(await store.GetDueFeedbackNotificationsAsync(now, 10, ct));
            Assert.Equal(first, notice.FeedbackId);
            Assert.True(await store.TryClaimFeedbackNotificationAsync(notice.Id, now, ct));
            await store.CompleteFeedbackNotificationAsync(notice.Id, ct);
            var later = Assert.Single(await store.GetDueFeedbackNotificationsAsync(now.AddMinutes(2), 10, ct));
            Assert.Equal(second, later.FeedbackId);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Failed_legacy_migration_rolls_back_and_can_be_retried()
    {
        var directory = Directory.CreateTempSubdirectory("drift-migration-retry-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "legacy.db"), Pooling = false }.ToString();
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Reports(ReporterUserId INTEGER NOT NULL, TargetAuthorUserId INTEGER NOT NULL,
                  BottleId TEXT NOT NULL, ReportedAt TEXT NOT NULL, PRIMARY KEY(ReporterUserId,TargetAuthorUserId));
                INSERT INTO Reports VALUES(11,21,'legacy-a','2026-01-01T00:00:00.0000000+00:00');
                CREATE TABLE BottleEvents(Conflict TEXT);
                """;
            await cmd.ExecuteNonQueryAsync();

            var store = new SqliteStore(connection);
            await Assert.ThrowsAsync<SqliteException>(() => store.InitializeAsync());
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('BottleActorAliases','NotificationOutbox')";
            Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
            cmd.CommandText = "SELECT COUNT(*) FROM SchemaMigrations WHERE MigrationId='20261222_bottle_activity_and_notification_outbox'";
            Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
            cmd.CommandText = "DROP TABLE BottleEvents";
            await cmd.ExecuteNonQueryAsync();

            await store.InitializeAsync();
            await store.InitializeAsync();
            cmd.CommandText = "SELECT COUNT(*) FROM ReportEventsV2 WHERE ReporterUserId=11 AND BottleId='legacy-a' AND Reason='other'";
            Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
            cmd.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", await cmd.ExecuteScalarAsync());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Restart_imports_legacy_reports_after_reason_column_was_added()
    {
        var directory = Directory.CreateTempSubdirectory("drift-legacy-reports-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync();
                await using var seed = db.CreateCommand();
                seed.CommandText = """
                    INSERT INTO Reports VALUES(11,21,'legacy-a','2026-01-01T00:00:00.0000000+00:00');
                    INSERT INTO ReportEvents VALUES(12,22,'legacy-b','2026-01-02T00:00:00.0000000+00:00');
                    """;
                await seed.ExecuteNonQueryAsync();
            }
            await store.InitializeAsync();
            await store.InitializeAsync();
            await using var verify = new SqliteConnection(connection);
            await verify.OpenAsync();
            await using var query = verify.CreateCommand();
            query.CommandText = "SELECT COUNT(*) FROM ReportEventsV2 WHERE Reason='other' AND BottleId IN ('legacy-a','legacy-b')";
            Assert.Equal(2L, (long)(await query.ExecuteScalarAsync())!);
        }
        finally { directory.Delete(recursive: true); }
    }
}
