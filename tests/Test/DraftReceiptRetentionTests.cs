using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class DraftReceiptRetentionTests
{
    [Fact]
    public async Task Cleanup_limits_message_and_feedback_receipts_per_table()
    {
        var directory = Directory.CreateTempSubdirectory("drift-message-retention-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var now = DateTimeOffset.UtcNow;
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<1001)
                INSERT INTO DraftMessageReceipts SELECT i,1,'d',$old FROM n;
                INSERT INTO DraftMessageReceipts VALUES(2000,1,'d',$new);
                INSERT INTO PickupMessageReceipts SELECT UserId,MessageId,'b',CreatedAtUtc FROM DraftMessageReceipts;
                INSERT INTO EmptyPickupMessageReceipts SELECT UserId,MessageId,0,CreatedAtUtc FROM DraftMessageReceipts;
                INSERT INTO CooldownPickupMessageReceipts SELECT UserId,MessageId,0,CreatedAtUtc,CreatedAtUtc FROM DraftMessageReceipts;
                INSERT INTO PhotoMessageReceipts SELECT UserId,MessageId,'b',CreatedAtUtc FROM DraftMessageReceipts;
                INSERT INTO NightSubscriptionReceipts SELECT UserId,MessageId,CreatedAtUtc FROM DraftMessageReceipts;
                INSERT INTO Feedback(Id,UserId,Category,Content,CreatedAtUtc)
                  SELECT UserId,UserId,'test','test',CreatedAtUtc FROM DraftMessageReceipts;
                INSERT INTO FeedbackMessageReceipts SELECT UserId,MessageId,UserId FROM DraftMessageReceipts;
                """;
            cmd.Parameters.AddWithValue("$old", now.AddDays(-31).ToString("O"));
            cmd.Parameters.AddWithValue("$new", now.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            await store.CloseExpiredAsync(now, ct);
            foreach (var table in new[] { "DraftMessageReceipts", "PickupMessageReceipts", "EmptyPickupMessageReceipts",
                "CooldownPickupMessageReceipts", "PhotoMessageReceipts", "NightSubscriptionReceipts", "FeedbackMessageReceipts" })
            {
                cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
                var count = (long)(await cmd.ExecuteScalarAsync(ct))!;
                Assert.Equal(2L, count);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Legacy_reply_receipts_backfill_from_messages_and_remove_orphans()
    {
        var directory = Directory.CreateTempSubdirectory("drift-receipt-migration-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var at = DateTimeOffset.UtcNow.AddDays(-2).ToString("O");
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                DROP INDEX IX_ReplyDraftReceipts_Created;
                ALTER TABLE ReplyDraftReceipts DROP COLUMN CreatedAtUtc;
                DROP INDEX IX_PublishedDraftReceipts_Created;
                DROP INDEX IX_StorySubmissionReceipts_Created;
                DELETE FROM SchemaMigrations WHERE MigrationId='20270210_draft_receipt_retention';
                INSERT INTO Messages(Id,ThreadId,FromUserId,ToUserId,Content,CreatedAtUtc)
                  VALUES('message','thread',1,2,'test',$at);
                INSERT INTO ReplyDraftReceipts(UserId,DraftId,MessageId)
                  VALUES(1,'valid','message'),(2,'orphan','missing');
                """;
            cmd.Parameters.AddWithValue("$at", at);
            await cmd.ExecuteNonQueryAsync(ct);
            await store.InitializeAsync(ct);
            cmd.CommandText = "SELECT CreatedAtUtc FROM ReplyDraftReceipts WHERE DraftId='valid'";
            Assert.Equal(at, await cmd.ExecuteScalarAsync(ct));
            cmd.CommandText = "SELECT COUNT(*) FROM ReplyDraftReceipts WHERE DraftId='orphan'";
            Assert.Equal(0L, await cmd.ExecuteScalarAsync(ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Cleanup_bounds_each_receipt_batch_and_preserves_recent_retries()
    {
        var directory = Directory.CreateTempSubdirectory("drift-receipt-retention-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var now = DateTimeOffset.UtcNow;
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<1001)
                INSERT INTO ReplyDraftReceipts(UserId,DraftId,MessageId,CreatedAtUtc)
                  SELECT i,'draft','message',$old FROM n;
                INSERT INTO PublishedDraftReceipts VALUES(1,'old','b',$old),(2,'new','b',$new);
                INSERT INTO StorySubmissionReceipts VALUES(1,'old','b',$old),(2,'new','b',$new);
                INSERT INTO ReplyDraftReceipts(UserId,DraftId,MessageId,CreatedAtUtc) VALUES(2000,'new','m',$new);
                """;
            cmd.Parameters.AddWithValue("$old", now.AddDays(-31).ToString("O"));
            cmd.Parameters.AddWithValue("$new", now.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            await store.CloseExpiredAsync(now, ct);
            cmd.CommandText = "SELECT (SELECT COUNT(*) FROM ReplyDraftReceipts)+(SELECT COUNT(*) FROM PublishedDraftReceipts)+(SELECT COUNT(*) FROM StorySubmissionReceipts)";
            Assert.Equal(4L, (long)(await cmd.ExecuteScalarAsync(ct))!);
            await store.CloseExpiredAsync(now, ct);
            Assert.Equal(3L, (long)(await cmd.ExecuteScalarAsync(ct))!);
            cmd.CommandText = "SELECT COUNT(*) FROM ReplyDraftReceipts WHERE DraftId='new'";
            Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync(ct))!);
        }
        finally { directory.Delete(recursive: true); }
    }
}
