using Application.Administration;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class WebAdminAccountsTests
{
    [Fact]
    public async Task Night_reminder_requeue_requires_current_cycle_and_consent()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-requeue-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            await store.BootstrapWebAdminAsync("admin", WebAdminPasswords.Hash("test-admin-password"), ct);
            var admin = (await store.FindWebAdminAsync("admin", ct))!;
            var open = new DateTimeOffset(2026, 7, 1, 15, 30, 0, TimeSpan.Zero);
            var challenge = await store.CreateAgeChallengeAsync(10, open, ct);
            Assert.True(await store.ConfirmAgeChallengeAsync(10, challenge, open, ct));
            await store.SetReminderSubscriptionAsync(10, true, open, ct);
            await store.EnqueueOpenRemindersAsync(Application.NightSea.NightSeaPolicy.CycleDate(open), open, ct);
            var notice = Assert.Single(await store.GetDueNotificationsAsync(open, 10, ct));
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE NotificationOutbox SET Status='Failed' WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", notice.Id);
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.False(await store.RecoverActivityNoticeAsync(notice.Id, false, 1, "admin", admin.SecurityStamp, open.AddDays(1), ct));
            await store.SetReminderSubscriptionAsync(10, false, open, ct);
            Assert.False(await store.RecoverActivityNoticeAsync(notice.Id, false, 1, "admin", admin.SecurityStamp, open, ct));
            await store.SetReminderSubscriptionAsync(10, true, open, ct);
            // Subscription changes may cancel the notice, so restore the failed fixture.
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.True(await store.RecoverActivityNoticeAsync(notice.Id, false, 1, "admin", admin.SecurityStamp, open, ct));
            await cmd.ExecuteNonQueryAsync(ct);
            await store.RevokeAdultAsync(10, open, ct);
            Assert.False(await store.RecoverActivityNoticeAsync(notice.Id, false, 1, "admin", admin.SecurityStamp, open, ct));
            Assert.True(await store.RecoverActivityNoticeAsync(notice.Id, true, 1, "admin", admin.SecurityStamp, open, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Activity_notice_deferral_does_not_exhaust_delivery_retries()
    {
        var directory = Directory.CreateTempSubdirectory("drift-activity-notice-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            await store.BootstrapWebAdminAsync("admin", WebAdminPasswords.Hash("test-admin-password"), ct);
            var admin = (await store.FindWebAdminAsync("admin", ct))!;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Domain.Bottles.Bottle { Id = Guid.NewGuid(), BottleNo = "activity", AuthorUserId = 10, Content = "start", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            await store.RecordBottleEventAsync(20, bottle.Id, "pickup", now, ct);
            now = now.AddHours(1);
            var notice = Assert.Single(await store.GetDueNotificationsAsync(now, 10, ct));
            Assert.True(await store.TryClaimNotificationAsync(notice.Id, now, ct));
            await store.DeferNotificationAsync(notice.Id, now, ct);
            now = now.AddMinutes(5);
            for (var i = 0; i < 5; i++)
            {
                Assert.True(await store.TryClaimNotificationAsync(notice.Id, now, ct));
                await store.RetryNotificationAsync(notice.Id, now, ct);
                now = now.AddHours(1);
            }
            Assert.Empty(await store.GetDueNotificationsAsync(now, 10, ct));
            Assert.Equal(1, await store.GetFailedNotificationDeliveriesAsync(ct));
            Assert.Single(await store.ListFailedActivityNoticesAsync(51, 0, ct));
            Assert.False(await store.RecoverActivityNoticeAsync(notice.Id, false, 1, "admin", "stale", now, ct));
            Assert.True(await store.RecoverActivityNoticeAsync(notice.Id, false, 1, "admin", admin.SecurityStamp, now, ct));
            Assert.False(await store.RecoverActivityNoticeAsync(notice.Id, true, 1, "admin", admin.SecurityStamp, now, ct));
            Assert.Single(await store.GetDueNotificationsAsync(now, 10, ct));
            Assert.Contains(await store.ListAuditAsync(20, ct), a => a.Action == "activity.notice.requeue");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Failed_notice_dismissal_requires_current_admin_and_is_audited()
    {
        var directory = Directory.CreateTempSubdirectory("drift-notice-dismiss-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            await store.BootstrapWebAdminAsync("admin", WebAdminPasswords.Hash("test-admin-password"), ct);
            var admin = (await store.FindWebAdminAsync("admin", ct))!;
            var now = DateTimeOffset.UtcNow;
            await store.AddFeedbackAsync(101, "建议", "test", now, ct, [900]);
            var notice = Assert.Single(await store.GetDueFeedbackNotificationsAsync(now, 10, ct));
            Assert.True(await store.TryClaimFeedbackNotificationAsync(notice.Id, now, ct));
            Assert.False(await store.DismissFailedNoticeAsync("feedback", notice.Id, 1, "admin", admin.SecurityStamp, now, ct));
            await store.FailFeedbackNotificationAsync(notice.Id, ct);
            Assert.False(await store.DismissFailedNoticeAsync("unknown", notice.Id, 1, "admin", admin.SecurityStamp, now, ct));
            Assert.False(await store.DismissFailedNoticeAsync("feedback", notice.Id, 1, "admin", "stale", now, ct));
            Assert.True(await store.DismissFailedNoticeAsync("feedback", notice.Id, 1, "admin", admin.SecurityStamp, now, ct));
            Assert.Empty(await store.ListFailedFeedbackNoticesAsync(51, 0, ct));
            Assert.Contains(await store.ListAuditAsync(20, ct), a => a.Action == "feedback.notice.dismiss");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Conversation_requeue_requires_current_admin_and_unblocked_participants()
    {
        var directory = Directory.CreateTempSubdirectory("drift-conversation-requeue-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            await store.BootstrapWebAdminAsync("admin", WebAdminPasswords.Hash("test-admin-password"), ct);
            var admin = (await store.FindWebAdminAsync("admin", ct))!;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Domain.Bottles.Bottle { Id = Guid.NewGuid(), BottleNo = "requeue", AuthorUserId = 10, Content = "start", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var message = new Domain.Conversations.ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 20, ToUserId = 10, Content = "reply", CreatedAtUtc = now };
            await store.AddAsync(message, ct);
            var notice = Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            for (var attempt = 0; attempt < 5; attempt++)
            {
                Assert.True(await store.TryClaimConversationDeliveryAsync(notice.Id, now, ct));
                await store.RetryConversationDeliveryAsync(notice.Id, now, ct);
                now = now.AddMinutes(5);
            }
            Assert.Empty(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            Assert.Equal(message.Id, Assert.Single(await store.ListFailedConversationDeliveriesAsync(51, 0, ct)).MessageId);
            Assert.False(await store.RequeueConversationDeliveryAsync(notice.Id, 1, "admin", "stale", now, ct));
            Assert.True(await store.RequeueConversationDeliveryAsync(notice.Id, 1, "admin", admin.SecurityStamp, now, ct));
            Assert.False(await store.RequeueConversationDeliveryAsync(notice.Id, 1, "admin", admin.SecurityStamp, now, ct));
            Assert.True(await store.TryClaimConversationDeliveryAsync(notice.Id, now, ct));
            await store.FailConversationDeliveryAsync(notice.Id, ct);
            await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString()))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES(20,'{broken')";
                await cmd.ExecuteNonQueryAsync(ct);
                Assert.False(await store.RequeueConversationDeliveryAsync(notice.Id, 1, "admin", admin.SecurityStamp, now, ct));
                cmd.CommandText = "DELETE FROM UserStates WHERE UserId=20";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await store.AddBlockAsync(10, 20, now, ct);
            Assert.False(await store.RequeueConversationDeliveryAsync(notice.Id, 1, "admin", admin.SecurityStamp, now, ct));
            Assert.False(await store.DismissConversationDeliveryAsync(notice.Id, 1, "admin", "stale", now, ct));
            Assert.True(await store.DismissConversationDeliveryAsync(notice.Id, 1, "admin", admin.SecurityStamp, now, ct));
            Assert.False(await store.RequeueConversationDeliveryAsync(notice.Id, 1, "admin", admin.SecurityStamp, now, ct));
            Assert.Contains(await store.ListAuditAsync(20, ct), a => a.Action == "conversation.notice.requeue");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Feedback_notice_requeue_checks_recipient_and_resolution()
    {
        var directory = Directory.CreateTempSubdirectory("drift-feedback-requeue-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            await store.BootstrapWebAdminAsync("admin", WebAdminPasswords.Hash("test-admin-password"), ct);
            var admin = (await store.FindWebAdminAsync("admin", ct))!;
            var now = DateTimeOffset.UtcNow;
            var feedback = await store.AddFeedbackAsync(101, "建议", "test", now, ct, [900]);
            var notice = (await store.GetDueFeedbackNotificationsAsync(now, 10, ct)).Single();
            Assert.True(await store.TryClaimFeedbackNotificationAsync(notice.Id, now, ct));
            await store.FailFeedbackNotificationAsync(notice.Id, ct);
            Assert.Contains(await store.ListFailedFeedbackNoticesAsync(51, 0, ct), n => n.Id == notice.Id);
            Assert.False(await store.RequeueFeedbackNoticeAsync(notice.Id, [900], 1, "admin", "stale", now, ct));
            Assert.False(await store.RequeueFeedbackNoticeAsync(notice.Id, [901], 1, "admin", admin.SecurityStamp, now, ct));
            Assert.True(await store.RequeueFeedbackNoticeAsync(notice.Id, [900], 1, "admin", admin.SecurityStamp, now, ct));
            Assert.False(await store.RequeueFeedbackNoticeAsync(notice.Id, [900], 1, "admin", admin.SecurityStamp, now, ct));
            Assert.True(await store.TryClaimFeedbackNotificationAsync(notice.Id, now, ct));
            await store.FailFeedbackNotificationAsync(notice.Id, ct);
            Assert.True(await store.ResolveFeedbackWithAuditAsync(feedback, 900, now, ct));
            Assert.False(await store.RequeueFeedbackNoticeAsync(notice.Id, [900], 1, "admin", admin.SecurityStamp, now, ct));
            Assert.Empty(await store.ListFailedFeedbackNoticesAsync(51, 0, ct));
            Assert.Contains(await store.ListAuditAsync(20, ct), a => a.Action == "feedback.notice.requeue");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_notice_requeue_requires_current_admin_and_eligible_participant()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-requeue-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            await store.BootstrapWebAdminAsync("admin", WebAdminPasswords.Hash("test-admin-password"), ct);
            var admin = (await store.FindWebAdminAsync("admin", ct))!;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Domain.Bottles.Bottle { Id = Guid.NewGuid(), BottleNo = "story-requeue",
                AuthorUserId = 10, Content = "start", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AppendAsync(bottle.Id, 20, "next", now, ct);
            var later = now.AddDays(7);
            await store.CloseExpiredAsync(later, ct);
            var due = await store.GetDueCompletionNotificationsAsync(later, 10, ct);
            var notice = due.Single(n => n.RecipientUserId == 20);
            for (var attempt = 0; attempt < 5; attempt++)
            {
                Assert.True(await store.TryClaimStoryNotificationAsync(notice.Id, later, ct));
                await store.RetryStoryNotificationAsync(notice.Id, later, ct);
                later = later.AddMinutes(5);
            }
            Assert.DoesNotContain(await store.GetDueCompletionNotificationsAsync(later, 10, ct), n => n.Id == notice.Id);
            Assert.Contains(await store.ListFailedStoryNoticesAsync(51, 0, ct), n => n.Id == notice.Id);
            Assert.False(await store.RequeueStoryNoticeAsync(notice.Id, 1, admin.Username, "stale", later, ct));
            Assert.True(await store.RequeueStoryNoticeAsync(notice.Id, 1, admin.Username, admin.SecurityStamp, later, ct));
            Assert.False(await store.RequeueStoryNoticeAsync(notice.Id, 1, admin.Username, admin.SecurityStamp, later, ct));
            Assert.True(await store.TryClaimStoryNotificationAsync(notice.Id, later, ct));
            await store.FailStoryNotificationAsync(notice.Id, ct);
            await store.AddBlockAsync(20, 10, later, ct);
            Assert.False(await store.RequeueStoryNoticeAsync(notice.Id, 1, admin.Username, admin.SecurityStamp, later, ct));
            Assert.Contains(await store.ListAuditAsync(20, ct), a => a.Action == "story.notice.requeue");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Portal_notice_requeue_requires_current_admin_and_live_mutual_consent()
    {
        var directory = Directory.CreateTempSubdirectory("drift-portal-requeue-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            await store.BootstrapWebAdminAsync("admin", WebAdminPasswords.Hash("test-admin-password"), ct);
            var admin = (await store.FindWebAdminAsync("admin", ct))!;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var exchange = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(exchange, 101, "a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(exchange, 102, "b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, exchange, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, exchange, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, exchange, now, ct);
            await store.ConfirmRevealAsync(102, exchange, now, ct);
            var notice = (await store.GetDueDeliveriesAsync(now, 10, ct))[0];
            Assert.True(await store.TryClaimDeliveryAsync(notice.Id, now, ct, portal: true));
            await store.RetryPortalNoticeAsync(notice.Id, now, true, ct);
            Assert.Contains(await store.ListFailedBlindNoticesAsync(51, 0, ct), n => n.Kind == "portal" && n.Id == notice.Id);
            Assert.False(await store.RequeueBlindNoticeAsync("portal", notice.Id, 1, admin.Username, "stale", now, ct));
            Assert.False(await store.RequeueBlindNoticeAsync("portal", notice.Id, 1, admin.Username, admin.SecurityStamp, now.AddDays(3), ct));
            Assert.True(await store.RequeueBlindNoticeAsync("portal", notice.Id, 1, admin.Username, admin.SecurityStamp, now, ct));
            Assert.True(await store.TryClaimDeliveryAsync(notice.Id, now, ct, portal: true));
            await store.RetryPortalNoticeAsync(notice.Id, now, true, ct);
            var legacy = await store.GetAsync(101, ct);
            legacy.BlockedUserIds.Add(102);
            await store.SaveAsync(legacy, ct);
            Assert.False(await store.RequeueBlindNoticeAsync("portal", notice.Id, 1, admin.Username, admin.SecurityStamp, now, ct));
            legacy.BlockedUserIds.Remove(102);
            await store.SaveAsync(legacy, ct);
            await store.AddBlockAsync(101, 102, now, ct);
            Assert.False(await store.RequeueBlindNoticeAsync("portal", notice.Id, 1, admin.Username, admin.SecurityStamp, now, ct));
            Assert.Contains(await store.ListAuditAsync(20, ct), x => x.Action == "blind.notice.requeue");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_review_notice_requeue_requires_matching_exchange_state()
    {
        var directory = Directory.CreateTempSubdirectory("drift-review-requeue-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            await store.BootstrapWebAdminAsync("admin", WebAdminPasswords.Hash("test-admin-password"), ct);
            var admin = (await store.FindWebAdminAsync("admin", ct))!;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var exchange = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(exchange, 101, "safe-a", new string('A', 64), now, ct);
            Assert.True(await store.ReviewPhotoAsync(900, exchange, 101, false, now, ct));
            var notice = (await store.GetDueReviewNoticesAsync(now, 10, ct))[0];
            Assert.True(await store.TryClaimReviewNoticeAsync(notice.Id, now, ct));
            await store.FailReviewNoticeAsync(notice.Id, ct);
            Assert.False(await store.RequeueBlindNoticeAsync("pair", notice.Id, 1, admin.Username, admin.SecurityStamp, now, ct));
            Assert.True(await store.RequeueBlindNoticeAsync("review", notice.Id, 1, admin.Username, admin.SecurityStamp, now, ct));
            Assert.False(await store.RequeueBlindNoticeAsync("review", notice.Id, 1, admin.Username, admin.SecurityStamp, now, ct));
            Assert.Contains(await store.GetDueReviewNoticesAsync(now, 10, ct), n => n.Id == notice.Id);
            Assert.True(await store.TryClaimReviewNoticeAsync(notice.Id, now, ct));
            await store.FailReviewNoticeAsync(notice.Id, ct);
            var legacy = await store.GetAsync(102, ct);
            legacy.BlockedUserIds.Add(101);
            await store.SaveAsync(legacy, ct);
            Assert.False(await store.RequeueBlindNoticeAsync("review", notice.Id, 1, admin.Username, admin.SecurityStamp, now, ct));
            legacy.BlockedUserIds.Remove(101);
            await store.SaveAsync(legacy, ct);
            await store.AddBlockAsync(101, 102, now, ct);
            Assert.False(await store.RequeueBlindNoticeAsync("review", notice.Id, 1, admin.Username, admin.SecurityStamp, now, ct));
            Assert.Empty(await store.GetDueReviewNoticesAsync(now, 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_notice_requeue_requires_current_admin_and_active_exchange()
    {
        var directory = Directory.CreateTempSubdirectory("drift-notice-requeue-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            await store.BootstrapWebAdminAsync("admin", WebAdminPasswords.Hash("test-admin-password"), ct);
            var admin = (await store.FindWebAdminAsync("admin", ct))!;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct);
            var notice = (await store.GetDuePairNoticesAsync(now, 10, ct))[0];
            Assert.True(await store.TryClaimPairNoticeAsync(notice.Id, now, ct));
            await store.FailPairNoticeAsync(notice.Id, ct);
            Assert.Single(await store.ListFailedBlindNoticesAsync(51, 0, ct));
            Assert.False(await store.RequeueBlindNoticeAsync("pair", notice.Id, 1, admin.Username, "stale", now, ct));
            Assert.False(await store.RequeueBlindNoticeAsync("pair", notice.Id, 1, admin.Username, admin.SecurityStamp, now.AddDays(3), ct));
            Assert.True(await store.RequeueBlindNoticeAsync("pair", notice.Id, 1, admin.Username, admin.SecurityStamp, now, ct));
            Assert.False(await store.RequeueBlindNoticeAsync("pair", notice.Id, 1, admin.Username, admin.SecurityStamp, now, ct));
            Assert.Empty(await store.ListFailedBlindNoticesAsync(51, 0, ct));
            Assert.Contains(await store.GetDuePairNoticesAsync(now, 10, ct), x => x.Id == notice.Id);
            Assert.Contains(await store.ListAuditAsync(20, ct), x => x.Action == "blind.notice.requeue");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Login_limit_keys_are_bounded_for_unknown_accounts_and_distinct_for_real_accounts()
    {
        var unknown = Application.Common.RateLimitKey.AdminLoginAccount(null);
        Assert.Equal(unknown, Application.Common.RateLimitKey.AdminLoginAccount(null));
        var first = Application.Common.RateLimitKey.AdminLoginAccount("first-admin");
        Assert.NotEqual(unknown, first);
        Assert.Equal(first, Application.Common.RateLimitKey.AdminLoginAccount("FIRST-ADMIN"));
        Assert.NotEqual(first, Application.Common.RateLimitKey.AdminLoginAccount("second-admin"));
    }

    [Fact]
    public async Task Offline_recovery_rotates_only_existing_account_and_revokes_authority()
    {
        var directory = Path.Combine(Path.GetTempPath(), "web-recovery-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var original = WebAdminPasswords.Hash("original-test-password");
            await store.BootstrapWebAdminAsync("first-admin", original, ct);
            var first = (await store.FindWebAdminAsync("first-admin", ct))!;
            await store.ChangeWebAdminAsync(first.Username, first.SecurityStamp, "second-admin", "create", original, ct);
            var second = (await store.FindWebAdminAsync("second-admin", ct))!;
            await store.ChangeWebAdminAsync(first.Username, first.SecurityStamp, second.Username, "disable", null, ct);
            var replacement = WebAdminPasswords.Hash("replacement-test-password");
            Assert.False(await store.RecoverWebAdminAsync("missing-admin", replacement, "operator", ct));
            Assert.False(await store.RecoverWebAdminAsync(second.Username, "bad-hash", "operator", ct));
            Assert.True(await store.RecoverWebAdminAsync(second.Username, replacement, "operator", ct));
            var recovered = (await store.FindWebAdminAsync(second.Username, ct))!;
            Assert.True(recovered.Enabled);
            Assert.True(WebAdminPasswords.Verify("replacement-test-password", recovered.PasswordHash));
            Assert.NotEqual(second.SecurityStamp, recovered.SecurityStamp);
            Assert.False(await store.ChangeWebAdminAsync(second.Username, second.SecurityStamp, "third-admin", "create", original, ct));
            Assert.Contains(await store.ListAuditAsync(20, ct), a => a.Action == "admin.account.offline_recovery");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Accounts_protect_last_admin_and_revoke_stale_authority()
    {
        var directory = Path.Combine(Path.GetTempPath(), "web-admin-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var hash = WebAdminPasswords.Hash("first-test-password");
            Assert.True(WebAdminPasswords.Verify("first-test-password", hash));
            Assert.False(WebAdminPasswords.Verify("incorrect", hash));
            await store.BootstrapWebAdminAsync("first-admin", hash, ct);
            var first = (await store.FindWebAdminAsync("FIRST-ADMIN", ct))!;
            await store.BootstrapWebAdminAsync("other-admin", hash, ct);
            Assert.Single(await store.ListWebAdminsAsync(ct));
            Assert.False(await store.ChangeWebAdminAsync(first.Username, first.SecurityStamp, first.Username, "disable", null, ct));
            Assert.True(await store.ChangeWebAdminAsync(first.Username, first.SecurityStamp, "second-admin", "create", hash, ct));
            Assert.False(await store.ChangeWebAdminAsync(first.Username, first.SecurityStamp, "SECOND-ADMIN", "create", hash, ct));
            var second = (await store.FindWebAdminAsync("second-admin", ct))!;
            var changes = await Task.WhenAll(
                store.ChangeWebAdminAsync(first.Username, first.SecurityStamp, first.Username, "disable", null, ct),
                store.ChangeWebAdminAsync(second.Username, second.SecurityStamp, second.Username, "disable", null, ct));
            Assert.Single(changes.Where(x => x));
            Assert.Single((await store.ListWebAdminsAsync(ct)).Where(x => x.Enabled));
            var survivor = (await store.ListWebAdminsAsync(ct)).Single(x => x.Enabled);
            Assert.True(await store.ChangeWebAdminAsync(survivor.Username, survivor.SecurityStamp, survivor.Username, "reset", hash, ct));
            Assert.False(await store.ChangeWebAdminAsync(survivor.Username, survivor.SecurityStamp, "third-admin", "create", hash, ct));
            Assert.NotEqual(survivor.SecurityStamp, (await store.FindWebAdminAsync(survivor.Username, ct))!.SecurityStamp);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
