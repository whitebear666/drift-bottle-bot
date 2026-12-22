using Application.Users;
using Application.Administration;
using Application.Common;
using Application.Risk;
using Domain.Bottles;
using Domain.Conversations;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Bot.Telegram;
using SkiaSharp;

namespace Test;

public sealed class SqliteStoreTests
{
    private static string TestConnection(string path)
        => new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();

    private static SqliteStore CreateStore(string path) => new(TestConnection(path));

    [Fact]
    public async Task Product_analytics_tracks_new_user_quota_retention_and_pickup_reply_conversion()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-analytics-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "analytics.db"));
            await store.InitializeAsync();
            var today = new DateTimeOffset(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);
            Assert.True(await store.RegisterUserAsync(101, today.AddDays(-10), 3, CancellationToken.None));
            Assert.False(await store.RegisterUserAsync(101, today, 3, CancellationToken.None));
            Assert.True(await store.RegisterUserAsync(102, today.AddDays(-3), 3, CancellationToken.None));
            Assert.Equal(3, (await store.GetAsync(101, CancellationToken.None)).PickupQuota);
            await store.SaveAsync(new UserState { UserId = 103, PickupQuota = 8 }, CancellationToken.None);
            Assert.False(await store.RegisterUserAsync(103, today, 3, CancellationToken.None));
            Assert.Equal(8, (await store.GetAsync(103, CancellationToken.None)).PickupQuota);

            var bottleId = Guid.NewGuid();
            await store.AddAsync(new Bottle
            {
                Id = bottleId,
                BottleNo = "20260630-analytics",
                AuthorUserId = 101,
                Content = "analytics bottle",
                CreatedAt = today.AddDays(-2)
            }, CancellationToken.None);
            await store.RecordEventAsync(101, "pickup", bottleId, today.AddDays(-10), CancellationToken.None);
            await store.RecordEventAsync(101, "reply", bottleId, today.AddDays(-10).AddMinutes(3), CancellationToken.None);
            await store.RecordEventAsync(101, "publish", bottleId, today.AddDays(-2), CancellationToken.None);
            Assert.True(await store.AddReportAsync(102, 101, bottleId, today.AddDays(-1), CancellationToken.None));
            await store.RecordEventAsync(102, "report", bottleId, today.AddDays(-1), CancellationToken.None);
            await store.RecordEventAsync(102, "pickup", Guid.NewGuid(), today.AddDays(-2), CancellationToken.None);
            await store.RecordEventAsync(102, "start", null, today.AddDays(-2), CancellationToken.None);
            await store.RecordEventAsync(101, "start", null, today.AddDays(-3), CancellationToken.None);
            await store.RecordEventAsync(102, "start", null, today, CancellationToken.None);

            var analytics = await store.GetProductAnalyticsAsync(today, CancellationToken.None);

            Assert.Equal(2, analytics.RegisteredUsers);
            Assert.Equal(2, analytics.DayOneCohortUsers);
            Assert.Equal(1, analytics.DayOneRetainedUsers);
            Assert.Equal(1, analytics.DaySevenCohortUsers);
            Assert.Equal(1, analytics.DaySevenRetainedUsers);
            Assert.Equal(1, analytics.DailyActiveUsers);
            Assert.Equal(100, analytics.ReplyRatePercent);
            Assert.Equal(100, analytics.ReportRatePercent);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Bottle_timeline_uses_stable_per_bottle_aliases_and_batches_engagement_notifications()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-timeline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "timeline.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            await store.InitializeAsync();
            var migrationCount = await ScalarIntForTest(path, "SELECT COUNT(*) FROM SchemaMigrations");
            Assert.Equal(2, migrationCount);

            var now = new DateTimeOffset(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);
            var bottleId = Guid.NewGuid();
            await store.AddAsync(new Bottle
            {
                Id = bottleId,
                BottleNo = "20260630-timeline",
                AuthorUserId = 9001,
                Content = "timeline test",
                CreatedAt = now.AddDays(-1)
            }, CancellationToken.None);
            await store.RecordBottleEventAsync(1001, bottleId, "pickup", now, CancellationToken.None);
            await store.RecordBottleEventAsync(1002, bottleId, "like", now.AddMinutes(5), CancellationToken.None);
            await store.RecordBottleEventAsync(1001, bottleId, "reply", now.AddMinutes(10), CancellationToken.None);

            var timeline = await store.ListAuthorTimelineAsync(9001, 0, 10, CancellationToken.None);
            Assert.Equal(3, timeline.Count);
            Assert.Equal(timeline.Single(x => x.EventType == "pickup").ActorAlias, timeline.Single(x => x.EventType == "reply").ActorAlias);
            Assert.Empty(await store.GetDueNotificationsAsync(now.AddMinutes(29), 10, CancellationToken.None));
            var due = await store.GetDueNotificationsAsync(now.AddMinutes(30), 10, CancellationToken.None);
            var notification = Assert.Single(due);
            Assert.Equal(9001, notification.RecipientUserId);
            Assert.True(await store.TryClaimNotificationAsync(notification.Id, now.AddMinutes(30), CancellationToken.None));
            Assert.False(await store.TryClaimNotificationAsync(notification.Id, now.AddMinutes(30), CancellationToken.None));
            var summary = await store.GetEngagementSummaryAsync(9001, now, now.AddMinutes(30), CancellationToken.None);
            Assert.Equal(new EngagementSummary(1, 1), summary);
            await store.RetryNotificationAsync(notification.Id, now.AddMinutes(30), CancellationToken.None);
            var retried = Assert.Single(await store.GetDueNotificationsAsync(now.AddMinutes(31), 10, CancellationToken.None));
            Assert.True(await store.TryClaimNotificationAsync(retried.Id, now.AddMinutes(31), CancellationToken.None));
            await store.CompleteNotificationAsync(notification.Id, now.AddMinutes(32), CancellationToken.None);
            Assert.Empty(await store.GetDueNotificationsAsync(now.AddHours(1), 10, CancellationToken.None));
            await store.RecordEventAsync(9001, "timeline_open_engagement", null, now.AddMinutes(33), CancellationToken.None);
            var analytics = await store.GetProductAnalyticsAsync(now.AddHours(1), CancellationToken.None);
            Assert.Equal(1, analytics.EngagementNotificationRecipients);
            Assert.Equal(1, analytics.EngagementTimelineOpeners);
            Assert.Equal(100, analytics.EngagementTimelineOpenRatePercent);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<int> ScalarIntForTest(string path, string sql)
    {
        await using var db = new SqliteConnection(TestConnection(path));
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Database_readiness_requires_the_initialized_schema()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-health-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var empty = CreateStore(Path.Combine(directory, "empty.db"));
            Assert.False(await empty.IsDatabaseReadyAsync(CancellationToken.None));

            var initialized = CreateStore(Path.Combine(directory, "ready.db"));
            await initialized.InitializeAsync();
            Assert.True(await initialized.IsDatabaseReadyAsync(CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Rate_limit_keys_are_stable_positive_and_reject_empty_values()
    {
        var key = RateLimitKey.From("192.0.2.10");

        Assert.True(key > 0);
        Assert.Equal(key, RateLimitKey.From("192.0.2.10"));
        Assert.NotEqual(key, RateLimitKey.From("192.0.2.11"));
        Assert.Throws<ArgumentException>(() => RateLimitKey.From(" "));
    }

    [Fact]
    public void Web_admin_audit_identity_is_stable_and_separate_from_telegram_ids()
    {
        var first = AdminAuditIdentity.FromUsername("owner");
        var second = AdminAuditIdentity.FromUsername("moderator");

        Assert.Equal(first, AdminAuditIdentity.FromUsername("owner"));
        Assert.NotEqual(first, second);
        Assert.True(first < 0);
        Assert.True(second < 0);
        Assert.Throws<ArgumentException>(() => AdminAuditIdentity.FromUsername(" "));
    }

    [Fact]
    public async Task Admin_queries_actions_and_audit_use_the_persistent_store()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-admin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "admin.db"));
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
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddFeedbackAsync(33, "建议", "重复反馈", now.AddMinutes(1), CancellationToken.None));
            var feedback = await store.ListFeedbackAsync(0, 10, true, CancellationToken.None);
            Assert.Equal("请加入搜索", Assert.Single(feedback).Content);
            Assert.True(await store.ResolveFeedbackAsync(feedbackId, 99, now, CancellationToken.None));
            Assert.Empty(await store.ListFeedbackAsync(0, 10, true, CancellationToken.None));
            Assert.True((await store.ListFeedbackAsync(0, 10, false, CancellationToken.None)).Single().IsResolved);
            var nextFeedback = await store.AddFeedbackAsync(33, "建议", "稍后再次反馈", now.AddMinutes(11), CancellationToken.None);
            Assert.True(nextFeedback > feedbackId);

            Assert.True(await store.TryAcquireAsync(77, "updates", now, 2, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.True(await store.TryAcquireAsync(77, "updates", now.AddSeconds(1), 2, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.False(await store.TryAcquireAsync(77, "updates", now.AddSeconds(2), 2, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.True(await store.TryAcquireAsync(77, "updates", now.AddMinutes(1).AddSeconds(1), 2, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.True(await store.TryAcquireAsync(9001, "feedback-admin-notification", now, 1, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.False(await store.TryAcquireAsync(9001, "feedback-admin-notification", now.AddSeconds(30), 1, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.True(await store.TryAcquireAsync(9002, "feedback-admin-notification", now.AddSeconds(30), 1, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.True(await store.TryAcquireAsync(9001, "feedback-admin-notification", now.AddMinutes(1), 1, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.True(await store.DeleteBottleAsync(bottleId, now, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Reported_bottle_is_held_until_review_and_new_reports_reopen_the_queue()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-reports-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "reports.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottleId = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = bottleId, BottleNo = "20261212-report01", AuthorUserId = 50, Content = "reported", CreatedAt = now }, CancellationToken.None);

            Assert.True(await store.AddReportAsync(11, 50, bottleId, now, CancellationToken.None));
            Assert.Empty(await store.ListEligibleForPickupAsync(now, now.AddDays(-1), CancellationToken.None));
            Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None));

            Assert.True(await store.ReviewReportAsync(bottleId, 50, 99, now.AddSeconds(1), CancellationToken.None));
            Assert.Single(await store.ListEligibleForPickupAsync(now.AddSeconds(2), now.AddDays(-1), CancellationToken.None));
            Assert.Empty(await store.ListReportsAsync(0, 10, CancellationToken.None));

            Assert.True(await store.AddReportAsync(12, 50, bottleId, now.AddSeconds(3), CancellationToken.None));
            Assert.Empty(await store.ListEligibleForPickupAsync(now.AddSeconds(3), now.AddDays(-1), CancellationToken.None));
            Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None));
            Assert.True(await store.ReviewReportAsync(bottleId, 50, 99, now.AddSeconds(4), CancellationToken.None));
            Assert.Empty(await store.ListReportsAsync(0, 10, CancellationToken.None));

            Assert.True(await store.AddReportAsync(11, 50, bottleId, now.AddSeconds(5), CancellationToken.None));
            Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None));
            Assert.Equal(1, await store.CountDistinctReportersAsync(50, bottleId, CancellationToken.None));
            Assert.True(await store.ReviewReportAsync(bottleId, 50, 99, now.AddSeconds(6), CancellationToken.None));

            var moderation = new ModerationService(new FixedClock(now.AddSeconds(7)), store, store, store, store, store);
            (bool Added, int DistinctReporters, bool Escalated) last = default;
            for (var reporterId = 100; reporterId < 106; reporterId++)
                last = await moderation.ReportBottleAsync(reporterId, bottleId, CancellationToken.None);
            Assert.True(last.Escalated);
            Assert.True(last.DistinctReporters >= 6);
            Assert.Equal(6, Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None)).DistinctReporterCount);
            Assert.Null(await store.GetBannedUntilAsync(50, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Report_with_same_timestamp_as_review_is_queued_in_the_new_cycle()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-report-timestamp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "reports.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 50, now, "same timestamp report");
            Assert.True(await store.AddReportAsync(11, 50, bottle.Id, now, CancellationToken.None));
            var reviewedAt = now.AddSeconds(1);
            Assert.True(await store.ReviewReportAsync(bottle.Id, 50, 99, reviewedAt, CancellationToken.None));

            Assert.True(await store.AddReportAsync(11, 50, bottle.Id, reviewedAt, CancellationToken.None));

            Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None));
            Assert.Equal(1, await store.CountDistinctReportersAsync(50, bottle.Id, CancellationToken.None));
            Assert.Empty(await store.ListEligibleForPickupAsync(reviewedAt, reviewedAt.AddDays(-1), CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Concurrent_pickups_cannot_double_spend_quota_or_record_a_bottle_twice()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-pickup-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "race.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottleId = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = bottleId, BottleNo = "20261212-race001", AuthorUserId = 20, Content = "one bottle", CreatedAt = now }, CancellationToken.None);
            await store.SaveAsync(new UserState { UserId = 10, PickupQuota = 1 }, CancellationToken.None);
            var service = new Application.Bottles.BottleService(new SystemClock(), store, store, store, store, store);

            var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
            {
                try { await service.PickupAsync(10, CancellationToken.None); return true; }
                catch (InvalidOperationException) { return false; }
            }));

            Assert.Single(attempts, succeeded => succeeded);
            Assert.Equal(0, (await store.GetAsync(10, CancellationToken.None)).PickupQuota);
            Assert.Equal(1, await store.CountPickupsAsync(bottleId, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Concurrent_publish_and_pickup_preserve_the_net_quota_change()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-publish-pickup-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "race.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var existing = await AddBottle(store, 20, now, "existing");
            await store.SaveAsync(new UserState
            {
                UserId = 10, PickupQuota = 1, IsComposing = true, Draft = "new draft"
            }, CancellationToken.None);
            var service = new Application.Bottles.BottleService(new SystemClock(), store, store, store, store, store);

            var publish = service.PublishAsync(10, CancellationToken.None);
            var pickup = service.PickupAsync(10, CancellationToken.None);
            await Task.WhenAll(publish, pickup);

            Assert.Equal(1, (await store.GetAsync(10, CancellationToken.None)).PickupQuota);
            Assert.Equal(1, await store.CountPickupsAsync(existing.Id, CancellationToken.None));
            Assert.False((await store.GetAsync(10, CancellationToken.None)).IsComposing);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Concurrent_publish_requests_for_one_draft_create_only_one_bottle_and_quota()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-publish-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "publish.db"));
            await store.InitializeAsync();
            await store.SaveAsync(new UserState
            {
                UserId = 10, IsComposing = true, Draft = "single draft"
            }, CancellationToken.None);
            var service = new Application.Bottles.BottleService(new SystemClock(), store, store, store, store, store);

            var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
            {
                try { await service.PublishAsync(10, CancellationToken.None); return true; }
                catch (InvalidOperationException) { return false; }
            }));

            Assert.Single(results, succeeded => succeeded);
            Assert.Single(await store.ListByAuthorAsync(10, 0, 10, CancellationToken.None));
            Assert.Equal(1, (await store.GetAsync(10, CancellationToken.None)).PickupQuota);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Saving_a_stale_user_state_cannot_restore_spent_pickup_quota()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-stale-state-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "state.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 20, now, "pickup");
            await store.SaveAsync(new UserState
            {
                UserId = 10, PickupQuota = 1, IsComposing = true, Draft = "before"
            }, CancellationToken.None);
            var staleState = await store.GetAsync(10, CancellationToken.None);

            var pickup = await store.TryPickupAsync(10, now, now.AddDays(-1), 10, CancellationToken.None);
            staleState.Draft = "after";
            await store.SaveAsync(staleState, CancellationToken.None);

            var finalState = await store.GetAsync(10, CancellationToken.None);
            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.None, pickup.Failure);
            Assert.Equal(bottle.Id, pickup.Bottle!.Id);
            Assert.Equal(0, finalState.PickupQuota);
            Assert.Equal(now, finalState.LastPickupAtUtc);
            Assert.Equal("after", finalState.Draft);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Sqlite_pickup_query_excludes_ineligible_authors_and_bottles()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-pickup-filter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "filters.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var own = await AddBottle(store, 10, now, "own");
            var blocked = await AddBottle(store, 21, now, "blocked");
            var alreadyPicked = await AddBottle(store, 22, now, "picked");
            var held = await AddBottle(store, 23, now, "held");
            var banned = await AddBottle(store, 24, now, "banned");
            var expired = await AddBottle(store, 25, now.AddDays(-2), "expired");
            var maxed = await AddBottle(store, 26, now, "maxed");
            var eligible = await AddBottle(store, 27, now, "eligible");

            await store.SaveAsync(new UserState { UserId = 10, PickupQuota = 1, BlockedUserIds = [21] }, CancellationToken.None);
            await store.RecordPickupAsync(10, alreadyPicked.Id, now, CancellationToken.None);
            await store.SetModerationHoldAsync(held.Id, true, now, CancellationToken.None);
            await store.BanAsync(24, now.AddDays(1), "test", CancellationToken.None);
            await store.RecordPickupAsync(99, maxed.Id, now, CancellationToken.None);

            var result = await store.TryPickupAsync(10, now, now.AddDays(-1), 1, CancellationToken.None);

            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.None, result.Failure);
            Assert.Equal(eligible.Id, result.Bottle!.Id);
            Assert.Equal(0, (await store.GetAsync(10, CancellationToken.None)).PickupQuota);
            Assert.Equal(0, await store.CountPickupsAsync(own.Id, CancellationToken.None));
            Assert.Equal(0, await store.CountPickupsAsync(blocked.Id, CancellationToken.None));
            Assert.Equal(1, await store.CountPickupsAsync(alreadyPicked.Id, CancellationToken.None));
            Assert.Equal(0, await store.CountPickupsAsync(held.Id, CancellationToken.None));
            Assert.Equal(0, await store.CountPickupsAsync(banned.Id, CancellationToken.None));
            Assert.Equal(0, await store.CountPickupsAsync(expired.Id, CancellationToken.None));
            Assert.Equal(1, await store.CountPickupsAsync(maxed.Id, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Concurrent_rate_limit_requests_never_exceed_configured_limit()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-rate-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "rate.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;

            var acquired = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ =>
                store.TryAcquireAsync(100, "reports", now, 3, TimeSpan.FromHours(1), CancellationToken.None)));

            Assert.Equal(3, acquired.Count(x => x));
            Assert.True(await store.TryAcquireAsync(100, "reports", now.AddHours(1).AddSeconds(1), 3, TimeSpan.FromHours(1), CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Concurrent_feedback_submissions_by_one_user_are_cooldown_limited_atomically()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-feedback-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "feedback.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;

            var accepted = await Task.WhenAll(Enumerable.Range(0, 2).Select(async index =>
            {
                try
                {
                    await store.AddFeedbackAsync(10, "建议", $"feedback {index}", now, CancellationToken.None);
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }));

            Assert.Single(accepted, submitted => submitted);
            Assert.Single(await store.ListFeedbackAsync(0, 10, true, CancellationToken.None));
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
        var connectionString = TestConnection(databasePath);
        var bottleId = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow;

        try
        {
            var first = CreateStore(databasePath);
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

            var reopened = CreateStore(databasePath);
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

    [Fact]
    public async Task Report_schema_migration_preserves_legacy_reports()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-report-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connectionString = TestConnection(Path.Combine(directory, "legacy.db"));
            await using (var db = new SqliteConnection(connectionString))
            {
                await db.OpenAsync();
                await using var command = db.CreateCommand();
                command.CommandText = "CREATE TABLE Reports(ReporterUserId INTEGER NOT NULL,TargetAuthorUserId INTEGER NOT NULL,BottleId TEXT NOT NULL,ReportedAt TEXT NOT NULL,PRIMARY KEY(ReporterUserId,TargetAuthorUserId)); INSERT INTO Reports VALUES(10,20,'legacy-bottle','2026-12-12T00:00:00.0000000+00:00');";
                await command.ExecuteNonQueryAsync();
            }
            var store = CreateStore(Path.Combine(directory, "legacy.db"));
            await store.InitializeAsync();
            Assert.Equal(1, await store.CountDistinctReportersAsync(20, CancellationToken.None));
            Assert.True(await store.AddReportAsync(10, 20, Guid.NewGuid(), DateTimeOffset.UtcNow, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Photo_bottles_detect_duplicates_quarantine_them_and_preserve_quota_and_queue()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-photos-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "photos.db"));
            await store.InitializeAsync();
            var original = CreateTestImage();
            var originalHash = await Fingerprint(original);
            using var cropped = CopyCrop(original, 10, 10, 140, 140);
            var cropHash = await Fingerprint(cropped);
            Assert.True(HasCloseFingerprint(originalHash.PerceptualHashes, cropHash.PerceptualHashes, 3));

            using var resized = CopyResize(original, 128, 128);
            var recompressedHash = await FingerprintJpeg(resized);
            Assert.True(HasCloseFingerprint(originalHash.PerceptualHashes, recompressedHash.PerceptualHashes, 3));

            var firstBottle = PhotoBottle(1);
            var cropBottle = PhotoBottle(2);
            var first = await store.AddPhotoBottleAsync(firstBottle, "tg-file-1", originalHash.Sha256, originalHash.PerceptualHashes, CancellationToken.None);
            var crop = await store.AddPhotoBottleAsync(cropBottle, "tg-file-2", cropHash.Sha256, cropHash.PerceptualHashes, CancellationToken.None);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Published, first.Status);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Duplicate, crop.Status);
            Assert.Equal("tg-file-2", await store.GetPendingPhotoFileIdAsync(cropBottle.Id, CancellationToken.None));
            Assert.Equal(1, (await store.GetAsync(1, CancellationToken.None)).PickupQuota);
            Assert.Equal(0, (await store.GetAsync(2, CancellationToken.None)).PickupQuota);
            Assert.Single(await store.ListPhotoReviewQueueAsync(0, 10, CancellationToken.None));
            Assert.Single(await store.ListEligibleForPickupAsync(DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow.AddDays(-1), CancellationToken.None));

            using var redImage = SolidImage(200, 0, 0);
            using var pinkImage = SolidImage(220, 20, 20);
            var redHash = await Fingerprint(redImage);
            var pinkHash = await Fingerprint(pinkImage);
            var red = await store.AddPhotoBottleAsync(PhotoBottle(4), "tg-red", redHash.Sha256, redHash.PerceptualHashes, CancellationToken.None);
            var pinkBottle = PhotoBottle(5);
            var pink = await store.AddPhotoBottleAsync(pinkBottle, "tg-pink", pinkHash.Sha256, pinkHash.PerceptualHashes, CancellationToken.None);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Published, red.Status);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Quarantined, pink.Status);
            Assert.Equal(0, (await store.GetAsync(5, CancellationToken.None)).PickupQuota);
            Assert.True(await store.ResolvePhotoBottleAsync(pinkBottle.Id, true, CancellationToken.None));
            Assert.Equal(1, (await store.GetAsync(5, CancellationToken.None)).PickupQuota);
            Assert.Null(await store.GetPendingPhotoFileIdAsync(pinkBottle.Id, CancellationToken.None));

            using var contrast = SolidImage(0, 40, 230);
            var contrastHash = await Fingerprint(contrast);
            var unique = await store.AddPhotoBottleAsync(PhotoBottle(3), "tg-file-3", contrastHash.Sha256, contrastHash.PerceptualHashes, CancellationToken.None);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Published, unique.Status);
            Assert.Equal(1, (await store.GetAsync(3, CancellationToken.None)).PickupQuota);

            var alternateHash = await Fingerprint(CreateTestImage(invertBands: true));
            var visuallyDifferent = await store.AddPhotoBottleAsync(PhotoBottle(6), "tg-file-6", alternateHash.Sha256, alternateHash.PerceptualHashes, CancellationToken.None);
            Assert.NotEqual(Application.Bottles.Contracts.PhotoBottleStatus.Duplicate, visuallyDifferent.Status);

            var reopened = CreateStore(Path.Combine(directory, "photos.db"));
            await reopened.InitializeAsync();
            Assert.Single(await reopened.ListPhotoReviewQueueAsync(0, 10, CancellationToken.None));
            Assert.Equal("tg-file-1", (await ((Application.Bottles.Contracts.IBottleRepository)reopened).GetByIdAsync(firstBottle.Id, CancellationToken.None))!.ImageFileId);
            var afterRestart = await reopened.AddPhotoBottleAsync(PhotoBottle(7), "tg-after-restart", cropHash.Sha256, cropHash.PerceptualHashes, CancellationToken.None);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Duplicate, afterRestart.Status);
            Assert.Equal(0, (await reopened.GetAsync(7, CancellationToken.None)).PickupQuota);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Concurrent_uploads_of_same_image_award_quota_once()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-photo-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "race.db"));
            await store.InitializeAsync();
            await Assert.ThrowsAsync<ArgumentException>(() => store.AddPhotoBottleAsync(PhotoBottle(99), "invalid", new string('0', 64), [], CancellationToken.None));
            var hashes = await Fingerprint(CreateTestImage());
            var results = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => store.AddPhotoBottleAsync(PhotoBottle(i), $"file-{i}", hashes.Sha256, hashes.PerceptualHashes, CancellationToken.None)));
            Assert.Single(results, x => x.Status == Application.Bottles.Contracts.PhotoBottleStatus.Published);
            Assert.Equal(5, results.Count(x => x.Status == Application.Bottles.Contracts.PhotoBottleStatus.Duplicate));
            var states = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => store.GetAsync(i, CancellationToken.None)));
            Assert.Equal(1, states.Sum(state => state.PickupQuota));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Concurrent_unique_photo_uploads_by_same_user_do_not_lose_quota_updates()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-photo-quota-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "quota.db"));
            await store.InitializeAsync();
            var black = await Fingerprint(SolidImage(0, 0, 0));
            var white = await Fingerprint(SolidImage(255, 255, 255));

            var results = await Task.WhenAll(
                store.AddPhotoBottleAsync(PhotoBottle(77), "unique-black", black.Sha256, black.PerceptualHashes, CancellationToken.None),
                store.AddPhotoBottleAsync(PhotoBottle(77), "unique-white", white.Sha256, white.PerceptualHashes, CancellationToken.None));

            Assert.All(results, result => Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Published, result.Status));
            Assert.Equal(2, (await store.GetAsync(77, CancellationToken.None)).PickupQuota);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Quarantined_photo_does_not_become_a_reference_that_spreads_false_positives()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-photo-chain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "chain.db"));
            await store.InitializeAsync();
            var red = await Fingerprint(SolidImage(200, 0, 0));
            var nearRed = await Fingerprint(SolidImage(220, 20, 20));
            var furtherRed = await Fingerprint(SolidImage(240, 40, 40));

            var first = await store.AddPhotoBottleAsync(PhotoBottle(1), "red", red.Sha256, red.PerceptualHashes, CancellationToken.None);
            var review = await store.AddPhotoBottleAsync(PhotoBottle(2), "near-red", nearRed.Sha256, nearRed.PerceptualHashes, CancellationToken.None);
            var third = await store.AddPhotoBottleAsync(PhotoBottle(3), "further-red", furtherRed.Sha256, furtherRed.PerceptualHashes, CancellationToken.None);

            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Published, first.Status);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Quarantined, review.Status);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Published, third.Status);
            Assert.Equal(1, (await store.GetAsync(3, CancellationToken.None)).PickupQuota);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static Bottle PhotoBottle(long authorId) => new()
    {
        Id = Guid.NewGuid(), BottleNo = $"{Guid.NewGuid():N}"[..16], AuthorUserId = authorId,
        Content = "photo", CreatedAt = DateTimeOffset.UtcNow
    };

    private static async Task<Bottle> AddBottle(SqliteStore store, long authorId, DateTimeOffset createdAt, string suffix)
    {
        var bottle = new Bottle
        {
            Id = Guid.NewGuid(), BottleNo = $"{Guid.NewGuid():N}"[..16], AuthorUserId = authorId,
            Content = suffix, CreatedAt = createdAt
        };
        await store.AddAsync(bottle, CancellationToken.None);
        return bottle;
    }

    private static SKBitmap CreateTestImage(bool invertBands = false)
    {
        var image = new SKBitmap(160, 160);
        for (var y = 0; y < image.Height; y++)
            for (var x = 0; x < image.Width; x++)
            {
                var band = ((x / 20) + (y / 20)) % 4;
                if (invertBands) band = 3 - band;
                var color = band switch
                {
                    0 => new SKColor(220, (byte)(x % 160), 40),
                    1 => new SKColor(20, 180, (byte)(y % 160)),
                    2 => new SKColor((byte)(x % 160), 40, 210),
                    _ => new SKColor(180, 180, 30)
                };
                image.SetPixel(x, y, color);
            }
        return image;
    }

    private static SKBitmap SolidImage(byte r, byte g, byte b)
    {
        var bitmap = new SKBitmap(160, 160);
        bitmap.Erase(new SKColor(r, g, b));
        return bitmap;
    }

    private static SKBitmap CopyCrop(SKBitmap source, int x, int y, int width, int height)
    {
        var result = new SKBitmap(width, height);
        for (var py = 0; py < height; py++)
            for (var px = 0; px < width; px++) result.SetPixel(px, py, source.GetPixel(x + px, y + py));
        return result;
    }

    private static SKBitmap CopyResize(SKBitmap source, int width, int height)
    {
        var result = new SKBitmap(width, height);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++) result.SetPixel(x, y, source.GetPixel(x * source.Width / width, y * source.Height / height));
        return result;
    }

    private static async Task<ImageFingerprintResult> Fingerprint(SKBitmap bitmap, SKEncodedImageFormat format = SKEncodedImageFormat.Png, int quality = 100)
    {
        using var stream = new MemoryStream();
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(format, quality);
        encoded.SaveTo(stream);
        stream.Position = 0;
        return await ImageFingerprints.ComputeAsync(stream, CancellationToken.None);
    }

    private static Task<ImageFingerprintResult> FingerprintJpeg(SKBitmap image)
        => Fingerprint(image, SKEncodedImageFormat.Jpeg, 82);

    private static bool HasCloseFingerprint(IReadOnlyList<string> left, IReadOnlyList<string> right, int maxDistance)
        => left.Any(a => right.Any(b => System.Numerics.BitOperations.PopCount(
            Convert.ToUInt64(a[..16], 16) ^ Convert.ToUInt64(b[..16], 16)) <= maxDistance));

    private sealed class FixedClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }
}
