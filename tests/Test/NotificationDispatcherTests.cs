using System.Reflection;
using Application.Common;
using Application.BlindExchange;
using Application.Conversations.Contracts;
using Application.NightSea;
using Bot;
using Domain.Bottles;
using Domain.Conversations;
using Infrastructure.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Data.Sqlite;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Test;

public sealed class NotificationDispatcherTests
{
    private static IConfiguration Moderators(params long[] ids) => new ConfigurationBuilder()
        .AddInMemoryCollection(ids.Select((id, index) => new KeyValuePair<string, string?>(
            $"Moderation:AdminUserIds:{index}", id.ToString()))).Build();

    [Fact]
    public async Task Resolved_feedback_is_not_transferred_from_stale_queue()
    {
        var directory = Directory.CreateTempSubdirectory("drift-resolved-transfer-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var feedbackId = await store.AddFeedbackAsync(17, "建议", "test", now, ct, [900]);
            var notice = Assert.Single(await store.GetDueFeedbackNotificationsAsync(now, 10, ct));
            Assert.True(await store.ResolveFeedbackAsync(feedbackId, 901, now, ct));
            // Simulate an old or interrupted resolver that left a pending outbox entry.
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE FeedbackNotificationOutbox SET Status='Pending' WHERE Id=$id";
                cmd.Parameters.AddWithValue("$id", notice.Id);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await store.CancelFeedbackNotificationAsync(notice.Id, [902], ct);
            Assert.Empty(await store.GetDueFeedbackNotificationsAsync(now.AddMinutes(1), 10, ct));
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM FeedbackNotificationOutbox WHERE AdminUserId=902";
                Assert.Equal(0, Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Returning_moderator_can_receive_still_pending_risk_alerts()
    {
        var directory = Directory.CreateTempSubdirectory("drift-returning-moderator-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "returning", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, ct);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 102, ToUserId = 101, Content = "test", CreatedAtUtc = now };
            await store.AddAsync(message, ct);
            Assert.True(await store.AddConversationReportAsync(101, message.Id, "violence", now, ct, [900]));
            await store.InviteAsync(900, 104, now, ct);
            await store.InviteAsync(900, 105, now, ct);
            await store.AcceptInviteAsync(104, "blind-own-photo-consent-v2", now, ct);
            var exchange = (await store.AcceptInviteAsync(105, "blind-own-photo-consent-v2", now, ct))!.Value;
            Assert.True(await store.ReportAsync(exchange, 104, "consent", now, ct, [900]));
            var later = now.AddDays(1);
            await store.CancelConversationAlertAsync(Assert.Single(await store.GetDueConversationAlertsAsync(later, ct)).Id, [901], ct);
            await store.CancelRiskAlertAsync(Assert.Single(await store.GetDueRiskAlertsAsync(later, 10, ct)).Id, [901], ct);
            await store.CancelConversationAlertAsync(Assert.Single(await store.GetDueConversationAlertsAsync(later, ct)).Id, [900], ct);
            await store.CancelRiskAlertAsync(Assert.Single(await store.GetDueRiskAlertsAsync(later, 10, ct)).Id, [900], ct);
            await store.CancelRiskAlertAsync(Assert.Single(await store.GetDueRiskAlertsAsync(later, 10, ct)).Id, [901], ct);
            await store.CancelRiskAlertAsync(Assert.Single(await store.GetDueRiskAlertsAsync(later, 10, ct)).Id, [900], ct);
            Assert.Equal(900, Assert.Single(await store.GetDueConversationAlertsAsync(later, ct)).AdminUserId);
            Assert.Equal(900, Assert.Single(await store.GetDueRiskAlertsAsync(later, 10, ct)).AdminUserId);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Removed_moderator_transfers_pending_story_report_after_author_deletion()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-transfer-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var story = new Bottle { Id = Guid.NewGuid(), BottleNo = "story", AuthorUserId = 101,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(story, ct);
            await store.RecordPickupAsync(102, story.Id, now, ct);
            Assert.True(await store.ReportSegmentAsync(story.Id, 1, 102, "minor", now, ct, [900]));
            var alert = Assert.Single(await store.GetDueAsync(now, 10, ct));
            Assert.True(await store.DeleteByIdAsync(story.Id, 101, now, ct));
            await store.CancelAsync(alert.Id, [901], ct);
            var transferred = Assert.Single(await store.GetDueAsync(now.AddSeconds(1), 10, ct));
            Assert.Equal(901, transferred.AdminUserId);
            Assert.True(await store.TryClaimAsync(transferred.Id, now.AddSeconds(1), ct));
            Assert.True(await store.CanDeliverAsync(transferred.Id, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Removed_moderator_alerts_transfer_to_current_moderator_without_disclosure()
    {
        var directory = Directory.CreateTempSubdirectory("drift-removed-moderator-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.AddFeedbackAsync(17, "建议", "test", now, ct, [900, 901]);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "removed", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, ct);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 102, ToUserId = 101, Content = "test", CreatedAtUtc = now };
            await store.AddAsync(message, ct);
            Assert.True(await store.AddConversationReportAsync(101, message.Id, "violence", now, ct, [900, 901]));
            Assert.True(await store.AddReportAsync(103, 101, bottle.Id, now, ct, "minor", [900, 901]));
            await store.InviteAsync(900, 104, now, ct);
            await store.InviteAsync(900, 105, now, ct);
            await store.AcceptInviteAsync(104, "blind-own-photo-consent-v2", now, ct);
            var exchange = (await store.AcceptInviteAsync(105, "blind-own-photo-consent-v2", now, ct))!.Value;
            Assert.True(await store.ReportAsync(exchange, 104, "consent", now, ct, [900, 901]));
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            ((TelegramClientStub)(object)telegram).Succeed = true;
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions()), Moderators(901, 902), NullLogger<NotificationDispatcher>.Instance, telegram, store, store);
            await dispatcher.DispatchFeedbackAsync(ct);
            await dispatcher.DispatchConversationRiskAlertsAsync(ct);
            await dispatcher.DispatchAdminReportAlertsAsync(ct);
            await dispatcher.DispatchBlindRiskAlertsAsync(ct);
            Assert.Equal(4, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            var later = now.AddDays(1);
            var feedbackDue = await store.GetDueFeedbackNotificationsAsync(later, 10, ct);
            Assert.Single(feedbackDue.Where(n => n.AdminUserId == 902));
            Assert.True(feedbackDue.Count(n => n.AdminUserId == 901) <= 1);
            Assert.DoesNotContain(feedbackDue, n => n.AdminUserId == 900);
            Assert.Equal(902, Assert.Single(await store.GetDueConversationAlertsAsync(later, ct)).AdminUserId);
            Assert.Equal(902, Assert.Single(await store.GetDueAsync(later, 10, ct)).AdminUserId);
            Assert.Equal(902, Assert.Single(await store.GetDueRiskAlertsAsync(later, 10, ct)).AdminUserId);
            var next = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions()), Moderators(901, 902), NullLogger<NotificationDispatcher>.Instance, telegram, store, store);
            await next.DispatchFeedbackAsync(ct);
            await next.DispatchConversationRiskAlertsAsync(ct);
            await next.DispatchAdminReportAlertsAsync(ct);
            await next.DispatchBlindRiskAlertsAsync(ct);
            Assert.Equal(8, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            Assert.Single(await store.ListFeedbackAsync(0, 10, true, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Blind_ready_notice_describes_portal_and_withdrawal_limits()
    {
        var message = NotificationDispatcher.BlindReadyMessage();
        Assert.Contains("安全入口", message);
        Assert.DoesNotContain("分别私信发送", message);
        Assert.Contains("无法", message);
    }

    [Fact]
    public async Task Blind_notices_recheck_moderator_membership_before_claim()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-notice-role-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var exchange = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            var pair = (await store.GetDuePairNoticesAsync(now, 10, ct))[0];
            Assert.Empty(await store.GetDuePairNoticesAsync(now, 10, ct, [900, 101]));
            Assert.False(await store.TryClaimPairNoticeAsync(pair.Id, now, ct, [900, 101]));
            await store.SubmitPhotoAsync(exchange, 101, "safe-a", new string('A', 64), now, ct);
            Assert.True(await store.ReviewPhotoAsync(900, exchange, 101, false, now, ct));
            var review = (await store.GetDueReviewNoticesAsync(now, 10, ct))[0];
            Assert.Empty(await store.GetDueReviewNoticesAsync(now, 10, ct, [900, 101]));
            Assert.False(await store.TryClaimReviewNoticeAsync(review.Id, now, ct, [900, 101]));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_notice_retries_stop_after_five_claims_even_after_restart()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-attempts-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var exchange = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            var pair = (await store.GetDuePairNoticesAsync(now, 10, ct))[0];
            var pairTime = now;
            for (var i = 0; i < 5; i++)
            {
                store = new SqliteStore(connection);
                Assert.True(await store.TryClaimPairNoticeAsync(pair.Id, pairTime, ct));
                await store.RetryPairNoticeAsync(pair.Id, pairTime, ct);
                pairTime = pairTime.AddMinutes(6);
            }
            Assert.False(await store.TryClaimPairNoticeAsync(pair.Id, pairTime, ct));
            await store.SubmitPhotoAsync(exchange, 101, "safe-a", new string('A', 64), now, ct);
            Assert.True(await store.ReviewPhotoAsync(900, exchange, 101, false, now, ct));
            // Rejection cancels pair notices, so exercise review retries on this exchange.
            var review = (await store.GetDueReviewNoticesAsync(now, 10, ct))[0];
            for (var i = 0; i < 5; i++)
            {
                store = new SqliteStore(connection);
                Assert.True(await store.TryClaimReviewNoticeAsync(review.Id, now, ct));
                if (i < 4) await store.RetryReviewNoticeAsync(review.Id, now, ct);
                now = now.AddMinutes(6);
            }
            Assert.False(await store.TryClaimReviewNoticeAsync(review.Id, now, ct));
            Assert.DoesNotContain(await store.GetDueReviewNoticesAsync(now.AddDays(1), 10, ct), n => n.Id == review.Id);
            Assert.False(await store.TryClaimPairNoticeAsync(pair.Id, now, ct));
            Assert.Equal(1, (await store.GetDashboardAsync(now, ct)).FailedBlindNotifications);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Forbidden_blind_notices_do_not_retry()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-forbidden-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var exchange = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(exchange, 101, "safe-a", new string('A', 64), now, ct);
            Assert.True(await store.ReviewPhotoAsync(900, exchange, 101, false, now, ct));
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var stub = (TelegramClientStub)(object)telegram;
            stub.Failure = new Telegram.Bot.Exceptions.ApiRequestException("Forbidden", 403);
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions { Enabled = true, ParticipantPortalUrl = "https://exchange.driftbottle.org/exchange" }), new ConfigurationManager(), NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchBlindPairNoticesAsync(ct);
            await dispatcher.DispatchBlindReviewNoticesAsync(ct);
            Assert.Equal(2, stub.SendMessageCalls);
            Assert.Empty(await store.GetDuePairNoticesAsync(now.AddDays(1), 10, ct));
            Assert.Empty(await store.GetDueReviewNoticesAsync(now.AddDays(1), 10, ct));
            Assert.Equal(2, (await store.GetDashboardAsync(now, ct)).FailedBlindNotifications);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Telegram_send_deadline_cancels_stalled_request()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NotificationDispatcher.SendWithTimeoutAsync(async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return true;
            }, CancellationToken.None, TimeSpan.FromMilliseconds(30)));
    }

    [Fact]
    public async Task Telegram_send_respects_host_cancellation()
    {
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NotificationDispatcher.SendWithTimeoutAsync(async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return true;
            }, stopping.Token));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Disabled_blind_cleanup_runs_once_per_cycle(bool enabled, int expected)
    {
        var directory = Directory.CreateTempSubdirectory("drift-cleanup-cycle-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var blind = DispatchProxy.Create<IBlindExchangeRepository, BlindRepositorySpy>();
            var spy = (BlindRepositorySpy)(object)blind;
            spy.Inner = store;
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, blind, store,
                Options.Create(new BlindExchangeOptions { Enabled = enabled, ParticipantPortalUrl = "https://exchange.driftbottle.org/exchange" }), new ConfigurationManager(), NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchCycleAsync(CancellationToken.None);
            Assert.Equal(expected, spy.DisabledCalls);
        }
        finally { directory.Delete(recursive: true); }
    }

    public class BlindRepositorySpy : DispatchProxy
    {
        public IBlindExchangeRepository Inner { get; set; } = null!;
        public int DisabledCalls { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IBlindExchangeRepository.CloseDisabledExchangesAsync)) DisabledCalls++;
            return targetMethod.Invoke(Inner, args);
        }
    }

    [Fact]
    public async Task Blind_review_copy_deletion_retries_after_telegram_failure()
    {
        var directory = Directory.CreateTempSubdirectory("drift-copy-dispatch-").FullName;
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow.AddMinutes(-3);
            await store.RecordReviewCopyAsync(Guid.NewGuid(), 101, 900, 123, now, ct);
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var stub = (TelegramClientStub)(object)telegram;
            stub.Failure = new InvalidOperationException("network");
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions()), new ConfigurationManager(), NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchBlindReviewCopyCleanupAsync(ct);
            Assert.Equal(1, stub.DeleteCalls);
            Assert.Empty(await store.GetDueReviewCopiesAsync(DateTimeOffset.UtcNow, ct));
            Assert.Single(await store.GetDueReviewCopiesAsync(DateTimeOffset.UtcNow.AddMinutes(6), ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Author_reply_notifications_count_only_delivered_and_recipient_openers()
    {
        var directory = Directory.CreateTempSubdirectory("drift-reply-metrics-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow.AddHours(-1);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "reply-metrics", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, ct);
            var incoming = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 102, ToUserId = 101, Content = "reply", CreatedAtUtc = now };
            var outgoing = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 101, ToUserId = 102, Content = "answer", CreatedAtUtc = now };
            await store.AddAsync(incoming, ct);
            await store.AddAsync(outgoing, ct);
            foreach (var delivery in await store.GetDueConversationDeliveriesAsync(now, 10, ct))
            {
                Assert.True(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
                await store.CompleteConversationDeliveryAsync(delivery.Id, now.AddSeconds(1), ct);
            }
            await store.RecordEventAsync(102, $"tr_n:{incoming.Id:N}", null, now.AddMinutes(1), ct);
            await store.RecordEventAsync(101, $"tr_n:{outgoing.Id:N}", null, now.AddMinutes(1), ct);
            await store.RecordEventAsync(101, $"tr_n:{incoming.Id:N}", null, now, ct);
            var before = await store.GetProductAnalyticsAsync(now.AddMinutes(2), ct);
            Assert.Equal(1, before.EngagementNotificationRecipients);
            Assert.Equal(0, before.EngagementTimelineOpeners);
            Assert.False(await store.RecordNotificationTimelineOpenAsync(102, $"tr_n:{incoming.Id:N}", now.AddMinutes(1), ct));
            Assert.True(await store.RecordNotificationTimelineOpenAsync(101, $"tr_n:{incoming.Id:N}", now.AddMinutes(1), ct));
            Assert.False(await store.RecordNotificationTimelineOpenAsync(101, $"tr_n:{incoming.Id:N}", now.AddMinutes(2), ct));
            var after = await store.GetProductAnalyticsAsync(now.AddMinutes(2), ct);
            Assert.Equal(1, after.EngagementTimelineOpeners);
            Assert.Equal(100, after.EngagementTimelineOpenRatePercent);
            var buttons = Bot.Telegram.TelegramButtons.IncomingAnonymousMessage(thread.Id, incoming.Id);
            var data = buttons.InlineKeyboard.SelectMany(row => row).Single(button => button.CallbackData?.StartsWith("timeline.open:") == true).CallbackData;
            Assert.Equal($"timeline.open:conversation:{incoming.Id:D}", data);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(data!) <= 64);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Failed_risk_alerts_can_be_paged_without_exposing_other_states()
    {
        var directory = Directory.CreateTempSubdirectory("drift-risk-pages-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 51; i++)
                await store.EnqueueAsync(100 + i, Guid.NewGuid(), "minor", 1, [900], now, ct);
            foreach (var alert in await store.GetDueAsync(now, 100, ct))
            {
                Assert.True(await store.TryClaimAsync(alert.Id, now, ct));
                await store.FailAsync(alert.Id, ct);
            }
            var first = await store.ListFailedRiskAlertsAsync(50, 0, ct);
            var second = await store.ListFailedRiskAlertsAsync(50, 50, ct);
            Assert.Equal(50, first.Count);
            Assert.Single(second);
            Assert.DoesNotContain(second[0], first);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Bottle_and_conversation_alerts_stop_after_five_attempts()
    {
        var directory = Directory.CreateTempSubdirectory("drift-risk-attempts-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "attempts", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, ct);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 102, ToUserId = 101, Content = "test", CreatedAtUtc = now };
            await store.AddAsync(message, ct);
            Assert.True(await store.AddConversationReportAsync(101, message.Id, "violence", now, ct, [900]));
            Assert.True(await store.AddReportAsync(103, 101, bottle.Id, now, ct, "minor", [900]));
            var conversation = Assert.Single(await store.GetDueConversationAlertsAsync(now, ct));
            var alert = Assert.Single(await store.GetDueAsync(now, 10, ct));
            for (var i = 0; i < 5; i++)
            {
                Assert.True(await store.TryClaimAsync(alert.Id, now, ct));
                Assert.True(await store.TryClaimConversationAlertAsync(conversation.Id, now, ct));
                await store.RetryAsync(alert.Id, now, ct);
                await store.RetryConversationAlertAsync(conversation.Id, now, ct);
                now = now.AddHours(2);
            }
            Assert.Empty(await store.GetDueAsync(now, 10, ct));
            Assert.Empty(await store.GetDueConversationAlertsAsync(now, ct));
            Assert.Equal(2, (await store.ListFailedRiskAlertsAsync(10, 0, ct)).Count);
            await store.BootstrapWebAdminAsync("operator", Application.Administration.WebAdminPasswords.Hash("a-long-test-password"), ct);
            var account = Assert.IsType<Application.Administration.WebAdminAccount>(await store.FindWebAdminAsync("operator", ct));
            Assert.True(await store.RequeueRiskAlertAsync("conversation", conversation.Id, [900], 1, account.Username, account.SecurityStamp, now, ct));
            Assert.True(await store.RequeueRiskAlertAsync("bottle", alert.Id, [900], 1, account.Username, account.SecurityStamp, now, ct));
            Assert.True(await store.TryClaimConversationAlertAsync(conversation.Id, now, ct));
            Assert.True(await store.TryClaimAsync(alert.Id, now, ct));
            await store.RetryConversationAlertAsync(conversation.Id, now, ct);
            await store.RetryAsync(alert.Id, now, ct);
            Assert.True(await store.ResolveConversationReportAsync(Assert.Single(await store.ListConversationReportsAsync(0, 10, ct)).Id, 900, false, now, ct));
            Assert.True(await store.ReviewReportAsync(bottle.Id, 101, 900, now, ct));
            Assert.Empty(await store.ListFailedRiskAlertsAsync(10, 0, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_risk_alert_stops_after_five_attempts_and_requires_authorized_requeue()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-alert-retry-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            Assert.True(await store.ReportAsync(id, 101, "minor", now, ct, [900]));
            var alert = Assert.Single(await store.GetDueRiskAlertsAsync(now, 10, ct));
            for (var i = 0; i < 5; i++)
            {
                Assert.True(await store.TryClaimRiskAlertAsync(alert.Id, now, ct));
                await store.RetryRiskAlertAsync(alert.Id, now, ct);
                now = now.AddMinutes(6);
            }
            Assert.Empty(await store.GetDueRiskAlertsAsync(now, 10, ct));
            Assert.False(await store.TryClaimRiskAlertAsync(alert.Id, now, ct));
            Assert.Equal(alert.Id, Assert.Single(await store.ListFailedRiskAlertsAsync(10, 0, ct)).Id);
            await store.BootstrapWebAdminAsync("operator", Application.Administration.WebAdminPasswords.Hash("a-long-test-password"), ct);
            var account = Assert.IsType<Application.Administration.WebAdminAccount>(await store.FindWebAdminAsync("operator", ct));
            Assert.False(await store.RequeueRiskAlertAsync("blind", alert.Id, [901], 1, account.Username, account.SecurityStamp, now, ct));
            Assert.True(await store.RequeueRiskAlertAsync("blind", alert.Id, [900], 1, account.Username, account.SecurityStamp, now, ct));
            Assert.True(await store.TryClaimRiskAlertAsync(alert.Id, now, ct));
            await store.RetryRiskAlertAsync(alert.Id, now, ct);
            now = now.AddMinutes(6);
            Assert.True(await store.TryClaimRiskAlertAsync(alert.Id, now, ct));
            await store.FailRiskAlertAsync(alert.Id, ct);
            var report = Assert.Single(await store.ListReportsAsync(10, ct));
            Assert.True(await store.ResolveReportAsync(report.Id, 900, now, ct, report.Reason));
            Assert.False(await store.RequeueRiskAlertAsync("blind", alert.Id, [900], 1, account.Username, account.SecurityStamp, now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Risk_alert_requeue_rejects_superseded_report_reason()
    {
        var directory = Directory.CreateTempSubdirectory("drift-risk-upgrade-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "upgrade", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            Assert.True(await store.AddReportAsync(102, 101, bottle.Id, now, ct, "minor", [900]));
            var old = Assert.Single(await store.GetDueAsync(now, 10, ct));
            Assert.True(await store.TryClaimAsync(old.Id, now, ct));
            await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString()))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE AdminReportAlertOutbox SET Reason='violence' WHERE Id=$id";
                cmd.Parameters.AddWithValue("$id", old.Id);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await store.CancelAsync(old.Id, [901], ct);
            Assert.Empty(await store.GetDueAsync(now.AddSeconds(1), 10, ct));
            await store.BootstrapWebAdminAsync("operator", Application.Administration.WebAdminPasswords.Hash("a-long-test-password"), ct);
            var account = (await store.FindWebAdminAsync("operator", ct))!;
            await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString()))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE AdminReportAlertOutbox SET Status='Failed' WHERE Id=$id";
                cmd.Parameters.AddWithValue("$id", old.Id);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Assert.False(await store.RequeueRiskAlertAsync("bottle", old.Id, [900], 1, account.Username, account.SecurityStamp, now.AddSeconds(1), ct));
            Assert.False(await store.CanDeliverAsync(old.Id, ct));
            Assert.Empty(await store.GetDueAsync(now.AddSeconds(1), 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Failed_risk_alert_requeue_requires_current_admin_and_is_audited()
    {
        var directory = Directory.CreateTempSubdirectory("drift-risk-requeue-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "requeue", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            Assert.True(await store.AddReportAsync(102, 101, bottle.Id, now, ct, "minor", [900]));
            var alert = Assert.Single(await store.GetDueAsync(now, 10, ct));
            Assert.True(await store.TryClaimAsync(alert.Id, now, ct));
            await store.FailAsync(alert.Id, ct);
            var hash = Application.Administration.WebAdminPasswords.Hash("a-long-test-password");
            await store.BootstrapWebAdminAsync("operator", hash, ct);
            var account = Assert.IsType<Application.Administration.WebAdminAccount>(await store.FindWebAdminAsync("operator", ct));
            Assert.False(await store.RequeueRiskAlertAsync("bottle", alert.Id, [901], 1, account.Username, account.SecurityStamp, now, ct));
            Assert.False(await store.RequeueRiskAlertAsync("bottle", alert.Id, [900], 1, account.Username, "expired", now, ct));
            Assert.False(await store.RequeueRiskAlertAsync("invalid", alert.Id, [900], 1, account.Username, account.SecurityStamp, now, ct));
            Assert.True(await store.RequeueRiskAlertAsync("bottle", alert.Id, [900], 1, account.Username, account.SecurityStamp, now, ct));
            Assert.False(await store.RequeueRiskAlertAsync("bottle", alert.Id, [900], 1, account.Username, account.SecurityStamp, now, ct));
            Assert.Single(await store.GetDueAsync(now, 10, ct));
            Assert.Empty(await store.ListFailedRiskAlertsAsync(10, 0, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Forbidden_severe_alerts_stop_retrying_but_remain_unhealthy_until_review()
    {
        var directory = Directory.CreateTempSubdirectory("drift-forbidden-risk-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "forbidden", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, ct);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 102, ToUserId = 101, Content = "test", CreatedAtUtc = now };
            await store.AddAsync(message, ct);
            Assert.True(await store.AddConversationReportAsync(101, message.Id, "violence", now, ct, [900]));
            Assert.True(await store.AddReportAsync(103, 101, bottle.Id, now, ct, "minor", [900]));
            await store.InviteAsync(900, 104, now, ct);
            await store.InviteAsync(900, 105, now, ct);
            await store.AcceptInviteAsync(104, "blind-own-photo-consent-v2", now, ct);
            var exchange = Assert.IsType<Guid>(await store.AcceptInviteAsync(105, "blind-own-photo-consent-v2", now, ct));
            Assert.True(await store.ReportAsync(exchange, 104, "consent", now, ct, [900]));
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var stub = (TelegramClientStub)(object)telegram;
            stub.Failure = new Telegram.Bot.Exceptions.ApiRequestException("Forbidden", 403);
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions()), Moderators(900), NullLogger<NotificationDispatcher>.Instance, telegram, conversationAlerts: store);
            await dispatcher.DispatchConversationRiskAlertsAsync(ct);
            await dispatcher.DispatchAdminReportAlertsAsync(ct);
            await dispatcher.DispatchBlindRiskAlertsAsync(ct);
            await dispatcher.DispatchConversationRiskAlertsAsync(ct);
            await dispatcher.DispatchAdminReportAlertsAsync(ct);
            await dispatcher.DispatchBlindRiskAlertsAsync(ct);
            Assert.Equal(3, stub.SendMessageCalls);
            Assert.Equal(3, await store.GetOverdueSevereReportAlertsAsync(now.AddDays(-1), ct));
            Assert.Equal(3, (await store.GetDashboardAsync(now, ct)).PendingSevereReportAlerts);
            Assert.True(await store.ResolveConversationReportAsync(Assert.Single(await store.ListConversationReportsAsync(0, 10, ct)).Id, 900, false, now, ct));
            Assert.True(await store.ReviewReportAsync(bottle.Id, 101, 900, now, ct));
            var blindReport = Assert.Single(await store.ListReportsAsync(10, ct));
            Assert.True(await store.ResolveReportAsync(blindReport.Id, 900, now, ct, blindReport.Reason));
            Assert.Equal(0, await store.GetOverdueSevereReportAlertsAsync(now.AddDays(1), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Conversation_risk_alert_retries_after_telegram_failure()
    {
        var directory = Directory.CreateTempSubdirectory("drift-risk-dispatch-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "risk", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, ct);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 102, ToUserId = 101, Content = "test", CreatedAtUtc = now };
            await store.AddAsync(message, ct);
            Assert.True(await store.AddConversationReportAsync(101, message.Id, "violence", now, ct, [900]));
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            ((TelegramClientStub)(object)telegram).Failure = new HttpRequestException("offline");
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions()), Moderators(900), NullLogger<NotificationDispatcher>.Instance, telegram, conversationAlerts: store);
            await dispatcher.DispatchConversationRiskAlertsAsync(ct);
            Assert.Equal(1, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            Assert.Empty(await store.GetDueConversationAlertsAsync(DateTimeOffset.UtcNow, ct));
            Assert.Single(await store.GetDueConversationAlertsAsync(DateTimeOffset.UtcNow.AddMinutes(6), ct));
            Assert.True(await store.ResolveConversationReportAsync(Assert.Single(await store.ListConversationReportsAsync(0, 10, ct)).Id, 900, false, now, ct));
            Assert.Empty(await store.GetDueConversationAlertsAsync(DateTimeOffset.UtcNow.AddMinutes(6), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Severe_alert_health_tracks_age_until_delivery_completes()
    {
        var directory = Directory.CreateTempSubdirectory("drift-severe-health-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.EnqueueAsync(101, Guid.NewGuid(), "minor", 1, [900], now, ct);
            Assert.Equal(0, await store.GetOverdueSevereReportAlertsAsync(now.AddSeconds(-1), ct));
            Assert.Equal(1, await store.GetOverdueSevereReportAlertsAsync(now, ct));
            var alert = Assert.Single(await store.GetDueAsync(now, 10, ct));
            Assert.True(await store.TryClaimAsync(alert.Id, now, ct));
            await store.RetryAsync(alert.Id, now, ct);
            Assert.Equal(1, await store.GetOverdueSevereReportAlertsAsync(now, ct));
            var later = now.AddMinutes(10);
            Assert.True(await store.TryClaimAsync(alert.Id, later, ct));
            await store.CompleteAsync(alert.Id, later, ct);
            Assert.Equal(0, await store.GetOverdueSevereReportAlertsAsync(later, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("ban")]
    [InlineData("block")]
    [InlineData("hold")]
    public async Task Claimed_story_notification_is_rechecked_after_access_changes(string change)
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-claim-ban-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var created = DateTimeOffset.UtcNow.AddDays(-8);
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-claim-ban", AuthorUserId = 101,
                Content = "start", CreatedAt = created, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(102, bottle.Id, created, ct);
            await store.AppendAsync(bottle.Id, 102, "next", created.AddMinutes(1), ct);
            await store.CloseExpiredAsync(now, ct);
            var notice = Assert.Single((await store.GetDueCompletionNotificationsAsync(now, 10, ct)).Where(n => n.RecipientUserId == 101));
            Assert.True(await store.TryClaimStoryNotificationAsync(notice.Id, now, ct));
            Assert.True(await store.CanDeliverStoryNotificationAsync(notice.Id, now, ct));
            if (change == "ban") await store.BanAsync(102, now.AddHours(1), "test", ct);
            else if (change == "block") await store.AddBlockAsync(101, 102, now, ct);
            else await store.SetModerationHoldAsync(bottle.Id, true, now, ct);
            Assert.False(await store.CanDeliverStoryNotificationAsync(notice.Id, now, ct));
            if (change is "hold" or "ban")
            {
                if (change == "hold") await store.SetModerationHoldAsync(bottle.Id, false, now, ct);
                else await store.UnbanAsync(102, ct);
                Assert.Contains(await store.GetDueCompletionNotificationsAsync(now.AddMinutes(3), 10, ct), n => n.Id == notice.Id);
            }
            else Assert.DoesNotContain(await store.GetDueCompletionNotificationsAsync(now.AddMinutes(3), 10, ct), n => n.Id == notice.Id);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Held_story_notifications_are_not_counted_as_overdue()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-health-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var created = DateTimeOffset.UtcNow.AddDays(-8);
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "held-story", AuthorUserId = 101, Content = "开头", CreatedAt = created, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(102, bottle.Id, created, ct);
            await store.CloseExpiredAsync(now, ct);
            Assert.Equal(1, await store.GetDueOutboxDeliveriesAsync(now, ct));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 102, "minor", now, ct));
            Assert.Equal(1, await store.GetPendingOutboxDeliveriesAsync(ct));
            Assert.Equal(0, await store.GetDueOutboxDeliveriesAsync(now, ct));
            Assert.Empty(await store.GetDueCompletionNotificationsAsync(now, 10, ct));
            var report = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ResolveSegmentReportAsync(report.Id, 900, false, now, ct));
            Assert.Equal(1, await store.GetDueOutboxDeliveriesAsync(now, ct));
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 102, "violence", now, ct));
            await store.RecordPickupAsync(103, bottle.Id, created, ct);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 103, "violence", now, ct));
            var second = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ResolveSegmentReportAsync(second.Id, 900, true, now, ct, second.Revision));
            var notification = Assert.Single(await store.GetDueCompletionNotificationsAsync(now, 10, ct));
            Assert.False(await store.TryClaimStoryNotificationAsync(notification.Id, now, ct));
            Assert.Equal(0, await store.GetDueOutboxDeliveriesAsync(now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Story_completion_forbidden_is_terminal_but_transient_failure_retries(bool forbidden)
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-delivery-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow.AddDays(-8);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-delivery", AuthorUserId = 101, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.CloseExpiredAsync(DateTimeOffset.UtcNow, ct);
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var stub = (TelegramClientStub)(object)telegram;
            stub.Failure = forbidden ? new Telegram.Bot.Exceptions.ApiRequestException("Forbidden", 403) : new HttpRequestException("offline");
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions()), new ConfigurationManager(), NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchStoryCompletionsAsync(ct);
            Assert.Equal(1, stub.SendMessageCalls);
            var future = await store.GetDueCompletionNotificationsAsync(DateTimeOffset.UtcNow.AddMinutes(6), 10, ct);
            Assert.Equal(forbidden ? 0 : 1, future.Count);
            await dispatcher.DispatchStoryCompletionsAsync(ct);
            Assert.Equal(1, stub.SendMessageCalls);
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT Status FROM StoryCompletionOutbox";
            Assert.Equal(forbidden ? "Failed" : "Pending", await cmd.ExecuteScalarAsync(ct));
            Assert.Equal(forbidden ? 1 : 0, (await store.GetDashboardAsync(DateTimeOffset.UtcNow, ct)).FailedStoryDeliveries);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Forbidden_engagement_notification_is_cancelled_but_network_failure_retries()
    {
        foreach (var forbidden in new[] { true, false })
        {
            var directory = Directory.CreateTempSubdirectory("drift-engagement-failure-");
            try
            {
                var connection = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
                var store = new SqliteStore(connection);
                await store.InitializeAsync();
                var bottleId = Guid.NewGuid();
                await store.AddAsync(new Bottle { Id = bottleId, BottleNo = "engagement", AuthorUserId = 101,
                    Content = "test", CreatedAt = DateTimeOffset.Parse("2000-01-01T00:00:00Z") }, CancellationToken.None);
                await using (var db = new SqliteConnection(connection))
                {
                    await db.OpenAsync();
                    await using var cmd = db.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO BottleEvents(BottleId,AuthorUserId,ActorUserId,EventType,ActorAlias,OccurredAtUtc)
                        VALUES($b,101,102,'pickup','anon','2000-01-01T00:01:00.0000000+00:00');
                        INSERT INTO NotificationOutbox(RecipientUserId,NotificationType,BucketStartUtc,AvailableAtUtc)
                        VALUES(101,'engagement','2000-01-01T00:00:00.0000000+00:00','2000-01-01T00:30:00.0000000+00:00');
                        """;
                    cmd.Parameters.AddWithValue("$b", bottleId.ToString("D"));
                    await cmd.ExecuteNonQueryAsync();
                }
                var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
                var stub = (TelegramClientStub)(object)telegram;
                stub.Failure = forbidden ? new Telegram.Bot.Exceptions.ApiRequestException("Forbidden", 403) : new HttpRequestException("offline");
                var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()),
                    store, store, store, Options.Create(new BlindExchangeOptions()), new ConfigurationManager(),
                    NullLogger<NotificationDispatcher>.Instance, telegram);
                await dispatcher.DispatchDueAsync(CancellationToken.None);
                Assert.Equal(1, stub.SendMessageCalls);
                Assert.Equal(forbidden ? 0 : 1, (await store.GetDueNotificationsAsync(DateTimeOffset.UtcNow.AddMinutes(2), 10, CancellationToken.None)).Count);
                await using var check = new SqliteConnection(connection);
                await check.OpenAsync();
                await using var query = check.CreateCommand();
                query.CommandText = "SELECT Status FROM NotificationOutbox";
                Assert.Equal(forbidden ? "Cancelled" : "Pending", await query.ExecuteScalarAsync());
            }
            finally { directory.Delete(recursive: true); }
        }
    }

    [Fact]
    public async Task Held_engagement_waits_for_review_before_notification()
    {
        var directory = Directory.CreateTempSubdirectory("drift-engagement-hold-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "held", AuthorUserId = 101, Content = "test", CreatedAt = now.AddHours(-2) };
            await store.AddAsync(bottle, ct);
            await store.RecordBottleEventAsync(102, bottle.Id, "pickup", now.AddHours(-1), ct);
            await store.SetModerationHoldAsync(bottle.Id, true, now, ct);
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()),
                store, store, store, Options.Create(new BlindExchangeOptions()), new ConfigurationManager(),
                NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchDueAsync(ct);
            Assert.Equal(0, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            Assert.Single(await store.GetDueNotificationsAsync(now.AddMinutes(10), 10, ct));
            await store.SetModerationHoldAsync(bottle.Id, false, now, ct);
            Assert.Equal(new Application.Administration.EngagementSummary(1, 0),
                await store.GetEngagementSummaryAsync(101, now.AddHours(-2), now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Empty_engagement_summary_is_cancelled_not_counted_as_sent()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-empty-engagement-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO NotificationOutbox(RecipientUserId,NotificationType,BucketStartUtc,AvailableAtUtc) VALUES(101,'engagement','2000-01-01T00:00:00.0000000+00:00','2000-01-01T00:30:00.0000000+00:00')";
                await cmd.ExecuteNonQueryAsync();
            }
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()),
                store, store, store, Options.Create(new BlindExchangeOptions()), new ConfigurationManager(),
                NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchDueAsync(CancellationToken.None);
            Assert.Equal(0, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            Assert.Equal(0, (await store.GetProductAnalyticsAsync(DateTimeOffset.UtcNow, CancellationToken.None)).EngagementNotificationRecipients);
            await using var check = new SqliteConnection(connection);
            await check.OpenAsync();
            await using var query = check.CreateCommand();
            query.CommandText = "SELECT COUNT(*) FROM NotificationOutbox WHERE Status='Cancelled' AND SentAtUtc IS NULL";
            Assert.Equal(1L, await query.ExecuteScalarAsync());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Feedback_retry_limit_survives_restart_and_expired_leases()
    {
        var directory = Directory.CreateTempSubdirectory("drift-feedback-attempts-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var now = DateTimeOffset.UtcNow;
            await store.AddFeedbackAsync(17, "建议", "test", now, ct, [90]);
            var notice = Assert.Single(await store.GetDueFeedbackNotificationsAsync(now, 10, ct));
            for (var i = 0; i < 5; i++)
            {
                store = new SqliteStore(connection);
                Assert.True(await store.TryClaimFeedbackNotificationAsync(notice.Id, now, ct));
                if (i < 4)
                    await store.RetryFeedbackNotificationAsync(notice.Id, now, ct);
                now = now.AddMinutes(11);
            }
            Assert.False(await store.TryClaimFeedbackNotificationAsync(notice.Id, now, ct));
            Assert.Empty(await store.GetDueFeedbackNotificationsAsync(now.AddDays(1), 10, ct));
            Assert.Equal(1, (await store.GetDashboardAsync(now, ct)).FailedFeedbackNotifications);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Feedback_queue_keeps_later_items_and_skips_resolved_items()
    {
        var dir = Directory.CreateTempSubdirectory("drift-feedback-queue-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var first = await store.AddFeedbackAsync(11, "建议", "一", now, ct, [90]);
            var second = await store.AddFeedbackAsync(12, "建议", "二", now, ct, [90]);
            var third = await store.AddFeedbackAsync(13, "建议", "三", now, ct, [90]);
            var due = Assert.Single(await store.GetDueFeedbackNotificationsAsync(now, 10, ct));
            Assert.Equal(first, due.FeedbackId);
            Assert.True(await store.ResolveFeedbackWithAuditAsync(first, 90, now, ct));
            var next = Assert.Single(await store.GetDueFeedbackNotificationsAsync(now, 10, ct));
            Assert.Equal(second, next.FeedbackId);
            Assert.True(await store.TryClaimFeedbackNotificationAsync(next.Id, now, ct));
            await store.CompleteFeedbackNotificationAsync(next.Id, ct);
            Assert.Empty(await store.GetDueFeedbackNotificationsAsync(now, 10, ct));
            var last = Assert.Single(await store.GetDueFeedbackNotificationsAsync(now.AddMinutes(2), 10, ct));
            Assert.Equal(third, last.FeedbackId);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Feedback_backlog_claims_are_spaced_per_admin()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-feedback-spacing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow.AddMinutes(-2);
            await store.AddFeedbackAsync(11, "建议", "一", now, ct, [90, 91]);
            await store.AddFeedbackAsync(12, "建议", "二", now, ct, [90, 91]);
            var due = await store.GetDueFeedbackNotificationsAsync(now.AddMinutes(2), 10, ct);
            Assert.Equal(2, due.Count);
            var first = due.First(x => x.AdminUserId == 90);
            Assert.True(await store.TryClaimFeedbackNotificationAsync(first.Id, now.AddMinutes(2), ct));
            Assert.True(await store.TryClaimFeedbackNotificationAsync(due.First(x => x.AdminUserId == 91).Id, now.AddMinutes(2), ct));
            await store.CompleteFeedbackNotificationAsync(first.Id, ct);
            await store.CompleteFeedbackNotificationAsync(due.First(x => x.AdminUserId == 91).Id, ct);
            await store.AddFeedbackAsync(13, "建议", "三", DateTimeOffset.UtcNow, ct, [90]);
            Assert.Empty(await store.GetDueFeedbackNotificationsAsync(DateTimeOffset.UtcNow, 10, ct));
            var next = await store.GetDueFeedbackNotificationsAsync(DateTimeOffset.UtcNow.AddMinutes(2), 10, ct);
            Assert.Equal(2, next.Count);
            var second = next.Single(n => n.AdminUserId == 90);
            Assert.False(await store.TryClaimFeedbackNotificationAsync(second.Id, DateTimeOffset.UtcNow, ct));
            Assert.True(await store.TryClaimFeedbackNotificationAsync(second.Id, DateTimeOffset.UtcNow.AddMinutes(2), ct));
            await store.CompleteFeedbackNotificationAsync(second.Id, ct);
            var remaining = await store.GetDueFeedbackNotificationsAsync(DateTimeOffset.UtcNow.AddMinutes(2), 10, ct);
            Assert.Contains(remaining, n => n.AdminUserId == 91);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
    [Fact]
    public async Task Stale_or_unsubscribed_night_reminders_are_cancelled_not_marked_sent()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var open = new DateTimeOffset(2026, 12, 25, 15, 30, 0, TimeSpan.Zero);
            var night = new NightSeaService(store, new FixedNightClock(open));
        await night.ConfirmAgeForTestAsync(101, ct);
            await night.ToggleReminderSubscriptionAsync(101, ct);
            var cycle = NightSeaPolicy.CycleDate(open);
            await store.EnqueueOpenRemindersAsync(cycle.AddDays(-1), open, ct);
            Assert.Empty(await store.GetDueNotificationsAsync(open, 10, ct));
            await store.EnqueueOpenRemindersAsync(cycle, open, ct);
            await using (var dueDb = new SqliteConnection(connection))
            {
                await dueDb.OpenAsync(ct);
                await using var dueCmd = dueDb.CreateCommand();
                dueCmd.CommandText = "UPDATE NotificationOutbox SET AvailableAtUtc='2000-01-01T00:00:00.0000000+00:00'";
                await dueCmd.ExecuteNonQueryAsync(ct);
            }
            await night.ToggleReminderSubscriptionAsync(101, ct);
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var dispatcher = new NotificationDispatcher(store, store, night, store, store, store,
                Options.Create(new BlindExchangeOptions()), new ConfigurationManager(), NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchDueAsync(ct);
            Assert.Equal(0, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM NotificationOutbox WHERE Status='Cancelled' AND SentAtUtc IS NULL";
            Assert.Equal(1L, await cmd.ExecuteScalarAsync(ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class FixedNightClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    [Fact]
    public async Task Forbidden_feedback_notification_is_not_retried_and_feedback_remains()
    {
        var directory = Directory.CreateTempSubdirectory("drift-feedback-forbidden-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.AddFeedbackAsync(17, "建议", "测试反馈", DateTimeOffset.UtcNow.AddMinutes(-1), ct, [90]);
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var stub = (TelegramClientStub)(object)telegram;
            stub.Failure = new Telegram.Bot.Exceptions.ApiRequestException("Forbidden", 403);
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()),
                store, store, store, Options.Create(new BlindExchangeOptions()), Moderators(90),
                NullLogger<NotificationDispatcher>.Instance, telegram, store);
            await dispatcher.DispatchFeedbackAsync(ct);
            await dispatcher.DispatchFeedbackAsync(ct);
            Assert.Equal(1, stub.SendMessageCalls);
            Assert.Empty(await store.GetDueFeedbackNotificationsAsync(DateTimeOffset.UtcNow.AddDays(1), 10, ct));
            Assert.Equal(0, await store.GetPendingOutboxDeliveriesAsync(ct));
            Assert.Equal(1, (await store.GetDashboardAsync(DateTimeOffset.UtcNow, ct)).FailedFeedbackNotifications);
            Assert.Single(await store.ListFeedbackAsync(0, 10, true, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Failed_feedback_notification_remains_available_for_retry()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-feedback-dispatch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "feedback.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            await store.AddFeedbackAsync(17, "建议", "测试反馈", DateTimeOffset.UtcNow.AddMinutes(-1), CancellationToken.None, [90]);
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()),
                store, store, store, Options.Create(new BlindExchangeOptions()), Moderators(90),
                NullLogger<NotificationDispatcher>.Instance, telegram, store);
            await dispatcher.DispatchFeedbackAsync(CancellationToken.None);
            Assert.Equal(1, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            Assert.Empty(await store.GetDueFeedbackNotificationsAsync(DateTimeOffset.UtcNow.AddMinutes(1), 10, CancellationToken.None));
            Assert.Single(await store.GetDueFeedbackNotificationsAsync(DateTimeOffset.UtcNow.AddMinutes(6), 10, CancellationToken.None));
            Assert.Equal(1, await store.GetPendingOutboxDeliveriesAsync(CancellationToken.None));
            Assert.Equal(1, await store.GetDueOutboxDeliveriesAsync(DateTimeOffset.UtcNow.AddMinutes(6), CancellationToken.None));
            Assert.Single(await store.ListFeedbackAsync(0, 10, true, CancellationToken.None));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Failed_expiry_batch_does_not_starve_severe_report_alerts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-dispatch-isolation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow.AddMinutes(-1);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "dispatch-isolation", AuthorUserId = 18, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, CancellationToken.None);
            Assert.True(await store.AddReportAsync(17, 18, bottle.Id, now, CancellationToken.None, "violence", [90]));
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "DROP TABLE BlindExchanges";
                await cmd.ExecuteNonQueryAsync();
            }
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()),
                store, store, store, Options.Create(new BlindExchangeOptions { Enabled = false }),
                Moderators(90), NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchCycleAsync(CancellationToken.None);
            Assert.Equal(1, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            Assert.Single(await store.GetDueAsync(DateTimeOffset.UtcNow.AddMinutes(1), 10, CancellationToken.None));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_reveal_sends_portal_notice_without_photo()
    {
        var directory = Directory.CreateTempSubdirectory("drift-protected-blind-").FullName;
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "blind.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow.AddMinutes(-1);
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now.AddSeconds(1), ct);
            Assert.Null(await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now.AddSeconds(2), ct));
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now.AddSeconds(3), ct));
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now.AddSeconds(4), ct);
            await store.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), now.AddSeconds(5), ct);
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 101, true, now.AddSeconds(6), ct));
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 102, true, now.AddSeconds(7), ct));
            Assert.True(await store.ConfirmRevealAsync(101, id, now.AddSeconds(8), ct));
            Assert.True(await store.ConfirmRevealAsync(102, id, now.AddSeconds(9), ct));
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var stub = (TelegramClientStub)(object)telegram;
            stub.Succeed = true;
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()),
                store, store, store, Options.Create(new BlindExchangeOptions { Enabled = true, ParticipantPortalUrl = "https://exchange.driftbottle.org/exchange" }),
                new ConfigurationManager(), NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchBlindExchangeDeliveriesAsync(ct);
            Assert.Equal(0, stub.ProtectedPhotoRequests);
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM BlindExchangeOutbox WHERE Status='PortalNotified'";
            Assert.Equal(2L, await cmd.ExecuteScalarAsync(ct));
            Assert.Empty(await store.GetDueDeliveriesAsync(DateTimeOffset.UtcNow, 10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Disabled_blind_exchange_does_not_deliver_or_discard_reveal_queue()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-dispatch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "blind.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow.AddMinutes(-1);
            await store.InviteAsync(900, 101, now, CancellationToken.None);
            await store.InviteAsync(900, 102, now.AddSeconds(1), CancellationToken.None);
            Assert.Null(await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now.AddSeconds(2), CancellationToken.None));
            var exchangeId = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now.AddSeconds(3), CancellationToken.None));
            await store.SubmitPhotoAsync(exchangeId, 101, "safe-a", new string('A', 64), now.AddSeconds(4), CancellationToken.None);
            await store.SubmitPhotoAsync(exchangeId, 102, "safe-b", new string('B', 64), now.AddSeconds(5), CancellationToken.None);
            Assert.True(await store.ApproveTestPhotoAsync(900, exchangeId, 101, true, now.AddSeconds(6), CancellationToken.None));
            Assert.True(await store.ApproveTestPhotoAsync(900, exchangeId, 102, true, now.AddSeconds(7), CancellationToken.None));
            Assert.True(await store.ConfirmRevealAsync(101, exchangeId, now.AddSeconds(8), CancellationToken.None));
            Assert.True(await store.ConfirmRevealAsync(102, exchangeId, now.AddSeconds(9), CancellationToken.None));

            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var dispatcher = new NotificationDispatcher(
                store,
                store,
                new NightSeaService(store, new SystemClock()),
                store,
                store,
                store,
                Options.Create(new BlindExchangeOptions { Enabled = false }),
                new ConfigurationManager(),
                NullLogger<NotificationDispatcher>.Instance,
                telegram);
            await dispatcher.DispatchBlindExchangeDeliveriesAsync(CancellationToken.None);

            Assert.Equal(0, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            Assert.Equal(2, (await store.GetDueDeliveriesAsync(DateTimeOffset.UtcNow.AddMinutes(1), 10, CancellationToken.None)).Count);

            await store.CloseExpiredExchangesAsync(now.AddHours(49), CancellationToken.None);
            Assert.Empty(await store.GetDueDeliveriesAsync(now.AddHours(49), 10, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Failed_severe_report_delivery_stays_queued_for_retry()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-alert-dispatch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "alerts.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow.AddMinutes(-1);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "alert-retry", AuthorUserId = 18, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, CancellationToken.None);
            Assert.True(await store.AddReportAsync(17, 18, bottle.Id, now, CancellationToken.None, "violence", [90]));
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var dispatcher = new NotificationDispatcher(
                store,
                store,
                new NightSeaService(store, new SystemClock()),
                store,
                store,
                store,
                Options.Create(new BlindExchangeOptions { Enabled = true, ParticipantPortalUrl = "https://exchange.driftbottle.org/exchange" }),
                Moderators(90),
                NullLogger<NotificationDispatcher>.Instance,
                telegram);

            await dispatcher.DispatchAdminReportAlertsAsync(CancellationToken.None);

            var dashboard = await store.GetDashboardAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal(1, dashboard.PendingSevereReportAlerts);
            Assert.Single(await store.GetDueAsync(DateTimeOffset.UtcNow.AddMinutes(1), 10, CancellationToken.None));
            Assert.Equal(1, ((TelegramClientStub)(object)telegram).SendMessageCalls);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Anonymous_dispatch_does_not_send_when_blocked_after_claim()
    {
        var directory = Directory.CreateTempSubdirectory("drift-reply-race-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "reply.db"), Pooling = false
            }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "race", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, ct);
            await store.AddAsync(new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id,
                FromUserId = 102, ToUserId = 101, Content = "private", CreatedAtUtc = now }, ct);
            var racing = new ClaimRaceRepository(store, () => store.AddBlockAsync(101, 102, now, ct));
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            ((TelegramClientStub)(object)telegram).Succeed = true;
            var dispatcher = new NotificationDispatcher(store, racing, new NightSeaService(store, new SystemClock()),
                store, store, store, Options.Create(new BlindExchangeOptions()), new ConfigurationManager(),
                NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchConversationDeliveriesAsync(ct);
            Assert.True(racing.BlockApplied);
            Assert.Equal(0, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            Assert.Empty(await store.GetDueConversationDeliveriesAsync(now.AddHours(1), 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class ClaimRaceRepository(SqliteStore store, Func<Task<bool>> afterClaim) : IConversationDeliveryRepository
    {
        public bool BlockApplied { get; private set; }
        public Task<IReadOnlyList<ConversationDelivery>> GetDueConversationDeliveriesAsync(DateTimeOffset now, int take, CancellationToken ct)
            => store.GetDueConversationDeliveriesAsync(now, take, ct);
        public async Task<bool> TryClaimConversationDeliveryAsync(long id, DateTimeOffset now, CancellationToken ct)
        {
            var claimed = await store.TryClaimConversationDeliveryAsync(id, now, ct);
            if (claimed) BlockApplied = await afterClaim();
            return claimed;
        }
        public Task<bool> CanDeliverConversationAsync(long id, DateTimeOffset now, CancellationToken ct)
            => store.CanDeliverConversationAsync(id, now, ct);
        public Task CompleteConversationDeliveryAsync(long id, DateTimeOffset now, CancellationToken ct)
            => store.CompleteConversationDeliveryAsync(id, now, ct);
        public Task RetryConversationDeliveryAsync(long id, DateTimeOffset now, CancellationToken ct)
            => store.RetryConversationDeliveryAsync(id, now, ct);
        public Task FailConversationDeliveryAsync(long id, CancellationToken ct) => store.FailConversationDeliveryAsync(id, ct);
    }

    [Fact]
    public async Task Failed_anonymous_reply_delivery_is_retried_and_blocked_reply_is_cancelled()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-reply-delivery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "reply.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "20261230-reply01", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, CancellationToken.None);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, CancellationToken.None);
            var first = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 102, ToUserId = 101, Content = "首次投递", CreatedAtUtc = now };
            await store.AddAsync(first, CancellationToken.None);

            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var dispatcher = new NotificationDispatcher(
                store,
                store,
                new NightSeaService(store, new SystemClock()),
                store,
                store,
                store,
                Options.Create(new BlindExchangeOptions { Enabled = false }),
                new ConfigurationManager(),
                NullLogger<NotificationDispatcher>.Instance,
                telegram);

            await dispatcher.DispatchConversationDeliveriesAsync(CancellationToken.None);

            Assert.Equal(1, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            Assert.True(((TelegramClientStub)(object)telegram).LastLinkPreviewDisabled);
            Assert.Single(await store.GetDueConversationDeliveriesAsync(DateTimeOffset.UtcNow.AddMinutes(10), 10, CancellationToken.None));
            Assert.Equal(1, (await store.GetDashboardAsync(DateTimeOffset.UtcNow, CancellationToken.None)).PendingOutboxDeliveries);
            Assert.Equal(1, await store.GetPendingOutboxDeliveriesAsync(CancellationToken.None));
            Assert.Equal(0, await store.GetDueOutboxDeliveriesAsync(DateTimeOffset.UtcNow, CancellationToken.None));
            Assert.Equal(1, await store.GetDueOutboxDeliveriesAsync(DateTimeOffset.UtcNow.AddMinutes(10), CancellationToken.None));
            Assert.Equal(0, await store.GetDueOutboxDeliveriesAsync(now.AddMinutes(-1), CancellationToken.None));

            var second = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 102, ToUserId = 101, Content = "拉黑后不应投递", CreatedAtUtc = now.AddSeconds(1) };
            await store.AddAsync(second, CancellationToken.None);
            Assert.True(await store.AddBlockAsync(101, 102, DateTimeOffset.UtcNow, CancellationToken.None));
            await dispatcher.DispatchConversationDeliveriesAsync(CancellationToken.None);

            Assert.Equal(1, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            var pending = await store.GetDueConversationDeliveriesAsync(DateTimeOffset.UtcNow.AddMinutes(10), 10, CancellationToken.None);
            Assert.Equal(2, pending.Count);
            Assert.Equal(2, (await store.GetDashboardAsync(DateTimeOffset.UtcNow, CancellationToken.None)).PendingOutboxDeliveries);
            foreach (var delivery in pending)
                Assert.False(await store.TryClaimConversationDeliveryAsync(delivery.Id, DateTimeOffset.UtcNow.AddMinutes(10), CancellationToken.None));
            Assert.Empty(await store.GetDueConversationDeliveriesAsync(DateTimeOffset.UtcNow.AddMinutes(10), 10, CancellationToken.None));
            Assert.Equal(0, (await store.GetDashboardAsync(DateTimeOffset.UtcNow, CancellationToken.None)).PendingOutboxDeliveries);
            Assert.Equal(0, await store.GetPendingOutboxDeliveriesAsync(CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Forbidden_anonymous_delivery_is_terminal_but_message_is_retained()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-forbidden-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "forbidden", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, CancellationToken.None);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, CancellationToken.None);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 102, ToUserId = 101, Content = "reply", CreatedAtUtc = now };
            await store.AddAsync(message, CancellationToken.None);
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            ((TelegramClientStub)(object)telegram).Failure = new Telegram.Bot.Exceptions.ApiRequestException("Forbidden", 403);
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions()), new ConfigurationManager(), NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchConversationDeliveriesAsync(CancellationToken.None);
            await dispatcher.DispatchConversationDeliveriesAsync(CancellationToken.None);
            Assert.Equal(1, ((TelegramClientStub)(object)telegram).SendMessageCalls);
            Assert.Empty(await store.GetDueConversationDeliveriesAsync(now.AddDays(1), 10, CancellationToken.None));
            Assert.Equal(1, (await store.GetDashboardAsync(now, CancellationToken.None)).FailedConversationDeliveries);
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM Messages WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", message.Id.ToString("D"));
            Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Local_story_expiry_continues_when_cooldown_storage_is_unavailable()
    {
        var directory = Directory.CreateTempSubdirectory("drift-expiry-cooldown-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "expired-story", AuthorUserId = 101,
                Content = "opening", CreatedAt = DateTimeOffset.UtcNow.AddDays(-8), IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE TelegramDeliveryCooldown";
            await cmd.ExecuteNonQueryAsync(ct);
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions()), new ConfigurationManager(), NullLogger<NotificationDispatcher>.Instance,
                DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>());
            await dispatcher.DispatchCycleAsync(ct);
            cmd.CommandText = "SELECT IsClosed FROM StoryBottles WHERE BottleId=$id";
            cmd.Parameters.AddWithValue("$id", bottle.Id.ToString());
            Assert.Equal(1L, await cmd.ExecuteScalarAsync(ct));
            cmd.CommandText = "SELECT COUNT(*) FROM StoryCompletionOutbox WHERE StoryId=$id AND Status='Pending'";
            Assert.Equal(1L, await cmd.ExecuteScalarAsync(ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Rate_limit_pauses_other_deliveries_and_preserves_pending_messages()
    {
        var directory = Directory.CreateTempSubdirectory("drift-rate-limit-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "limited", AuthorUserId = 101, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, ct);
            for (var i = 0; i < 2; i++)
                await store.AddAsync(new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id,
                    FromUserId = 102, ToUserId = 101, Content = "reply", CreatedAtUtc = now }, ct);
            var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
            var stub = (TelegramClientStub)(object)telegram;
            stub.Failure = new Telegram.Bot.Exceptions.ApiRequestException("Too many requests", 429,
                new ResponseParameters { RetryAfter = 600 });
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions()), new ConfigurationManager(), NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchCycleAsync(ct);
            await dispatcher.DispatchCycleAsync(ct);
            var restartedStore = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var restarted = new NotificationDispatcher(restartedStore, restartedStore, new NightSeaService(restartedStore, new SystemClock()),
                restartedStore, restartedStore, restartedStore, Options.Create(new BlindExchangeOptions()),
                new ConfigurationManager(), NullLogger<NotificationDispatcher>.Instance, telegram);
            await restarted.DispatchCycleAsync(ct);
            Assert.Equal(1, stub.SendMessageCalls);
            Assert.True(await restartedStore.GetTelegramDeliveryCooldownAsync(ct) > now.AddSeconds(590));
            Assert.Single(await store.GetDueConversationDeliveriesAsync(now.AddMinutes(6), 10, ct));
            Assert.Equal(2, (await store.GetDueConversationDeliveriesAsync(now.AddMinutes(16), 10, ct)).Count);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Shared_telegram_cooldown_never_moves_backwards()
    {
        var directory = Directory.CreateTempSubdirectory("drift-cooldown-");
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var first = new SqliteStore(connection);
            var second = new SqliteStore(connection);
            await first.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            Assert.Null(await second.GetTelegramDeliveryCooldownAsync(ct));
            await Task.WhenAll(first.ExtendTelegramDeliveryCooldownAsync(now.AddMinutes(10), ct),
                second.ExtendTelegramDeliveryCooldownAsync(now.AddMinutes(2), ct));
            Assert.Equal(now.AddMinutes(10), await second.GetTelegramDeliveryCooldownAsync(ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    public class TelegramClientStub : DispatchProxy
    {
        public int DeleteCalls { get; private set; }
        public int SendMessageCalls { get; private set; }
        public int ProtectedPhotoRequests { get; private set; }
        public bool? LastLinkPreviewDisabled { get; private set; }
        public bool Succeed { get; set; }
        public Exception? Failure { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var sendRequest = args?.FirstOrDefault(arg => arg?.GetType().Name == "SendMessageRequest");
            if (sendRequest is not null)
            {
                var options = sendRequest.GetType().GetProperty("LinkPreviewOptions")?.GetValue(sendRequest);
                LastLinkPreviewDisabled = options?.GetType().GetProperty("IsDisabled")?.GetValue(options) as bool?;
            }
            if (targetMethod?.Name == "SendRequest" && args?.Any(arg => arg?.GetType().Name == "DeleteMessageRequest") == true)
            {
                DeleteCalls++;
                return Failure is null ? Task.FromResult(true) : Task.FromException<bool>(Failure);
            }
            var photoRequest = args?.FirstOrDefault(arg => arg?.GetType().Name == "SendDocumentRequest");
            if (photoRequest?.GetType().GetProperty("ProtectContent")?.GetValue(photoRequest) is true)
                ProtectedPhotoRequests++;
            if (Succeed && targetMethod?.ReturnType == typeof(Task<Message>))
            {
                SendMessageCalls++;
                return Task.FromResult(new Message());
            }
            if (targetMethod?.Name is "SendMessage" or "SendRequest")
            {
                SendMessageCalls++;
                if (targetMethod.ReturnType.IsGenericType && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
                {
                    var resultType = targetMethod.ReturnType.GetGenericArguments()[0];
                    var fromException = typeof(Task).GetMethods()
                        .Single(method => method.Name == nameof(Task.FromException) && method.IsGenericMethod && method.GetParameters().Length == 1)
                        .MakeGenericMethod(resultType);
                    return fromException.Invoke(null, [Failure ?? new InvalidOperationException("simulated Telegram failure")]);
                }
                return Task.FromException<Message>(Failure ?? new InvalidOperationException("simulated Telegram failure"));
            }
            if (targetMethod?.ReturnType == typeof(Task)) return Task.CompletedTask;
            return null;
        }
    }
}
