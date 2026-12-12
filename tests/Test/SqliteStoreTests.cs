using Application.Users;
using Application.Administration;
using Domain.Bottles;
using Domain.Conversations;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class SqliteStoreTests
{
    [Fact]
    public async Task Admin_queries_actions_and_audit_use_the_persistent_store()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-admin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore($"Data Source={Path.Combine(directory, "admin.db")}");
            await store.InitializeAsync();
            var bottleId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await store.AddAsync(new Bottle { Id = bottleId, BottleNo = "20261120-admin001", AuthorUserId = 22, Content = "review me", CreatedAt = now }, CancellationToken.None);
            await store.AddReportAsync(11, 22, bottleId, now, CancellationToken.None);

            var reports = await store.ListReportsAsync(0, 10, CancellationToken.None);
            var matches = await store.SearchBottlesAsync("review", 0, 10, CancellationToken.None);
            var profile = await store.GetUserSummaryAsync(22, CancellationToken.None);
            await store.AddAuditAsync(-1, "test.action", "22", "admin test", now, CancellationToken.None);
            var audit = await store.ListAuditAsync(10, CancellationToken.None);

            Assert.Single(reports);
            Assert.Equal("20261120-admin001", reports[0].BottleNo);
            Assert.Single(matches);
            Assert.Equal(1, profile.ActiveBottleCount);
            Assert.Equal(1, profile.ReportCount);
            Assert.Equal("test.action", Assert.Single(audit).Action);
            Assert.True(await store.ReviewReportAsync(bottleId, 22, 99, now, CancellationToken.None));
            Assert.Empty(await store.ListReportsAsync(0, 10, CancellationToken.None));
            Assert.False(await store.ReviewReportAsync(bottleId, 22, 99, now, CancellationToken.None));
            var feedbackId = await store.AddFeedbackAsync(33, "建议", "请加入搜索", now, CancellationToken.None);
            var feedback = await store.ListFeedbackAsync(0, 10, true, CancellationToken.None);
            Assert.Equal("请加入搜索", Assert.Single(feedback).Content);
            Assert.True(await store.ResolveFeedbackAsync(feedbackId, 99, now, CancellationToken.None));
            Assert.Empty(await store.ListFeedbackAsync(0, 10, true, CancellationToken.None));
            Assert.True((await store.ListFeedbackAsync(0, 10, false, CancellationToken.None)).Single().IsResolved);
            Assert.True(await store.DeleteBottleAsync(bottleId, now, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Data_survives_reopening_the_store()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-bottle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "test.db");
        var connectionString = $"Data Source={databasePath}";
        var bottleId = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow;

        try
        {
            var first = new SqliteStore(connectionString);
            await first.InitializeAsync();
            await first.AddAsync(new Bottle
            {
                Id = bottleId,
                BottleNo = "20261112-test0001",
                AuthorUserId = 2002,
                Content = "persistent bottle",
                CreatedAt = createdAt
            }, CancellationToken.None);
            await first.RecordPickupAsync(1001, bottleId, createdAt, CancellationToken.None);
            Assert.True(await first.AddLikeAsync(1001, bottleId, CancellationToken.None));
            await first.SaveAsync(new UserState
            {
                UserId = 1001,
                PickupQuota = 3,
                BlockedUserIds = [2002],
                BlockedThreadIds = [threadId]
            }, CancellationToken.None);
            await first.AddReportAsync(1001, 2002, bottleId, createdAt, CancellationToken.None);
            await first.AddBlockAsync(1001, 2002, createdAt, CancellationToken.None);
            await first.BanAsync(2002, createdAt.AddDays(7), "test", CancellationToken.None);
            await first.GetOrCreateAsync(bottleId, 2002, 1001, createdAt, CancellationToken.None);
            await first.AddAsync(new ConversationMessage
            {
                Id = Guid.NewGuid(),
                ThreadId = threadId,
                FromUserId = 1001,
                ToUserId = 2002,
                Content = "persistent message",
                CreatedAtUtc = createdAt
            }, CancellationToken.None);

            var reopened = new SqliteStore(connectionString);
            await reopened.InitializeAsync();

            var bottle = await ((Application.Bottles.Contracts.IBottleRepository)reopened)
                .GetByIdAsync(bottleId, CancellationToken.None);
            Assert.Equal("persistent bottle", bottle!.Content);
            Assert.True(await reopened.HasPickedAsync(1001, bottleId, CancellationToken.None));
            Assert.Equal(1, await reopened.CountPickupsAsync(bottleId, CancellationToken.None));
            Assert.True(await reopened.HasLikedAsync(1001, bottleId, CancellationToken.None));
            Assert.Equal(1, await reopened.CountLikesAsync(bottleId, CancellationToken.None));
            Assert.Equal(3, (await reopened.GetAsync(1001, CancellationToken.None)).PickupQuota);
            Assert.Equal(1, await reopened.CountDistinctReportersAsync(2002, CancellationToken.None));
            Assert.True(await reopened.IsBlockedAsync(1001, 2002, CancellationToken.None));
            Assert.NotNull(await reopened.GetBannedUntilAsync(2002, CancellationToken.None));
            Assert.NotNull(await ((Application.Conversations.Contracts.IConversationThreadRepository)reopened)
                .GetByIdAsync((await reopened.GetOrCreateAsync(bottleId, 2002, 1001, createdAt, CancellationToken.None)).Id, CancellationToken.None));

            await using var db = new SqliteConnection(connectionString);
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Messages WHERE Content='persistent message'";
            Assert.Equal(1L, await command.ExecuteScalarAsync());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
