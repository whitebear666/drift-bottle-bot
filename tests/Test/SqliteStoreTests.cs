using Application.Users;
using Application.Bottles.Contracts;
using Application.Administration;
using Application.Common;
using Application.Risk;
using Application.Stories;
using Domain.Bottles;
using Domain.Conversations;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Bot.Telegram;
using SkiaSharp;

namespace Test;

public sealed class SqliteStoreTests
{
    [Fact]
    public async Task Reviewing_one_author_does_not_release_other_pending_reports()
    {
        var directory = Directory.CreateTempSubdirectory("drift-review-multiple-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "story");
            Assert.True(await store.AddReportAsync(20, 10, bottle.Id, now, ct, "minor", [900]));
            Assert.True(await store.AddReportAsync(30, 11, bottle.Id, now, ct, "violence", [900]));
            Assert.True(await store.ReviewReportAsync(bottle.Id, 10, 900, now.AddSeconds(1), ct));
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM BottleModerationHolds";
            Assert.Equal(1L, await cmd.ExecuteScalarAsync(ct));
            cmd.CommandText = "SELECT COUNT(*) FROM AdminReportAlertOutbox WHERE Status='Pending'";
            Assert.Equal(1L, await cmd.ExecuteScalarAsync(ct));
            cmd.CommandText = "SELECT COUNT(*) FROM AdminReportAlertOutbox WHERE ReporterUserId=20 AND Status='Cancelled'";
            Assert.Equal(1L, await cmd.ExecuteScalarAsync(ct));
            Assert.True(await store.ReviewReportAsync(bottle.Id, 11, 900, now.AddSeconds(2), ct));
            cmd.CommandText = "SELECT COUNT(*) FROM BottleModerationHolds";
            Assert.Equal(0L, await cmd.ExecuteScalarAsync(ct));
            cmd.CommandText = "SELECT COUNT(*) FROM AdminReportAlertOutbox WHERE Status='Pending'";
            Assert.Equal(0L, await cmd.ExecuteScalarAsync(ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Publish_and_reply_reject_misidentified_drafts_without_writing()
    {
        var directory = Directory.CreateTempSubdirectory("drift-draft-owner-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var existing = await AddBottle(store, 10, now, "existing");
            var thread = await store.GetOrCreateAsync(existing.Id, 10, 20, now, ct);
            var draft = Guid.NewGuid();
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "new-draft", AuthorUserId = 20,
                Content = "draft", CreatedAt = now };
            var reply = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id,
                FromUserId = 20, ToUserId = 10, ReplyDraftId = draft, Content = "draft", CreatedAtUtc = now };
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES(20,$json)";
            var state = new Application.Users.UserState { UserId = 999, IsComposing = true, Draft = "draft",
                IsReplying = false, ReplyThreadId = thread.Id, ReplyDraftId = draft, ReplyDraft = "draft" };
            var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            cmd.Parameters.AddWithValue("$json", System.Text.Json.JsonSerializer.Serialize(state, options));
            await cmd.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetAsync(20, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.PublishBottleAsync(bottle, now, TimeSpan.Zero, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddPhotoBottleAsync(bottle, "file",
                new string('A', 64), [new string('A', 22)], ct));
            state.IsComposing = false;
            state.IsReplying = true;
            cmd.Parameters["$json"].Value = System.Text.Json.JsonSerializer.Serialize(state, options);
            cmd.CommandText = "UPDATE UserStates SET Json=$json WHERE UserId=20";
            await cmd.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitReplyAsync(reply, now, ct));
            cmd.CommandText = "SELECT COUNT(*) FROM Messages";
            Assert.Equal(0L, await cmd.ExecuteScalarAsync(ct));
            cmd.CommandText = "SELECT COUNT(*) FROM Bottles WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", bottle.Id.ToString("D"));
            Assert.Equal(0L, await cmd.ExecuteScalarAsync(ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(10, "{broken")]
    [InlineData(20, "{broken")]
    [InlineData(10, "null")]
    [InlineData(10, "{}")]
    [InlineData(10, "{\"userId\":999}")]
    [InlineData(10, "{\"userId\":10,\"blockedUserIds\":null}")]
    [InlineData(20, "{\"userId\":20,\"blockedThreadIds\":null}")]
    [InlineData(10, "{\"userId\":10,\"blockedUserIds\":[\"invalid\"]}")]
    public async Task Pickup_and_like_reject_corrupt_participant_state(int corruptUser, string json)
    {
        var directory = Directory.CreateTempSubdirectory("drift-pickup-corrupt-state-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "hello");
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 3 }, ct);
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($u,$json) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
            cmd.Parameters.AddWithValue("$u", corruptUser);
            cmd.Parameters.AddWithValue("$json", json);
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.False(await store.CanDeliverPickupAsync(20, bottle.Id, false, now, now.AddDays(-90), ct));
            Assert.False(await store.AddLikeAsync(20, bottle.Id, ct));
            if (corruptUser == 10)
                Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.NoEligibleBottle,
                    (await store.TryPickupAsync(20, now, now.AddDays(-90), 10, false, ct)).Failure);
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryPickupAsync(20, now, now.AddDays(-90), 10, false, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conversation_delivery_rejects_corrupt_state_at_claim_or_send(bool afterClaim)
    {
        var directory = Directory.CreateTempSubdirectory("drift-delivery-corrupt-state-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "hello");
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            await store.AddAsync(new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id,
                FromUserId = 20, ToUserId = 10, Content = "reply", CreatedAtUtc = now }, ct);
            var notice = Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            if (afterClaim) Assert.True(await store.TryClaimConversationDeliveryAsync(notice.Id, now, ct));
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES(10,'{broken')";
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.False(afterClaim ? await store.CanDeliverConversationAsync(notice.Id, now, ct)
                : await store.TryClaimConversationDeliveryAsync(notice.Id, now, ct));
            cmd.CommandText = "SELECT Status FROM ConversationMessageOutbox WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", notice.Id);
            Assert.Equal("Cancelled", await cmd.ExecuteScalarAsync(ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Timeline_skips_corrupt_participant_state_without_disclosing_activity()
    {
        var directory = Directory.CreateTempSubdirectory("drift-timeline-corrupt-state-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "test");
            await store.RecordBottleEventAsync(20, bottle.Id, "pickup", now, ct);
            await store.RecordBottleEventAsync(30, bottle.Id, "like", now, ct);
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES(20,'{broken')";
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.Equal("like", Assert.Single(await store.ListAuthorTimelineAsync(10, 0, 10, ct)).EventType);
            var summary = await store.GetEngagementSummaryAsync(10, now.AddMinutes(-1), now.AddMinutes(1), ct);
            Assert.Equal(0, summary.PickupCount);
            Assert.Equal(1, summary.LikeCount);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    public async Task Timeline_hides_reply_when_either_party_legacy_blocks_thread(int blocker)
    {
        var directory = Directory.CreateTempSubdirectory("drift-timeline-thread-block-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "test");
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            await store.RecordBottleEventAsync(20, bottle.Id, "reply", now, ct);
            await store.RecordBottleEventAsync(30, bottle.Id, "like", now, ct);
            Assert.Contains(await store.ListAuthorTimelineAsync(10, 0, 10, ct), e => e.EventType == "reply");
            await store.SaveAsync(new UserState { UserId = blocker, BlockedThreadIds = [thread.Id] }, ct);
            var timeline = await store.ListAuthorTimelineAsync(10, 0, 10, ct);
            Assert.DoesNotContain(timeline, e => e.EventType == "reply");
            Assert.Contains(timeline, e => e.EventType == "like");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("PortalPending", 1, 1)]
    [InlineData("PortalSending", 1, 1)]
    [InlineData("PortalNotified", 0, 0)]
    [InlineData("PortalFailed", 0, 0)]
    public async Task Blind_portal_outbox_health_counts_inflight_states(string status, int pending, int due)
    {
        var directory = Directory.CreateTempSubdirectory("drift-portal-health-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO BlindExchanges(Id,Status,CreatedAtUtc,ExpiresAtUtc) VALUES($e,'Revealed',$at,$expires);
                    INSERT INTO BlindExchangeOutbox(ExchangeId,RecipientUserId,Status,AvailableAtUtc) VALUES($e,1,$status,$at);
                    """;
                cmd.Parameters.AddWithValue("$e", Guid.NewGuid().ToString("D"));
                cmd.Parameters.AddWithValue("$status", status);
                cmd.Parameters.AddWithValue("$at", now.AddMinutes(-10).ToString("O"));
                cmd.Parameters.AddWithValue("$expires", now.AddHours(1).ToString("O"));
                await cmd.ExecuteNonQueryAsync();
            }
            Assert.Equal(pending, await store.GetPendingOutboxDeliveriesAsync(CancellationToken.None));
            Assert.Equal(due, await store.GetDueOutboxDeliveriesAsync(now, CancellationToken.None));
            Assert.Equal(status == "PortalFailed" ? 1 : 0,
                await store.GetFailedBlindPortalNoticesAsync(now, CancellationToken.None));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("block")]
    [InlineData("photo")]
    [InlineData("ban")]
    [InlineData("hold")]
    [InlineData("report")]
    [InlineData("legacy")]
    public async Task Claimed_conversation_rechecks_safety_before_send(string change)
    {
        var directory = Directory.CreateTempSubdirectory("drift-reply-presend-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "hello");
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id,
                FromUserId = 20, ToUserId = 10, Content = "reply", CreatedAtUtc = now };
            await store.AddAsync(message, ct);
            var delivery = Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            Assert.True(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
            Assert.True(await store.CanDeliverConversationAsync(delivery.Id, now, ct));
            if (change == "block") await store.AddBlockAsync(10, 20, now, ct);
            if (change == "ban") await store.BanAsync(20, now.AddDays(1), "test", ct);
            if (change == "hold") await store.SetModerationHoldAsync(bottle.Id, true, now, ct);
            if (change == "report") Assert.True(await store.AddConversationReportAsync(10, message.Id, "minor", now, ct));
            if (change == "legacy") await store.SaveAsync(new UserState { UserId = 10, BlockedThreadIds = [thread.Id] }, ct);
            if (change == "photo")
            {
                await using var db = new SqliteConnection(TestConnection(path));
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO PhotoBottleRecords(BottleId,ImageFileId,Sha256,FingerprintsJson,Status,CreatedAtUtc) VALUES($b,'file',$sha,'[]','Quarantined',$at)";
                cmd.Parameters.AddWithValue("$b", bottle.Id.ToString("D"));
                cmd.Parameters.AddWithValue("$sha", new string('A', 64));
                cmd.Parameters.AddWithValue("$at", now.ToUniversalTime().ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Assert.False(await store.CanDeliverConversationAsync(delivery.Id, now, ct));
            if (change is "hold" or "report" or "photo")
            {
                if (change == "hold") await store.SetModerationHoldAsync(bottle.Id, false, now, ct);
                else if (change == "photo")
                {
                    await using var db = new SqliteConnection(TestConnection(path));
                    await db.OpenAsync(ct);
                    await using var cmd = db.CreateCommand();
                    cmd.CommandText = "UPDATE PhotoBottleRecords SET Status='Published' WHERE BottleId=$b";
                    cmd.Parameters.AddWithValue("$b", bottle.Id.ToString("D"));
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                else
                {
                    var report = Assert.Single(await store.ListConversationReportsAsync(0, 10, ct));
                    Assert.True(await store.ResolveConversationReportAsync(report.Id, 900, false, now, ct));
                }
                Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
                Assert.True(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
                Assert.True(await store.CanDeliverConversationAsync(delivery.Id, now, ct));
            }
            else Assert.Empty(await store.GetDueConversationDeliveriesAsync(now.AddHours(1), 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Quarantined_night_photo_rewards_participation_only_during_open_cycle(bool open)
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-photo-reward-");
        try
        {
            var now = new DateTimeOffset(2026, 12, 25, open ? 15 : 12, 0, 0, TimeSpan.Zero);
            var path = Path.Combine(directory.FullName, "test.db");
            var store = new SqliteStore(TestConnection(path), new FixedClock(now));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.AddPhotoBottleAsync(PhotoBottle(1), "original", new string('A', 64), ["0000000000000000808080"], ct);
            await store.ConfirmAgeForTestAsync(10, now, ct);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "night-photo", AuthorUserId = 10, Content = "夜海", CreatedAt = now, IsNightSea = true };
            await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsNightSeaDraft = true }, ct);
            var result = await store.AddPhotoBottleAsync(bottle, "near", new string('B', 64), ["000000000000001F808080"], ct, messageId: 42);
            Assert.Equal(PhotoBottleStatus.Quarantined, result.Status);
            Assert.Equal(open ? 1 : 0, (await store.GetAsync(10, ct)).PickupQuota);
            Assert.Equal(open ? 1 : 0, result.PickupQuota);
            var replay = await store.AddPhotoBottleAsync(bottle, "near", new string('B', 64), ["000000000000001F808080"], ct, messageId: 42);
            Assert.Equal(result, replay);
            Assert.True(await store.ResolvePhotoBottleAsync(bottle.Id, true, ct));
            Assert.False(await store.ResolvePhotoBottleAsync(bottle.Id, true, ct));
            Assert.Equal(open ? 2 : 1, (await store.GetAsync(10, ct)).PickupQuota);
            await store.ConfirmAgeForTestAsync(11, now, ct);
            await store.SaveAsync(new UserState { UserId = 11, IsComposing = true, IsNightSeaDraft = true }, ct);
            var duplicate = new Bottle { Id = Guid.NewGuid(), BottleNo = "night-duplicate", AuthorUserId = 11, Content = "夜海", CreatedAt = now, IsNightSea = true };
            var rejected = await store.AddPhotoBottleAsync(duplicate, "duplicate", new string('A', 64), ["0000000000000000808080"], ct);
            Assert.Equal(PhotoBottleStatus.Duplicate, rejected.Status);
            Assert.Equal(0, (await store.GetAsync(11, ct)).PickupQuota);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Photo_band_index_recalls_distance_nine_across_distinct_bands()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-band-boundary-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            ulong bits = 0;
            // Change one bit in each of nine bands, leaving only the tenth band equal.
            foreach (var offset in new[] { 0, 7, 14, 21, 28, 34, 40, 46, 52 }) bits |= 1UL << offset;
            var original = await store.AddPhotoBottleAsync(PhotoBottle(1), "original", new string('A', 64),
                ["0000000000000000808080"], ct);
            var near = await store.AddPhotoBottleAsync(PhotoBottle(2), "near", new string('B', 64),
                [$"{bits:X16}808080"], ct);
            Assert.Equal(PhotoBottleStatus.Published, original.Status);
            Assert.Equal(PhotoBottleStatus.Quarantined, near.Status);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Photo_candidate_query_uses_band_index()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-index-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            await CreateStore(path).InitializeAsync();
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                EXPLAIN QUERY PLAN SELECT p.FingerprintsJson FROM PhotoBottleRecords p
                JOIN (SELECT DISTINCT f.BottleId FROM PhotoFingerprintBands f
                  WHERE (f.BandIndex=0 AND f.BandValue=12) OR (f.BandIndex=1 AND f.BandValue=24)) candidates
                  ON candidates.BottleId=p.BottleId WHERE p.Status='Published'
                """;
            await using var reader = await cmd.ExecuteReaderAsync();
            var plan = new List<string>();
            while (await reader.ReadAsync()) plan.Add(reader.GetString(3));
            Assert.Contains(plan, line => line.Contains("SEARCH") && line.Contains("IX_PhotoFingerprintBands_Value"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Notification_open_deduplication_uses_user_event_time_index()
    {
        var directory = Directory.CreateTempSubdirectory("drift-notification-index-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            await CreateStore(path).InitializeAsync();
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                EXPLAIN QUERY PLAN SELECT 1 FROM ProductEvents
                WHERE UserId=123 AND EventName='timeline_n:42' AND OccurredAtUtc>='2027-01-01'
                """;
            await using var reader = await cmd.ExecuteReaderAsync();
            var plan = new List<string>();
            while (await reader.ReadAsync()) plan.Add(reader.GetString(3));
            Assert.Contains(plan, line => line.Contains("SEARCH") && line.Contains("IX_ProductEvents_User_Name_Time"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Retention_queries_use_utc_day_expression_indexes()
    {
        var directory = Directory.CreateTempSubdirectory("drift-retention-index-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync();
            async Task<string> Plan(string sql)
            {
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
                await using var reader = await cmd.ExecuteReaderAsync();
                var lines = new List<string>();
                while (await reader.ReadAsync()) lines.Add(reader.GetString(3));
                return string.Join("\n", lines);
            }
            Assert.Contains("IX_UserRegistrations_Legacy_UtcDay", await Plan("""
                SELECT COUNT(*) FROM UserRegistrations WHERE IsLegacy=0
                  AND substr(RegisteredAtUtc,1,10) BETWEEN date('now','-31 day') AND date('now','-2 day')
                """));
            Assert.Contains("IX_ProductEvents_User_UtcDay", await Plan("""
                SELECT COUNT(*) FROM UserRegistrations r WHERE r.IsLegacy=0
                  AND substr(r.RegisteredAtUtc,1,10) BETWEEN date('now','-31 day') AND date('now','-2 day')
                  AND EXISTS(SELECT 1 FROM ProductEvents e WHERE e.UserId=r.UserId
                    AND substr(e.OccurredAtUtc,1,10)=date(substr(r.RegisteredAtUtc,1,10),'+1 day')
                    AND (e.EventName IN ('start','publish','pickup','reply','like','report','block','story_continue','timeline_open_other')
                      OR e.EventName GLOB 'timeline_n:[0-9]*' OR e.EventName GLOB 'tr_n:*'))
                """));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blocking_fully_delivered_blind_exchange_does_not_mark_delivery_uncertain()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-delivered-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            Assert.Null(await store.IssueReviewApprovalAsync(900, id, 101, now, ct, new string('B', 64)));
            await store.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, id, now, ct);
            await store.ConfirmRevealAsync(102, id, now, ct);
            foreach (var delivery in await store.GetDueDeliveriesAsync(now, 10, ct))
            {
                Assert.True(await store.TryClaimDeliveryAsync(delivery.Id, now, ct));
                await store.CompleteDeliveryAsync(delivery.Id, now, ct);
            }
            Assert.Equal(2, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangeOutbox WHERE Status='Sent' AND Attempts=1"));
            await store.AddBlockAsync(101, 102, now, ct);
            Assert.Equal(0, await store.GetUncertainBlindExchangesAsync(ct));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangeOutbox"));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangeAudit WHERE Action='participants_blocked'"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabled_blind_exchange_cancels_pending_delivery_or_marks_inflight_uncertain(bool claim)
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-shutdown-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, id, now, ct);
            await store.ConfirmRevealAsync(102, id, now, ct);
            var due = await store.GetDueDeliveriesAsync(now, 10, ct);
            Assert.Equal(2, due.Count);
            if (claim) Assert.True(await store.TryClaimDeliveryAsync(due[0].Id, now, ct));

            await store.CloseDisabledExchangesAsync(now, ct);
            await store.CloseDisabledExchangesAsync(now, ct);
            Assert.Empty(await store.GetDueDeliveriesAsync(now, 10, ct));
            Assert.False(await store.TryClaimDeliveryAsync(due[1].Id, now, ct));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangePhotos"));
            Assert.Equal(1, await ScalarIntForTest(path, $"SELECT COUNT(*) FROM BlindExchanges WHERE Status='{(claim ? "DeliveryUncertain" : "Withdrawn")}'"));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangeAudit WHERE Action='feature_disabled'"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabled_blind_exchange_allows_existing_safety_actions_only(bool report)
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-disabled-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            var service = new Application.BlindExchange.BlindExchangeService(store, new FixedClock(now),
                new Application.BlindExchange.BlindExchangeOptions(), [900]);

            Assert.NotNull(await service.GetSafetySessionAsync(101, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmRevealAsync(101, id, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.AcceptInviteAsync(103, true, ct));
            if (report) await service.ReportAsync(id, 101, "consent", ct);
            else await service.WithdrawAsync(101, id, ct);
            Assert.Null(await service.GetSafetySessionAsync(101, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Product_bottle_event_lookup_uses_migrated_index()
    {
        var directory = Directory.CreateTempSubdirectory("drift-event-index-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN SELECT MIN(OccurredAtUtc) FROM ProductEvents WHERE BottleId=$b AND EventName='publish'";
            cmd.Parameters.AddWithValue("$b", "test");
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Contains("IX_ProductEvents_Bottle_Name_Time", reader.GetString(3));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_completion_notifications_recheck_recipient_blocks_and_bans()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-notice-access-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-notice-access", AuthorUserId = 10,
                Content = "start", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AppendAsync(bottle.Id, 20, "next", now, ct);
            var later = now.AddDays(7);
            await store.CloseExpiredAsync(later, ct);
            var due = await store.GetDueCompletionNotificationsAsync(later, 10, ct);
            Assert.Equal(2, due.Count);
            var recipient = due.Single(n => n.RecipientUserId == 20);
            await store.BanAsync(10, later.AddHours(1), "test", ct);
            Assert.Empty(await store.GetDueCompletionNotificationsAsync(later, 10, ct));
            Assert.False(await store.TryClaimStoryNotificationAsync(recipient.Id, later, ct));
            await store.UnbanAsync(10, ct);
            Assert.Equal(2, (await store.GetDueCompletionNotificationsAsync(later, 10, ct)).Count);
            Assert.True(await store.AddBlockAsync(20, 10, later, ct));
            Assert.Equal(2, await ScalarIntForTest(path, "SELECT COUNT(*) FROM StoryCompletionOutbox WHERE Status='Cancelled'"));
            Assert.Empty(await store.GetDueCompletionNotificationsAsync(later, 10, ct));
            Assert.False(await store.TryClaimStoryNotificationAsync(recipient.Id, later, ct));
            // Permanent blocks cannot be removed through the user workflow.
            Assert.False(await store.TryClaimStoryNotificationAsync(recipient.Id, later, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task First_night_pickup_reports_reward_even_when_on_cooldown()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-cooldown-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.Parse("2026-12-25T16:30:00Z");
            await store.ConfirmAgeForTestAsync(20, now, ct);
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 0, LastPickupAtUtc = now.AddSeconds(-10) }, ct);
            var clock = new FixedClock(now);
            var night = new Application.NightSea.NightSeaService(store, clock);
            var service = new Application.Bottles.BottleService(clock, store, store, store, store, store, nightSea: night);
            var error = await Assert.ThrowsAsync<Application.NightSea.NightSeaPickupCooldownException>(
                () => service.PickupAsync(20, ct, nightSea: true, messageId: 55));
            Assert.Contains("+1", error.Message);
            Assert.Equal(1, (await store.GetAsync(20, ct)).PickupQuota);
            var replay = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.PickupAsync(20, ct, nightSea: true, messageId: 55));
            Assert.IsNotType<Application.NightSea.NightSeaPickupCooldownException>(replay);
            Assert.Equal(1, (await store.GetAsync(20, ct)).PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_pairing_excludes_previously_invited_moderators()
    {
        var directory = Directory.CreateTempSubdirectory("drift-moderator-pair-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            var service = new Application.BlindExchange.BlindExchangeService(store, new Application.Common.SystemClock(),
                new Application.BlindExchange.BlindExchangeOptions { Enabled = true }, [900]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.InviteAsync(901, 900, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.AcceptInviteAsync(900, true, ct));
            Assert.False(await service.HasUnacceptedInviteAsync(900, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.GetCurrentAsync(900, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmRevealAsync(900, Guid.NewGuid(), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnsureCanSubmitPhotoAsync(Guid.NewGuid(), 900, ct));
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct, [101]));
            Assert.Null(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct, [101]));
            await store.InviteAsync(900, 103, now, ct);
            var exchange = await store.AcceptInviteAsync(103, "blind-own-photo-consent-v2", now, ct, [101]);
            Assert.NotNull(exchange);
            Assert.Equal(102, (await store.GetCurrentAsync(103, now, ct))!.PartnerUserId);
            Assert.Equal(1, await store.GetModeratorBlindExchangesAsync([102, 103], ct));
            Assert.Equal(0, await store.GetModeratorBlindExchangesAsync([101], ct));
            Assert.True(await store.RevokeInviteAsync(900, 102, now, ct));
            Assert.Equal(0, await store.GetModeratorBlindExchangesAsync([102, 103], ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_invite_audit_identifies_the_invited_user()
    {
        var directory = Directory.CreateTempSubdirectory("drift-invite-audit-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            await store.InviteAsync(900, 101, DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal(1, await ScalarIntForTest(path,
                "SELECT COUNT(*) FROM BlindExchangeAudit WHERE ActorUserId=900 AND Action='invite:101'"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_upload_attempts_are_paginated_in_id_order()
    {
        var directory = Directory.CreateTempSubdirectory("drift-upload-pages-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            await using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<51)
                INSERT INTO BlindUploadAttempts(ExchangeId,UserId,ReviewerId,StartedAtUtc)
                SELECT printf('%032d',x),x,900,'2026-01-01T00:00:00.0000000+00:00' FROM n
                """;
            await cmd.ExecuteNonQueryAsync();
            var first = await store.ListReviewUploadAttemptsAsync(CancellationToken.None);
            var second = await store.ListReviewUploadAttemptsAsync(CancellationToken.None, 50);
            Assert.Equal(50, first.Count);
            Assert.True(Assert.Single(second).Id > first[^1].Id);
        }
        finally { directory.Delete(recursive: true); }
    }
    [Fact]
    public async Task Analytics_reads_one_snapshot_during_concurrent_commits()
    {
        var directory = Directory.CreateTempSubdirectory("drift-analytics-snapshot-").FullName;
        try
        {
            var connection = TestConnection(Path.Combine(directory, "test.db"));
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer = Task.Run(async () =>
            {
                await start.Task;
                await using var db = new SqliteConnection(connection);
                await db.OpenAsync();
                for (var i = 0; i < 80; i++)
                {
                    await using var tx = db.BeginTransaction();
                    await using var cmd = db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO ProductEvents(UserId,EventName,OccurredAtUtc) VALUES($u,'publish',$at),($u,'pickup',$at)";
                    cmd.Parameters.AddWithValue("$u", i + 1);
                    cmd.Parameters.AddWithValue("$at", now.AddSeconds(-1).ToString("O"));
                    await cmd.ExecuteNonQueryAsync();
                    await tx.CommitAsync();
                }
            });
            start.SetResult();
            try
            {
                for (var i = 0; i < 20; i++)
                {
                    var metrics = await store.GetProductAnalyticsAsync(now, CancellationToken.None);
                    Assert.Equal(metrics.AveragePickupsPerActiveUser, metrics.AveragePublishesPerActiveUser);
                }
            }
            finally { await writer; }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Severe_thread_hold_query_uses_partial_index()
    {
        var directory = Directory.CreateTempSubdirectory("drift-hold-plan-").FullName;
        try
        {
            var connection = TestConnection(Path.Combine(directory, "test.db"));
            await new SqliteStore(connection).InitializeAsync();
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN SELECT 1 FROM MessageReports r WHERE r.ThreadId=$thread AND r.Status='Pending' AND r.Reason IN ('minor','violence')";
            cmd.Parameters.AddWithValue("$thread", "test");
            await using var reader = await cmd.ExecuteReaderAsync();
            var plan = new List<string>();
            while (await reader.ReadAsync()) plan.Add(reader.GetString(3));
            Assert.Contains(plan, line => line.Contains("IX_MessageReports_Thread_Severe", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Timeline_and_summary_do_not_show_future_events_after_clock_rollback()
    {
        var directory = Directory.CreateTempSubdirectory("drift-timeline-clock-");
        try
        {
            var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
            var connection = TestConnection(Path.Combine(directory.FullName, "test.db"));
            var early = new SqliteStore(connection, new FixedClock(now));
            var later = new SqliteStore(connection, new FixedClock(now.AddMinutes(2)));
            var ct = CancellationToken.None;
            await early.InitializeAsync();
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "timeline-clock", AuthorUserId = 10, Content = "test", CreatedAt = now };
            await early.AddAsync(bottle, ct);
            await early.RecordBottleEventAsync(20, bottle.Id, "pickup", now, ct);
            await early.RecordBottleEventAsync(30, bottle.Id, "like", now.AddMinutes(1), ct);
            Assert.Equal("pickup", Assert.Single(await early.ListAuthorTimelineAsync(10, 0, 10, ct)).EventType);
            Assert.Equal(new Application.Administration.EngagementSummary(1, 0),
                await early.GetEngagementSummaryAsync(10, now.AddMinutes(-1), now.AddMinutes(3), ct));
            Assert.Equal(2, (await later.ListAuthorTimelineAsync(10, 0, 10, ct)).Count);
            Assert.Equal(new Application.Administration.EngagementSummary(1, 1),
                await later.GetEngagementSummaryAsync(10, now.AddMinutes(-1), now.AddMinutes(3), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Timeline_and_engagement_summary_hide_blocked_or_held_activity()
    {
        var directory = Directory.CreateTempSubdirectory("drift-timeline-visibility-").FullName;
        try
        {
            var store = new SqliteStore(TestConnection(Path.Combine(directory, "test.db")));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "visibility", AuthorUserId = 10, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            await store.RecordBottleEventAsync(20, bottle.Id, "pickup", now, ct);
            await store.RecordBottleEventAsync(30, bottle.Id, "like", now, ct);
            Assert.Equal(2, (await store.ListAuthorTimelineAsync(10, 0, 10, ct)).Count);
            await store.SaveAsync(new UserState { UserId = 20, BlockedUserIds = [10] }, ct);
            var legacy = await store.GetEngagementSummaryAsync(10, now.AddMinutes(-1), now.AddMinutes(1), ct);
            Assert.Equal(0, legacy.PickupCount);
            Assert.Equal("like", Assert.Single(await store.ListAuthorTimelineAsync(10, 0, 10, ct)).EventType);
            await store.AddBlockAsync(10, 20, now, ct);
            var summary = await store.GetEngagementSummaryAsync(10, now.AddMinutes(-1), now.AddMinutes(1), ct);
            Assert.Equal(0, summary.PickupCount);
            Assert.Equal(1, summary.LikeCount);
            Assert.Equal("like", Assert.Single(await store.ListAuthorTimelineAsync(10, 0, 10, ct)).EventType);
            await store.SetModerationHoldAsync(bottle.Id, true, now, ct);
            Assert.Empty(await store.ListAuthorTimelineAsync(10, 0, 10, ct));
            Assert.Equal(new Application.Administration.EngagementSummary(0, 0, true),
                await store.GetEngagementSummaryAsync(10, now.AddMinutes(-1), now.AddMinutes(1), ct));
            await store.SetModerationHoldAsync(bottle.Id, false, now, ct);
            await using var db = new SqliteConnection(TestConnection(Path.Combine(directory, "test.db")));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO PhotoBottleRecords(BottleId,ImageFileId,Sha256,FingerprintsJson,Status,CreatedAtUtc) VALUES($b,'file',$sha,'[]','Quarantined',$at)";
            cmd.Parameters.AddWithValue("$b", bottle.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$sha", new string('A', 64));
            cmd.Parameters.AddWithValue("$at", now.ToUniversalTime().ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.Equal(new EngagementSummary(0, 0, true),
                await store.GetEngagementSummaryAsync(10, now.AddMinutes(-1), now.AddMinutes(1), ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Expired_blind_copy_requires_audited_manual_acknowledgement()
    {
        var directory = Directory.CreateTempSubdirectory("drift-copy-ack-").FullName;
        try
        {
            var store = new SqliteStore(TestConnection(Path.Combine(directory, "test.db")));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.RecordReviewCopyAsync(Guid.NewGuid(), 101, 900, 123, now, ct);
            Assert.Equal(0, await store.GetExpiredBlindReviewCopiesAsync(now.AddHours(45), ct));
            var copy = Assert.Single(await store.ListExpiredReviewCopiesAsync(now.AddHours(46), ct));
            Assert.False(await store.AcknowledgeReviewCopyCleanupAsync(copy.Id, 900, now.AddHours(45), ct));
            Assert.True(await store.TryClaimReviewCopyAsync(copy.Id, now.AddHours(46), ct));
            Assert.False(await store.AcknowledgeReviewCopyCleanupAsync(copy.Id, 900, now.AddHours(46), ct));
            Assert.True(await store.AcknowledgeReviewCopyCleanupAsync(copy.Id, 900, now.AddHours(46).AddMinutes(2), ct));
            Assert.False(await store.AcknowledgeReviewCopyCleanupAsync(copy.Id, 900, now.AddHours(46), ct));
            Assert.Equal(0, await store.GetExpiredBlindReviewCopiesAsync(now.AddHours(46), ct));
            Assert.Contains(await store.ListAuditAsync(50, ct), x => x.Action == "blind.review_copy.manual_cleanup");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_review_copies_survive_restart_and_retry_after_photo_cleanup()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-copy-").FullName;
        try
        {
            var connection = TestConnection(Path.Combine(directory, "test.db"));
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe", new string('A', 64), now, ct);
            await store.RecordReviewCopyAsync(id, 101, 900, 123, now, ct);
            await store.RecordReviewCopyAsync(id, 101, 900, 123, now, ct);
            var restarted = new SqliteStore(connection);
            Assert.Empty(await restarted.GetDueReviewCopiesAsync(now.AddMinutes(3), ct));
            Assert.True(await restarted.WithdrawAsync(101, id, now.AddMinutes(3), ct));
            var copy = Assert.Single(await restarted.GetDueReviewCopiesAsync(now.AddMinutes(3), ct));
            Assert.True(await restarted.TryClaimReviewCopyAsync(copy.Id, now.AddMinutes(3), ct));
            Assert.False(await store.TryClaimReviewCopyAsync(copy.Id, now.AddMinutes(3), ct));
            await restarted.FinishReviewCopyAsync(copy.Id, false, now.AddMinutes(3), ct);
            Assert.Empty(await store.GetDueReviewCopiesAsync(now.AddMinutes(7), ct));
            Assert.Single(await store.GetDueReviewCopiesAsync(now.AddMinutes(8), ct));
            await store.FinishReviewCopyAsync(copy.Id, true, now.AddMinutes(8), ct);
            Assert.Empty(await restarted.GetDueReviewCopiesAsync(now.AddDays(2), ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_report_checks_ban_at_transaction_time()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-clock-").FullName;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var store = new SqliteStore(TestConnection(Path.Combine(directory, "test.db")), new FixedClock(now));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-clock", AuthorUserId = 10,
                Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.SetBanWithAuditAsync(20, now.AddMinutes(1), "test", 900, now, ct);
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now.AddHours(1), ct, [900]));
            Assert.Empty(await store.ListSegmentReportsAsync(10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Review_after_clock_rollback_covers_report_without_hiding_future_reports()
    {
        var directory = Directory.CreateTempSubdirectory("drift-review-clock-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = PhotoBottle(10);
            await store.AddAsync(bottle, ct);
            Assert.True(await store.AddReportAsync(20, 10, bottle.Id, now.AddHours(1), ct));
            Assert.True(await store.ReviewReportAsync(bottle.Id, 10, 900, now, ct));
            Assert.Equal(0, await store.CountDistinctReportersAsync(10, bottle.Id, ct));
            Assert.True(await store.AddReportAsync(21, 10, bottle.Id, now, ct));
            Assert.Equal(1, await store.CountDistinctReportersAsync(10, bottle.Id, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Photo_review_rechecks_bans_and_night_consent_before_release()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-eligibility-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            using var red = SolidImage(200, 0, 0);
            using var pink = SolidImage(220, 20, 20);
            var a = await Fingerprint(red);
            var b = await Fingerprint(pink);
            await store.AddPhotoBottleAsync(PhotoBottle(1), "red", a.Sha256, a.PerceptualHashes, ct);
            var bottle = PhotoBottle(2);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Quarantined,
                (await store.AddPhotoBottleAsync(bottle, "pink", b.Sha256, b.PerceptualHashes, ct)).Status);
            await store.SetBanWithAuditAsync(2, now.AddHours(1), "test", 900, now, ct);
            Assert.False(await store.ResolvePhotoWithAuditAsync(bottle.Id, true, 900, now, ct));
            await store.SetBanWithAuditAsync(2, null, "test", 900, now, ct);
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE Bottles SET IsNightSea=1 WHERE Id=$b";
                cmd.Parameters.AddWithValue("$b", bottle.Id.ToString("D"));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Assert.False(await store.ResolvePhotoWithAuditAsync(bottle.Id, true, 900, now, ct));
            await store.ConfirmAgeForTestAsync(2, now.AddSeconds(-1), ct);
            await store.SetModerationHoldAsync(bottle.Id, true, now, ct);
            Assert.False(await store.ResolvePhotoWithAuditAsync(bottle.Id, true, 900, now, ct));
            Assert.Equal(0, (await store.GetAsync(2, ct)).PickupQuota);
            await store.SetModerationHoldAsync(bottle.Id, false, now, ct);
            Assert.True(await store.ResolvePhotoWithAuditAsync(bottle.Id, true, 900, now, ct));
            Assert.False(await store.ResolvePhotoWithAuditAsync(bottle.Id, true, 900, now, ct));
            Assert.Equal(1, (await store.GetAsync(2, ct)).PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Database_path_is_not_interpreted_as_connection_string_options()
    {
        var directory = Directory.CreateTempSubdirectory("drift-path-").FullName;
        try
        {
            var path = Path.Combine(directory, "bottles;Mode=ReadOnly.db");
            var store = SqliteStore.FromDatabasePath(path);
            await store.InitializeAsync();
            Assert.True(File.Exists(path));
            Assert.True(await store.IsDatabaseReadyAsync(CancellationToken.None));
            using var pool = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
            SqliteConnection.ClearPool(pool);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Bottle_report_counts_do_not_overwrite_story_alert_counts()
    {
        var directory = Directory.CreateTempSubdirectory("drift-report-count-source-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "count-source", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct, [900]));
            Assert.True(await store.AddReportAsync(20, 10, bottle.Id, now, ct, "violence", [900]));
            Assert.True(await store.AddReportAsync(30, 10, bottle.Id, now.AddSeconds(1), ct, "violence", [900]));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT DistinctReporterCount FROM AdminReportAlertOutbox WHERE Source='story'"));
            Assert.Equal(2, await ScalarIntForTest(path, "SELECT MIN(DistinctReporterCount) FROM AdminReportAlertOutbox WHERE Source='bottle'"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Bottle_review_does_not_cancel_pending_story_risk_alerts()
    {
        var directory = Directory.CreateTempSubdirectory("drift-independent-reviews-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "independent", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            Assert.True(await store.AddReportAsync(20, 10, bottle.Id, now, ct, "violence", [900]));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct, [900]));
            Assert.Equal(2, (await store.GetDueAsync(now, 10, ct)).Count);
            Assert.True(await store.ReviewReportAsync(bottle.Id, 10, 900, now, ct));
            Assert.Equal("minor", Assert.Single(await store.GetDueAsync(now, 10, ct)).Reason);
            var report = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ResolveSegmentReportAsync(report.Id, 900, false, now, ct));
            Assert.Empty(await store.GetDueAsync(now, 10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Deleting_story_preserves_unreviewed_segment_risk_alert()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-delete-alert-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-delete", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct, [900]));
            Assert.True(await store.DeleteByIdAsync(bottle.Id, 10, now, ct));
            var alert = Assert.Single(await store.GetDueAsync(now, 10, ct));
            Assert.Equal(bottle.Id, alert.BottleId);
            Assert.True(await store.TryClaimAsync(alert.Id, now, ct));
            Assert.True(await store.CanDeliverAsync(alert.Id, ct));
            var report = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ResolveSegmentReportAsync(report.Id, 900, true, now, ct, report.Revision));
            Assert.False(await store.CanDeliverAsync(alert.Id, ct));
            Assert.Empty(await store.GetDueAsync(now.AddMinutes(11), 10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_deletion_rejects_stale_review_after_new_report()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-revision-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-revision", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "other", now, ct));
            var old = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.Contains("opening", old.FullStory);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 30, "minor", now, ct));
            Assert.False(await store.ResolveSegmentReportAsync(old.Id, 900, true, now, ct, old.Revision));
            var pending = await store.ListSegmentReportsAsync(10, ct);
            var refreshed = pending.Single(r => r.Id == old.Id);
            var other = pending.Single(r => r.ReporterUserId == 30);
            Assert.True(await store.ResolveSegmentReportAsync(refreshed.Id, 900, true, now, ct, refreshed.Revision));
            Assert.Empty(await store.ListSegmentReportsAsync(10, ct));
            var remaining = (await ScalarIntForTest(Path.Combine(directory, "test.db"),
                "SELECT COUNT(*) FROM StorySegmentReports WHERE Status='Deleted' AND ReviewedBy=900"));
            Assert.Equal(2, remaining);
            Assert.False(await store.ResolveSegmentReportAsync(other.Id, 900, false, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Bulk_author_deletion_cancels_bottle_alerts_but_preserves_story_review()
    {
        var directory = Directory.CreateTempSubdirectory("drift-bulk-delete-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var normal = new Bottle { Id = Guid.NewGuid(), BottleNo = "normal", AuthorUserId = 10, Content = "a", CreatedAt = now };
            var story = new Bottle { Id = Guid.NewGuid(), BottleNo = "story", AuthorUserId = 10, Content = "a", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(normal, ct);
            await store.AddAsync(story, ct);
            await store.RecordPickupAsync(20, story.Id, now, ct);
            Assert.True(await store.AddReportAsync(20, 10, normal.Id, now, ct, "minor", [900]));
            Assert.True(await store.ReportSegmentAsync(story.Id, 1, 20, "violence", now, ct, [900]));
            var alerts = await store.GetDueAsync(now, 10, ct);
            var normalAlert = alerts.Single(a => a.BottleId == normal.Id);
            var storyAlert = alerts.Single(a => a.BottleId == story.Id);
            Assert.True(await store.TryClaimAsync(normalAlert.Id, now, ct));
            Assert.True(await store.TryClaimAsync(storyAlert.Id, now, ct));
            Assert.Equal(2, await store.DeleteAllByAuthorAsync(10, now, ct));
            Assert.False(await store.CanDeliverAsync(normalAlert.Id, ct));
            Assert.True(await store.CanDeliverAsync(storyAlert.Id, ct));
            Assert.Equal(0, await store.DeleteAllByAuthorAsync(10, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Author_deletion_cancels_pending_and_claimed_alerts_without_deleting_reports()
    {
        var directory = Directory.CreateTempSubdirectory("drift-author-delete-alert-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "author-delete", AuthorUserId = 10, Content = "a", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            await store.AddReportAsync(20, 10, bottle.Id, now, ct, "minor", [900, 901]);
            var alerts = await store.GetDueAsync(now, 10, ct);
            Assert.Equal(2, alerts.Count);
            Assert.True(await store.TryClaimAsync(alerts[0].Id, now, ct));
            Assert.False(await store.DeleteByIdAsync(bottle.Id, 11, now, ct));
            Assert.True(await store.DeleteByIdAsync(bottle.Id, 10, now, ct));
            Assert.False(await store.DeleteByIdAsync(bottle.Id, 10, now, ct));
            Assert.False(await store.TryClaimAsync(alerts[0].Id, now.AddMinutes(11), ct));
            Assert.Empty(await store.GetDueAsync(now.AddMinutes(11), 10, ct));
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM ReportEventsV2 WHERE BottleId=$b";
            cmd.Parameters.AddWithValue("$b", bottle.Id.ToString("D"));
            Assert.Equal(1L, await cmd.ExecuteScalarAsync(ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Deleting_bottle_cancels_only_its_pending_risk_alerts()
    {
        var directory = Directory.CreateTempSubdirectory("drift-delete-alert-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var first = new Bottle { Id = Guid.NewGuid(), BottleNo = "first", AuthorUserId = 10, Content = "a", CreatedAt = now };
            var second = new Bottle { Id = Guid.NewGuid(), BottleNo = "second", AuthorUserId = 11, Content = "b", CreatedAt = now };
            await store.AddAsync(first, ct);
            await store.AddAsync(second, ct);
            await store.EnqueueAsync(20, first.Id, "minor", 1, [900], now, ct);
            await store.EnqueueAsync(21, second.Id, "violence", 1, [900], now, ct);
            var alerts = await store.GetDueAsync(now, 10, ct);
            var firstAlert = alerts.Single(x => x.BottleId == first.Id);
            Assert.True(await store.TryClaimAsync(firstAlert.Id, now, ct));
            Assert.True(await store.DeleteBottleWithAuditAsync(first.Id, 900, now, ct));
            Assert.False(await store.TryClaimAsync(firstAlert.Id, now.AddMinutes(11), ct));
            Assert.Equal(second.Id, Assert.Single(await store.GetDueAsync(now.AddMinutes(11), 10, ct)).BottleId);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Author_return_comparison_excludes_cross_rollout_and_unmatured_cohorts()
    {
        var directory = Directory.CreateTempSubdirectory("drift-rollout-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var rollout = new DateOnly(2026, 7, 1);
            var at = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
            await store.RecordEventAsync(1, "publish", null, at.AddDays(-3), ct);
            await store.RecordEventAsync(1, "start", null, at.AddDays(-2), ct);
            await store.RecordEventAsync(2, "publish", null, at.AddDays(-1), ct);
            await store.RecordEventAsync(2, "start", null, at, ct);
            await store.RecordEventAsync(3, "publish", null, at, ct);
            await store.RecordEventAsync(3, "start", null, at.AddDays(1), ct);
            await store.RecordEventAsync(4, "publish", null, at.AddDays(1), ct);
            await store.RecordEventAsync(5, "publish", null, at.AddDays(2), ct);
            await store.RecordEventAsync(6, "publish", null, at.AddDays(-60), ct);
            await store.RecordEventAsync(6, "publish", null, at.AddDays(1), ct);
            await store.RecordEventAsync(6, "start", null, at.AddDays(2), ct);
            // An older bottle without a publish event predates reliable instrumentation.
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "legacy-author", AuthorUserId = 7,
                Content = "old", CreatedAt = at.AddDays(-90) }, ct);
            await store.RecordEventAsync(7, "publish", null, at.AddDays(1), ct);
            await store.RecordEventAsync(7, "start", null, at.AddDays(2), ct);
            var comparison = await store.GetAuthorReturnComparisonAsync(rollout, at.AddDays(3), ct);
            Assert.Equal(new Application.Administration.AuthorReturnCohort(1, 1), comparison.Before);
            Assert.Equal(new Application.Administration.AuthorReturnCohort(2, 1), comparison.After);
            Assert.Equal(-50d, comparison.ChangePercentagePoints);
            var empty = await store.GetAuthorReturnComparisonAsync(new DateOnly(2026, 7, 4), at.AddDays(3), ct);
            Assert.Null(empty.ChangePercentagePoints);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ban_or_block_closes_blind_exchange_and_purges_photo(bool ban)
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-close-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-file", new string('A', 64), now, ct);
            if (ban) await store.SetBanWithAuditAsync(102, now.AddHours(1), "test", 900, now, ct);
            else await store.AddBlockAsync(102, 101, now, ct);
            Assert.Null(await store.GetCurrentAsync(101, now, ct));
            Assert.Null(await store.GetReviewPhotoFileIdAsync(id, 101, ct));
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM BlindExchangePhotos WHERE ExchangeId=$e";
            cmd.Parameters.AddWithValue("$e", id.ToString("D"));
            Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync(ct))!);
            cmd.CommandText = "SELECT COUNT(*) FROM BlindExchangeAudit WHERE ExchangeId=$e AND Action=$action";
            cmd.Parameters.AddWithValue("$action", ban ? "participant_banned" : "participants_blocked");
            Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync(ct))!);
            Assert.Equal(id, Assert.Single(await store.ListResettableExchangesAsync(ct)).Id);
            Assert.True(await store.ResetClosedExchangeAsync(id, 900, now, ct));
            Assert.Null(await store.GetCurrentAsync(101, now, ct));
            Assert.Null(await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct));
            if (ban)
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            else
                Assert.Null(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_review_hides_photos_when_participants_lose_eligibility()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-review-eligibility-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-file", new string('A', 64), now, ct);
            Assert.Single(await store.ListReviewQueueAsync(10, ct, 900));
            Assert.Equal("safe-file", await store.GetReviewPhotoFileIdAsync(id, 101, ct, 900));
            await store.BanAsync(102, now.AddHours(1), "test", ct);
            Assert.Empty(await store.ListReviewQueueAsync(10, ct, 900));
            Assert.Null(await store.GetReviewPhotoFileIdAsync(id, 101, ct, 900));
            Assert.False(await store.ReviewPhotoAsync(900, id, 101, true, now, ct));
            await store.UnbanAsync(102, ct);
            await store.AddBlockAsync(102, 101, now, ct);
            Assert.Empty(await store.ListReviewQueueAsync(10, ct, 900));
            Assert.False(await store.ReviewPhotoAsync(900, id, 101, true, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Reply_commit_checks_ban_at_transaction_time()
    {
        var directory = Directory.CreateTempSubdirectory("drift-reply-clock-").FullName;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var store = new SqliteStore(TestConnection(Path.Combine(directory, "test.db")), new FixedClock(now.AddHours(1)));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "reply-clock", AuthorUserId = 10, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var draft = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsReplying = true, ReplyThreadId = thread.Id, ReplyDraftId = draft, ReplyDraft = "hello" }, ct);
            // The caller's timestamp precedes the ban expiry; the transaction clock is authoritative.
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id,
                ReplyDraftId = draft, FromUserId = 20, ToUserId = 10, Content = "hello", CreatedAtUtc = now };
            await store.BanAsync(10, now.AddHours(2), "test", ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitReplyAsync(message, now, ct));
            await store.BanAsync(10, now.AddMinutes(30), "test", ct);
            await store.CommitReplyAsync(message, now, ct);
            var notice = Assert.Single(await store.GetDueConversationDeliveriesAsync(now.AddHours(1), 10, ct));
            Assert.True(await store.TryClaimConversationDeliveryAsync(notice.Id, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Authorized_reports_recheck_pickup_and_ban_but_allow_reporting_after_block()
    {
        var directory = Directory.CreateTempSubdirectory("drift-report-auth-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "report-auth", AuthorUserId = 10, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            Assert.False(await store.AddAuthorizedReportAsync(20, 10, bottle.Id, now, ct, "minor", [900]));
            await using (var db = new SqliteConnection(TestConnection(Path.Combine(directory, "test.db"))))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO Pickups(PickerUserId,BottleId,PickedAt) VALUES(20,$b,$at)";
                cmd.Parameters.AddWithValue("$b", bottle.Id.ToString("D"));
                cmd.Parameters.AddWithValue("$at", now.ToUniversalTime().ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await store.AddBlockAsync(20, 10, now, ct);
            await store.BanAsync(20, now.AddHours(1), "test", ct);
            Assert.False(await store.AddAuthorizedReportAsync(20, 10, bottle.Id, now, ct, "minor", [900]));
            Assert.Empty(await store.GetDueAsync(now, 10, ct));
            Assert.Empty(await store.ListReportsAsync(0, 10, ct));
            await store.UnbanAsync(20, ct);
            Assert.True(await store.AddAuthorizedReportAsync(20, 10, bottle.Id, now, ct, "minor", [900]));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static string TestConnection(string path)
        => new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();

    private static SqliteStore CreateStore(string path) => new(TestConnection(path));

    [Fact]
    public async Task Blind_review_rolls_back_when_admin_audit_fails()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER fail_audit BEFORE INSERT ON AdminAudit BEGIN SELECT RAISE(ABORT,'audit unavailable'); END;";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            var token = Assert.IsType<string>(await store.IssueReviewApprovalAsync(900, id, 101, now, ct));
            await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                await db.OpenAsync(ct);
                await using var change = db.CreateCommand();
                change.CommandText = "UPDATE BlindExchangePhotos SET Sha256=$sha WHERE ExchangeId=$e AND UserId=101";
                change.Parameters.AddWithValue("$sha", new string('B', 64));
                change.Parameters.AddWithValue("$e", id.ToString("D"));
                await change.ExecuteNonQueryAsync(ct);
                Assert.Null(await store.GetReviewApprovalAsync(900, id, 101, now, ct));
                Assert.False(await store.ApproveWithTokenAsync(900, token, now, ct));
                change.Parameters["$sha"].Value = new string('A', 64);
                await change.ExecuteNonQueryAsync(ct);
            }
            await store.ConfirmTelegramChecksAsync(900, token, now, ct);
            await Assert.ThrowsAsync<SqliteException>(() => store.ReviewPhotoAsync(900, id, 101, true, now, ct,
                approvalToken: token, checks: Application.BlindExchange.BlindReviewChecks.Required));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangePhotos WHERE Status='Pending'"));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangeAudit WHERE Action='photo_approved'"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_report_pages_return_distinct_pending_items()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-pages-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-pages", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsStoryDraft = true, Draft = bottle.Content }, ct);
            await store.PublishBottleAsync(bottle, now, TimeSpan.FromDays(7), ct);
            for (var user = 20; user < 23; user++)
            {
                await store.RecordPickupAsync(user, bottle.Id, now, ct);
                Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, user, "other", now, ct));
            }
            var first = await store.ListSegmentReportsAsync(2, ct);
            var second = await store.ListSegmentReportsAsync(2, ct, 2);
            Assert.Equal(2, first.Count);
            Assert.DoesNotContain(Assert.Single(second).Id, first.Select(r => r.Id));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Ban_and_unban_roll_back_if_admin_audit_is_unavailable()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-ban-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.BanAsync(10, now.AddDays(1), "existing", ct);
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER fail_audit BEFORE INSERT ON AdminAudit BEGIN SELECT RAISE(ABORT,'audit unavailable'); END;";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await Assert.ThrowsAsync<SqliteException>(() => store.SetBanWithAuditAsync(20, now.AddDays(1), "test", 900, now, ct));
            await Assert.ThrowsAsync<SqliteException>(() => store.SetBanWithAuditAsync(10, null, "test", 900, now, ct));
            Assert.Null(await store.GetBannedUntilAsync(20, ct));
            Assert.Equal(now.AddDays(1), await store.GetBannedUntilAsync(10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Photo_review_audit_failure_preserves_quarantine_and_quota()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-photo-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var original = new Bottle { Id = Guid.NewGuid(), BottleNo = "photo-a", AuthorUserId = 10, Content = "a", CreatedAt = now };
            var duplicate = new Bottle { Id = Guid.NewGuid(), BottleNo = "photo-b", AuthorUserId = 20, Content = "b", CreatedAt = now };
            var hash = new string('A', 64);
            var fingerprints = new[] { new string('A', 22) };
            await store.AddPhotoBottleAsync(original, "file-a", hash, fingerprints, ct);
            await store.AddPhotoBottleAsync(duplicate, "file-b", new string('B', 64), ["AAAAAAAAAAAAAAA5AAAAAA"], ct);
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE PhotoBottleRecords SET Status='Quarantined' WHERE BottleId=$b; CREATE TRIGGER fail_audit BEFORE INSERT ON AdminAudit BEGIN SELECT RAISE(ABORT,'audit unavailable'); END;";
                cmd.Parameters.AddWithValue("$b", duplicate.Id.ToString("D"));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await Assert.ThrowsAsync<SqliteException>(() => store.ResolvePhotoWithAuditAsync(duplicate.Id, true, 900, now, ct));
            await Assert.ThrowsAsync<SqliteException>(() => store.ResolvePhotoWithAuditAsync(duplicate.Id, false, 900, now, ct));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT IsDeleted FROM Bottles WHERE BottleNo='photo-b'"));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM PhotoBottleRecords WHERE Status='Quarantined'"));
            Assert.Equal(0, (await store.GetAsync(20, ct)).PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Admin_delete_and_feedback_resolution_roll_back_if_audit_fails()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-audit-rollback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "audit-test", AuthorUserId = 10, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var feedback = await store.AddFeedbackAsync(20, "建议", "test", now, ct);
            Assert.True(await store.AddReportAsync(20, 10, bottle.Id, now, ct));
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER fail_audit BEFORE INSERT ON AdminAudit BEGIN SELECT RAISE(ABORT,'audit unavailable'); END;";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await Assert.ThrowsAsync<SqliteException>(() => store.DeleteBottleWithAuditAsync(bottle.Id, 900, now, ct));
            await Assert.ThrowsAsync<SqliteException>(() => store.ResolveFeedbackWithAuditAsync(feedback, 900, now, ct));
            await Assert.ThrowsAsync<SqliteException>(() => store.ReviewReportAsync(bottle.Id, 10, 900, now, ct));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT IsDeleted FROM Bottles"));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT IsResolved FROM Feedback"));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ReportReviews"));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BottleReportReviewHistory"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Mature_conversion_metrics_respect_exact_seven_day_boundaries()
    {
        var directory = Directory.CreateTempSubdirectory("drift-metric-boundary-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "metrics.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var picked = now.AddDays(-10).AddTicks(1234);
            var story = new Bottle { Id = Guid.NewGuid(), BottleNo = "metric-story", AuthorUserId = 1,
                Content = "开头", CreatedAt = picked.AddDays(-1), IsStoryBottle = true };
            await store.SaveAsync(new UserState { UserId = 1, IsComposing = true, IsStoryDraft = true, Draft = "开头" }, ct);
            await store.PublishBottleAsync(story, story.CreatedAt, TimeSpan.FromMinutes(1), ct);
            for (var user = 2; user <= 4; user++)
            {
                await store.RecordEventAsync(user, "pickup", story.Id, picked, ct);
                var delta = user == 2 ? 0 : user == 3 ? 1 : -1;
                var at = user == 4 ? picked.AddTicks(delta) : picked.AddDays(7).AddTicks(delta);
                await store.RecordEventAsync(user, "reply", story.Id, at, ct);
                await store.RecordEventAsync(user, "story_continue", story.Id, at, ct);
            }
            var metrics = await store.GetProductAnalyticsAsync(now, ct);
            Assert.Equal(3, metrics.MatureStoryPickups);
            Assert.Equal(1, metrics.MatureStoryContinuers);
            Assert.Equal(100d / 3, metrics.ReplyRatePercent, 6);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Legacy_users_are_observed_without_bonus_or_new_registration_cohort()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-legacy-registration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow.AddDays(-10);
            await store.SaveAsync(new UserState { UserId = 10, PickupQuota = 7 }, ct);
            Assert.False(await store.RegisterUserAsync(10, now, 3, ct));
            Assert.False(await store.RegisterUserAsync(10, now, 3, ct));
            Assert.True(await store.RegisterUserAsync(20, now, 3, ct));
            Assert.Equal(7, (await store.GetAsync(10, ct)).PickupQuota);
            var metrics = await store.GetProductAnalyticsAsync(DateTimeOffset.UtcNow, ct);
            Assert.Equal(1, metrics.RegisteredUsers);
            Assert.Equal(1, metrics.DayOneCohortUsers);
            Assert.Equal(1, metrics.DaySevenCohortUsers);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Pickup_ring_wraps_and_still_excludes_ineligible_bottles()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-pickup-ring-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 3 }, ct);
            var eligible = new Bottle { Id = Guid.Empty, BottleNo = "ring-low", AuthorUserId = 10, Content = "可捞", CreatedAt = now };
            await store.AddAsync(eligible, ct);
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "ring-self", AuthorUserId = 20, Content = "自己", CreatedAt = now }, ct);
            var first = await store.TryPickupAsync(20, now, now.AddDays(-90), 10, false, ct);
            Assert.Equal(AtomicPickupFailure.None, first.Failure);
            Assert.Equal(eligible.Id, first.Bottle!.Id);
            var second = await store.TryPickupAsync(20, now.AddMinutes(2), now.AddDays(-90), 10, false, ct);
            Assert.Equal(AtomicPickupFailure.NoEligibleBottle, second.Failure);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("UPDATE BlindExchangePhotos SET Status='Pending' WHERE UserId=101")]
    [InlineData("UPDATE BlindExchangeInvites SET RevokedAtUtc='2026-01-01' WHERE UserId=101")]
    [InlineData("UPDATE BlindExchangeInvites SET ConsentVersion='legacy' WHERE UserId=101")]
    public async Task Blind_reveal_and_delivery_recheck_approved_photos_and_consent(string corrupt)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-recheck-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            Assert.True(await store.ConfirmRevealAsync(101, id, now, ct));
            Assert.True(await store.ConfirmRevealAsync(102, id, now, ct));
            var deliveries = await store.GetDueDeliveriesAsync(now, 10, ct);
            Assert.Equal(2, deliveries.Count);
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = corrupt;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Assert.False(await store.ConfirmRevealAsync(101, id, now, ct));
            Assert.Empty(await store.GetDueDeliveriesAsync(now, 10, ct));
            foreach (var delivery in deliveries) Assert.False(await store.TryClaimDeliveryAsync(delivery.Id, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Future_age_consent_cannot_grant_night_reward_or_pickup()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-clock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = new DateTimeOffset(2026, 12, 25, 16, 0, 0, TimeSpan.Zero);
        await store.ConfirmAgeForTestAsync(42, now.AddHours(1), ct);
            Assert.False(await store.HasAdultConsentAsync(42, now, ct));
            Assert.True(await store.HasAdultConsentAsync(42, now.AddHours(1), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ToggleReminderSubscriptionAsync(42, now, ct));
            await store.SaveAsync(new UserState { UserId = 42, PickupQuota = 2 }, ct);
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "night-clock", AuthorUserId = 10, Content = "夜海", CreatedAt = now, IsNightSea = true }, ct);
            Assert.False(await store.TryGrantParticipationRewardAsync(42, Application.NightSea.NightSeaPolicy.CycleDate(now), now, ct));
            Assert.Equal(AtomicPickupFailure.NightAccessDenied, (await store.TryPickupAsync(42, now, now.AddDays(-90), 10, true, ct)).Failure);
            Assert.Equal(2, (await store.GetAsync(42, ct)).PickupQuota);
            Assert.True(await store.TryGrantParticipationRewardAsync(42, Application.NightSea.NightSeaPolicy.CycleDate(now), now.AddHours(1), ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Author_bottle_list_reads_pool_and_story_flags()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-author-list-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "regular", AuthorUserId = 10, Content = "普通", CreatedAt = now }, ct);
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "night", AuthorUserId = 10, Content = "夜海", CreatedAt = now, IsNightSea = true }, ct);
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "story", AuthorUserId = 10, Content = "接龙", CreatedAt = now, IsStoryBottle = true }, ct);
            var bottles = (await store.ListByAuthorAsync(10, 0, 10, ct)).ToDictionary(b => b.BottleNo);
            Assert.False(bottles["regular"].IsNightSea || bottles["regular"].IsStoryBottle);
            Assert.True(bottles["night"].IsNightSea);
            Assert.True(bottles["story"].IsStoryBottle);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_remains_pickable_beyond_regular_bottle_limit_until_five_segments()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-pick-limit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var story = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-limit", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(story, ct);
            var regular = new Bottle { Id = Guid.NewGuid(), BottleNo = "regular-limit", AuthorUserId = 11, Content = "普通", CreatedAt = now };
            await store.AddAsync(regular, ct);
            for (var user = 20; user <= 23; user++)
            {
                await store.SaveAsync(new UserState { UserId = user, PickupQuota = 1 }, ct);
                var pickup = await store.TryPickupAsync(user, now.AddSeconds(user), now.AddDays(-90), 1, false, ct);
                Assert.Equal(AtomicPickupFailure.None, pickup.Failure);
                if (pickup.Bottle!.Id == regular.Id)
                {
                    await store.SaveAsync(new UserState { UserId = user + 100, PickupQuota = 1 }, ct);
                    pickup = await store.TryPickupAsync(user + 100, now.AddSeconds(user + 100), now.AddDays(-90), 1, false, ct);
                }
                Assert.Equal(story.Id, pickup.Bottle!.Id);
                var writer = pickup.Bottle.Id == story.Id && await store.HasPickedAsync(user, story.Id, ct) ? user : user + 100;
                await store.AppendAsync(story.Id, writer, "续写", now.AddSeconds(user + 101), ct);
            }
            await store.DeleteByIdAsync(regular.Id, regular.AuthorUserId, now, ct);
            await store.SaveAsync(new UserState { UserId = 999, PickupQuota = 1 }, ct);
            var closed = await store.TryPickupAsync(999, now.AddMinutes(5), now.AddDays(-90), 1, false, ct);
            Assert.Equal(AtomicPickupFailure.NoEligibleBottle, closed.Failure);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Report_and_block_events_are_persisted_with_unique_actions()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-risk-events-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottleId = Guid.NewGuid();
            Assert.True(await store.AddReportAsync(20, 10, bottleId, now, ct));
            Assert.False(await store.AddReportAsync(20, 10, bottleId, now, ct));
            Assert.True(await store.AddBlockAsync(20, 10, now, ct));
            Assert.False(await store.AddBlockAsync(20, 10, now, ct));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ProductEvents WHERE UserId=20 AND EventName='report'"));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ProductEvents WHERE UserId=20 AND EventName='block'"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public async Task Blind_photo_uncertain_delivery_never_requeues_and_requires_new_consent(bool? expiredLease)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-uncertain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, id, now, ct);
            await store.ConfirmRevealAsync(102, id, now, ct);
            var deliveries = await store.GetDueDeliveriesAsync(now, 10, ct);
            Assert.Equal(2, deliveries.Count);
            Assert.Empty(await store.GetDueDeliveriesAsync(now, 1, ct, [101]));
            Assert.False(await store.TryClaimDeliveryAsync(deliveries[0].Id, now, ct, [101]));
            Assert.False(await store.TryClaimDeliveryAsync(deliveries[1].Id, now, ct, [102]));
            if (expiredLease is null)
            {
                await using var db = new SqliteConnection(TestConnection(path));
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE BlindExchangeOutbox SET Attempts=1 WHERE Id=$id";
                cmd.Parameters.AddWithValue("$id", deliveries[0].Id);
                await cmd.ExecuteNonQueryAsync(ct);
                Assert.False(await store.TryClaimDeliveryAsync(deliveries[0].Id, now, ct));
                await store.CloseExpiredExchangesAsync(now, ct);
            }
            else
            {
                Assert.True(await store.TryClaimDeliveryAsync(deliveries[0].Id, now, ct));
                Assert.False(await store.TryClaimDeliveryAsync(deliveries[0].Id, now, ct));
                Assert.Equal(1, await ScalarIntForTest(path, $"SELECT Attempts FROM BlindExchangeOutbox WHERE Id={deliveries[0].Id}"));
                if (expiredLease.Value) await CreateStore(path).CloseExpiredExchangesAsync(now.AddMinutes(3), ct);
                else await store.MarkDeliveryUncertainAsync(deliveries[0].Id, now, ct);
            }
            Assert.Empty(await store.GetDueDeliveriesAsync(now.AddMinutes(4), 10, ct));
            Assert.False(await store.TryClaimDeliveryAsync(deliveries[1].Id, now.AddMinutes(4), ct));
            Assert.False(await store.TryClaimDeliveryAsync(deliveries[0].Id, now.AddMinutes(4), ct));
            Assert.Null(await store.GetCurrentAsync(101, now, ct));
            Assert.Equal("DeliveryUncertain", Assert.Single(await store.ListResettableExchangesAsync(ct)).Status);
            Assert.Equal(1, await store.GetUncertainBlindExchangesAsync(ct));
            Assert.Equal(1, (await store.GetDashboardAsync(now, ct)).UncertainBlindExchanges);
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangePhotos"));
            Assert.True(await store.ResetClosedExchangeAsync(id, 900, now.AddMinutes(4), ct));
            Assert.Equal(0, await store.GetUncertainBlindExchangesAsync(ct));
            Assert.True(await store.HasUnacceptedInviteAsync(101, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Concurrent_editing_and_feedback_can_only_start_one_flow()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-edit-start-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var starts = new[]
            {
                Task.Run(() => store.TryStartEditingAsync(new UserState { UserId = 42, IsComposing = true, ComposeDraftId = Guid.NewGuid() }, ct)),
                Task.Run(() => store.TryStartEditingAsync(new UserState { UserId = 42, IsReplying = true, ReplyThreadId = Guid.NewGuid(), ReplyDraftId = Guid.NewGuid() }, ct)),
                Task.Run(() => store.TryStartEditingAsync(new UserState { UserId = 42, IsContinuingStory = true, StoryBottleId = Guid.NewGuid(), StoryDraftId = Guid.NewGuid() }, ct)),
                Task.Run(() => store.TryStartFeedbackAsync(42, ct))
            };
            Assert.Single((await Task.WhenAll(starts)).Where(started => started));
            var state = await store.GetAsync(42, ct);
            Assert.Equal(1, new[] { state.IsComposing, state.IsReplying, state.IsContinuingStory, state.IsProvidingFeedback }.Count(active => active));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Alert_generation_migration_preserves_pending_ids_and_allows_new_cycles()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-alert-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottleId = Guid.NewGuid();
            await store.EnqueueAsync(11, bottleId, "minor", 1, [900], now, ct);
            var old = Assert.Single(await store.GetDueAsync(now, 10, ct));
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    ALTER TABLE AdminReportAlertOutbox RENAME TO OldAlerts;
                    CREATE TABLE AdminReportAlertOutbox(Id INTEGER PRIMARY KEY AUTOINCREMENT, ReporterUserId INTEGER NOT NULL, AdminUserId INTEGER NOT NULL, BottleId TEXT NOT NULL, Reason TEXT NOT NULL, DistinctReporterCount INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', Attempts INTEGER NOT NULL DEFAULT 0, AvailableAtUtc TEXT NOT NULL, SentAtUtc TEXT, UNIQUE(ReporterUserId,AdminUserId,BottleId,Reason));
                    INSERT INTO AdminReportAlertOutbox SELECT Id,ReporterUserId,AdminUserId,BottleId,Reason,DistinctReporterCount,CreatedAtUtc,Status,Attempts,AvailableAtUtc,SentAtUtc FROM OldAlerts;
                    DROP TABLE OldAlerts;
                    DELETE FROM SchemaMigrations WHERE MigrationId='20270108_report_alert_generations';
                    DELETE FROM SchemaMigrations WHERE MigrationId='20270123_story_alert_source';
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await store.InitializeAsync();
            Assert.Equal(old.Id, Assert.Single(await store.GetDueAsync(now, 10, ct)).Id);
            Assert.True(await store.TryClaimAsync(old.Id, now, ct));
            await store.CompleteAsync(old.Id, now, ct);
            await store.EnqueueAsync(11, bottleId, "minor", 1, [900], now.AddSeconds(1), ct);
            Assert.NotEqual(old.Id, Assert.Single(await store.GetDueAsync(now.AddSeconds(1), 10, ct)).Id);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Severe_alert_from_new_review_cycle_survives_old_delivery_completion()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-alert-generation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = id, BottleNo = "alert-generation", AuthorUserId = 50, Content = "test", CreatedAt = now }, ct);
            Assert.True(await store.AddReportAsync(11, 50, id, now, ct, "minor", [900]));
            var old = Assert.Single(await store.GetDueAsync(now, 10, ct));
            Assert.True(await store.TryClaimAsync(old.Id, now, ct));
            Assert.True(await store.CanDeliverAsync(old.Id, ct));
            var report = Assert.Single(await store.ListReportsAsync(0, 10, ct));
            Assert.True(await store.ReviewReportAsync(id, 50, 900, now.AddSeconds(1), ct, report.Revision));
            Assert.False(await store.CanDeliverAsync(old.Id, ct));
            Assert.True(await store.AddReportAsync(12, 50, id, now.AddSeconds(2), ct, "minor", [900]));
            var next = Assert.Single(await store.GetDueAsync(now.AddSeconds(3), 10, ct));
            Assert.NotEqual(old.Id, next.Id);
            await store.CompleteAsync(old.Id, now.AddSeconds(3), ct);
            await store.RetryAsync(old.Id, now.AddSeconds(3), ct);
            Assert.Equal(next.Id, Assert.Single(await store.GetDueAsync(now.AddSeconds(4), 10, ct)).Id);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Bottle_review_rejects_stale_revision_after_escalation_or_reopening()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-report-revision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = id, BottleNo = "revision", AuthorUserId = 50, Content = "test", CreatedAt = now }, ct);
            Assert.True(await store.AddReportAsync(11, 50, id, now, ct));
            var first = Assert.Single(await store.ListReportsAsync(0, 10, ct));
            Assert.True(await store.AddReportAsync(11, 50, id, now.AddSeconds(1), ct, "minor"));
            Assert.False(await store.ReviewReportAsync(id, 50, 900, now.AddSeconds(2), ct, first.Revision));
            var second = Assert.Single(await store.ListReportsAsync(0, 10, ct));
            Assert.True(await store.ReviewReportAsync(id, 50, 900, now.AddSeconds(2), ct, second.Revision));
            Assert.False(await store.AddReportAsync(11, 50, id, now.AddSeconds(3), ct));
            Assert.True(await store.AddReportAsync(13, 50, id, now.AddSeconds(3), ct));
            Assert.False(await store.ReviewReportAsync(id, 50, 900, now.AddSeconds(4), ct, second.Revision));
            Assert.Single(await store.ListReportsAsync(0, 10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Banned_recipient_cannot_report_or_escalate_message()
    {
        var directory = Directory.CreateTempSubdirectory("drift-message-ban-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var now = DateTimeOffset.UtcNow;
            var store = new SqliteStore(TestConnection(path), new FixedClock(now));
            var ct = CancellationToken.None;
            await store.InitializeAsync();
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "message-ban", AuthorUserId = 11, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 11, 22, now, ct);
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            foreach (var id in new[] { first, second })
                await store.AddAsync(new ConversationMessage { Id = id, ThreadId = thread.Id, FromUserId = 22, ToUserId = 11, Content = "test", CreatedAtUtc = now }, ct);
            Assert.True(await store.AddConversationReportAsync(11, first, "other", now, ct));
            await store.SetBanWithAuditAsync(11, now.AddDays(1), "test", 900, now, ct);
            Assert.False(await store.AddConversationReportAsync(11, first, "minor", now.AddDays(2), ct, [900]));
            Assert.False(await store.AddConversationReportAsync(11, second, "violence", now.AddDays(2), ct, [900]));
            Assert.Empty(await store.GetDueConversationAlertsAsync(now, ct));
            await store.SetBanWithAuditAsync(11, null, "", 900, now, ct);
            Assert.True(await store.AddConversationReportAsync(11, first, "minor", now, ct, [900]));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Message_report_can_escalate_and_reopen_without_losing_review_history()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-message-cycle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "message-cycle", AuthorUserId = 11, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 11, 22, now, ct);
            var messageId = Guid.NewGuid();
            await store.AddAsync(new ConversationMessage { Id = messageId, ThreadId = thread.Id, FromUserId = 22, ToUserId = 11, Content = "test", CreatedAtUtc = now }, ct);
            Assert.True(await store.AddConversationReportAsync(11, messageId, "other", now, ct));
            var old = Assert.Single(await store.ListConversationReportsAsync(0, 10, ct));
            Assert.True(await store.AddConversationReportAsync(11, messageId, "minor", now, ct, [900, 900, 0]));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ProductEvents WHERE EventName='report' AND UserId=11"));
            var alert = Assert.Single(await store.GetDueConversationAlertsAsync(now, ct));
            Assert.Equal(messageId, alert.MessageId);
            Assert.True(await store.TryClaimConversationAlertAsync(alert.Id, now, ct));
            Assert.True(await store.CanDeliverConversationAlertAsync(alert.Id, ct));
            await store.RetryConversationAlertAsync(alert.Id, now, ct);
            Assert.Empty(await store.GetDueConversationAlertsAsync(now, ct));
            Assert.Equal(1, await store.GetOverdueSevereReportAlertsAsync(now, ct));
            Assert.False(await store.ResolveConversationReportAsync(old.Id, 900, false, now, ct));
            Assert.False(await store.AddConversationReportAsync(11, messageId, "violence", now, ct));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ProductEvents WHERE EventName='report' AND UserId=11"));
            var first = Assert.Single(await store.ListConversationReportsAsync(0, 10, ct));
            Assert.Equal("minor", first.Reason);
            Assert.True(await store.ResolveConversationReportAsync(first.Id, 900, false, now, ct));
            Assert.False(await store.CanDeliverConversationAlertAsync(alert.Id, ct));
            Assert.Empty(await store.GetDueConversationAlertsAsync(now.AddMinutes(6), ct));
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    ALTER TABLE MessageReports RENAME TO OldMessageReports;
                    CREATE TABLE MessageReports(Id INTEGER PRIMARY KEY AUTOINCREMENT, MessageId TEXT NOT NULL, ThreadId TEXT NOT NULL, ReporterUserId INTEGER NOT NULL, Reason TEXT NOT NULL, ReportedAtUtc TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', ReviewedBy INTEGER, ReviewedAtUtc TEXT, UNIQUE(MessageId,ReporterUserId));
                    INSERT INTO MessageReports SELECT * FROM OldMessageReports WHERE Status<>'Superseded';
                    DROP TABLE OldMessageReports;
                    DELETE FROM SchemaMigrations WHERE MigrationId='20270107_message_report_review_cycles';
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await store.InitializeAsync();
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM MessageReports WHERE Status='Retained' AND ReviewedBy=900"));
            Assert.False(await store.AddConversationReportAsync(11, messageId, "violence", now.AddMinutes(1), ct));
            Assert.Empty(await store.ListConversationReportsAsync(0, 10, ct));
            Assert.False(await store.ResolveConversationReportAsync(first.Id, 900, true, now.AddMinutes(2), ct));
            Assert.False(await store.AddConversationReportAsync(11, messageId, "other", now, ct));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM MessageReports WHERE ReviewedBy=900"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_report_migration_preserves_legacy_history_and_allows_new_reviews()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "legacy-report", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "other", now, ct));
            var report = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ResolveSegmentReportAsync(report.Id, 900, false, now, ct));
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    ALTER TABLE StorySegmentReports RENAME TO OldReports;
                    CREATE TABLE StorySegmentReports(Id INTEGER PRIMARY KEY AUTOINCREMENT, BottleId TEXT NOT NULL, Sequence INTEGER NOT NULL, ReporterUserId INTEGER NOT NULL, Reason TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', CreatedAtUtc TEXT NOT NULL, ReviewedBy INTEGER, ReviewedAtUtc TEXT, UNIQUE(BottleId,Sequence,ReporterUserId));
                    INSERT INTO StorySegmentReports SELECT * FROM OldReports;
                    DROP TABLE OldReports;
                    DELETE FROM SchemaMigrations WHERE MigrationId='20270105_story_report_review_cycles';
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await store.InitializeAsync();
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM StorySegmentReports WHERE Status='Retained' AND ReviewedBy=900"));
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct));
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 30, "minor", now, ct));
            Assert.Equal(2, await ScalarIntForTest(path, "SELECT COUNT(*) FROM StorySegmentReports"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Retaining_one_message_report_keeps_other_pending_risks_and_alerts()
    {
        var directory = Directory.CreateTempSubdirectory("drift-message-review-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "bottle");
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id,
                FromUserId = 20, ToUserId = 10, Content = "test", CreatedAtUtc = now };
            await store.AddAsync(message, ct);
            Assert.True(await store.AddConversationReportAsync(10, message.Id, "minor", now, ct, [900]));
            // Legacy databases may contain multiple pending reports for the same message.
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO MessageReports(MessageId,ThreadId,ReporterUserId,Reason,ReportedAtUtc) VALUES($m,$t,11,'other',$at)";
                cmd.Parameters.AddWithValue("$m", message.Id.ToString("D"));
                cmd.Parameters.AddWithValue("$t", thread.Id.ToString("D"));
                cmd.Parameters.AddWithValue("$at", now.ToUniversalTime().ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            var reports = await store.ListConversationReportsAsync(0, 10, ct);
            var other = reports.Single(r => r.Reason == "other");
            var alert = Assert.Single(await store.GetDueConversationAlertsAsync(now, ct));
            Assert.True(await store.ResolveConversationReportAsync(other.Id, 900, false, now, ct));
            Assert.Equal("minor", Assert.Single(await store.ListConversationReportsAsync(0, 10, ct)).Reason);
            Assert.Equal(alert.Id, Assert.Single(await store.GetDueConversationAlertsAsync(now, ct)).Id);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_reports_can_escalate_and_reopen_after_review_without_losing_history()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-report-cycle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "report-cycle", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "other", now, ct, [900]));
            var old = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct, [900]));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ProductEvents WHERE EventName='report' AND UserId=20"));
            Assert.Single(await store.GetDueAsync(now, 10, ct));
            Assert.False(await store.ResolveSegmentReportAsync(old.Id, 900, false, now, ct));
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct, [900]));
            var first = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.Equal("minor", first.Reason);
            Assert.True(await store.ResolveSegmentReportAsync(first.Id, 900, false, now, ct));
            Assert.Empty(await store.GetDueAsync(now, 10, ct));
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 20, "violence", now.AddMinutes(1), ct, [900]));
            Assert.NotNull(await store.GetAsync(bottle.Id, now, ct));
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 30, "violence", now.AddMinutes(1), ct, [900]));
            var second = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.NotEqual(first.Id, second.Id);
            Assert.Null(await store.GetAsync(bottle.Id, now, ct));
            Assert.Equal(3, await ScalarIntForTest(path, "SELECT COUNT(*) FROM StorySegmentReports"));
            Assert.True(await store.ResolveSegmentReportAsync(second.Id, 900, false, now.AddMinutes(2), ct));
            Assert.Empty(await store.GetDueAsync(now.AddHours(1), 10, ct));
            Assert.NotNull(await store.GetAsync(bottle.Id, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Reply_commit_replay_does_not_send_a_new_draft_or_duplicate_outbox()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-reply-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "bottle");
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var draft = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsReplying = true, ReplyThreadId = thread.Id,
                ReplyDraftId = draft, ReplyDraft = "first" }, ct);
            var message = new Domain.Conversations.ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id,
                ReplyDraftId = draft, FromUserId = 20, ToUserId = 10, Content = "first", CreatedAtUtc = now };
            await store.CommitReplyAsync(message, now, ct);
            var next = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsReplying = true, ReplyThreadId = thread.Id,
                ReplyDraftId = next, ReplyDraft = "second" }, ct);
            store = CreateStore(path);
            await store.CommitReplyAsync(message, now, ct);
            Assert.Equal(message.Id, (await store.FindCommittedReplyAsync(20, draft, ct))?.Id);
            Assert.Null(await store.FindCommittedReplyAsync(10, draft, ct));
            Assert.Equal(next, (await store.GetAsync(20, ct)).ReplyDraftId);
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM Messages"));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ConversationMessageOutbox"));
            var service = new Application.Conversations.ConversationService(new FixedClock(now), store, store, store,
                store, store, store, store);
            await store.AddBlockAsync(10, 20, now, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CommitSendAsync(20, ct, draft));
            Assert.Equal(next, (await store.GetAsync(20, ct)).ReplyDraftId);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Cooldown_replay_cannot_pick_after_waiting_or_grant_next_cycle_reward()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-cooldown-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.Parse("2026-12-25T16:30:00Z");
        await store.ConfirmAgeForTestAsync(10, now, ct);
        await store.ConfirmAgeForTestAsync(20, now, ct);
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 3, LastPickupAtUtc = now }, ct);
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "cooldown", AuthorUserId = 10,
                Content = "hello", CreatedAt = now, IsNightSea = true }, ct);
            var first = await store.TryPickupAsync(20, now, now.AddDays(-90), 10, true, ct, 77);
            Assert.Equal(AtomicPickupFailure.Cooldown, first.Failure);
            Assert.True(first.RewardGranted);
            var replay = await store.TryPickupAsync(20, now.AddDays(1), now.AddDays(-89), 10, true, ct, 77);
            Assert.Equal(AtomicPickupFailure.Cooldown, replay.Failure);
            Assert.False(replay.RewardGranted);
            Assert.Equal(4, (await store.GetAsync(20, ct)).PickupQuota);
            var next = await store.TryPickupAsync(20, now.AddDays(1), now.AddDays(-89), 10, true, ct, 78);
            Assert.Equal(AtomicPickupFailure.None, next.Failure);
            Assert.True(next.RewardGranted);
            Assert.Equal(4, (await store.GetAsync(20, ct)).PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Night_pickup_replay_cannot_claim_a_second_nights_reward()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.Parse("2026-12-25T16:30:00Z");
        await store.ConfirmAgeForTestAsync(20, now, ct);
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 0 }, ct);
            var first = await store.TryPickupAsync(20, now, now.AddDays(-90), 10, true, ct, 55);
            Assert.True(first.RewardGranted);
            Assert.Equal(1, (await store.GetAsync(20, ct)).PickupQuota);
            var replay = await store.TryPickupAsync(20, now.AddDays(1), now.AddDays(-89), 10, true, ct, 55);
            Assert.False(replay.RewardGranted);
            Assert.Equal(1, (await store.GetAsync(20, ct)).PickupQuota);
            var next = await store.TryPickupAsync(20, now.AddDays(1), now.AddDays(-89), 10, true, ct, 56);
            Assert.True(next.RewardGranted);
            Assert.Equal(2, (await store.GetAsync(20, ct)).PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Empty_night_pickup_replay_does_not_inflate_metrics_or_select_a_new_bottle()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-empty-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.Parse("2026-12-25T16:30:00Z");
        await store.ConfirmAgeForTestAsync(10, now, ct);
        await store.ConfirmAgeForTestAsync(20, now, ct);
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 3 }, ct);
            Assert.Equal(AtomicPickupFailure.NoEligibleBottle,
                (await store.TryPickupAsync(20, now, now.AddDays(-90), 10, true, ct, 55)).Failure);
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "night-replay", AuthorUserId = 10,
                Content = "new", CreatedAt = now, IsNightSea = true }, ct);
            store = CreateStore(path);
            Assert.Equal(AtomicPickupFailure.NoEligibleBottle,
                (await store.TryPickupAsync(20, now, now.AddDays(-90), 10, true, ct, 55)).Failure);
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ProductEvents WHERE EventName='night_sea_pool_empty'"));
            Assert.Equal(4, (await store.GetAsync(20, ct)).PickupQuota);
            Assert.Equal(AtomicPickupFailure.None,
                (await store.TryPickupAsync(20, now, now.AddDays(-90), 10, true, ct, 56)).Failure);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Empty_pickups_count_as_interactions_once_even_on_replay()
    {
        var directory = Directory.CreateTempSubdirectory("drift-empty-metrics-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var open = DateTimeOffset.Parse("2026-06-30T15:00:00Z");
            await store.ConfirmAgeForTestAsync(20, open, ct);
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 5 }, ct);
            Assert.Equal(AtomicPickupFailure.NoEligibleBottle, (await store.TryPickupAsync(20, open.AddMinutes(-1), open.AddDays(-90), 10, false, ct, 1)).Failure);
            Assert.Equal(AtomicPickupFailure.NoEligibleBottle, (await store.TryPickupAsync(20, open, open.AddDays(-90), 10, true, ct, 2)).Failure);
            await store.TryPickupAsync(20, open, open.AddDays(-90), 10, true, ct, 2);
            var metrics = await store.GetProductAnalyticsAsync(open.AddMinutes(1), ct);
            Assert.Equal(2, metrics.SevenDayInteractionActions);
            Assert.Equal(1, metrics.SevenDayNightWindowActions);
            Assert.Equal(50, metrics.NightWindowActionPercent);
            Assert.Equal(1, metrics.SevenDayNightSeaEmptyPickups);
            Assert.Equal(1, metrics.DailyActiveUsers);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Pickup_replay_spends_once_and_rechecks_moderation_and_blocks()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-pickup-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "hello");
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 3 }, ct);
            var results = await Task.WhenAll(Enumerable.Range(0, 6)
                .Select(_ => store.TryPickupAsync(20, now, now.AddDays(-90), 10, false, ct, 123)));
            Assert.All(results, r => Assert.Equal(bottle.Id, r.Bottle?.Id));
            Assert.Equal(2, (await store.GetAsync(20, ct)).PickupQuota);
            Assert.Equal(1, await store.CountPickupsAsync(bottle.Id, ct));
            store = CreateStore(path);
            Assert.Equal(bottle.Id, (await store.TryPickupAsync(20, now.AddMinutes(2), now.AddDays(-90), 10, false, ct, 123)).Bottle?.Id);
            await store.AddBlockAsync(20, 10, now, ct);
            Assert.Equal(AtomicPickupFailure.ReplayUnavailable,
                (await store.TryPickupAsync(20, now, now.AddDays(-90), 10, false, ct, 123)).Failure);
            Assert.Equal(2, (await store.GetAsync(20, ct)).PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Pickup_replay_respects_legacy_block_list()
    {
        var directory = Directory.CreateTempSubdirectory("drift-legacy-replay-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "hello");
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 3 }, ct);
            Assert.Equal(bottle.Id, (await store.TryPickupAsync(20, now, now.AddDays(-90), 10, false, ct, 123)).Bottle?.Id);
            var state = await store.GetAsync(20, ct);
            state.BlockedUserIds.Add(10);
            await store.SaveAsync(state, ct);
            Assert.Equal(AtomicPickupFailure.ReplayUnavailable,
                (await store.TryPickupAsync(20, now.AddMinutes(2), now.AddDays(-90), 10, false, ct, 123)).Failure);
            Assert.Equal(2, (await store.GetAsync(20, ct)).PickupQuota);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pickup_replay_and_delivery_respect_reverse_legacy_blocks(bool storyParticipant)
    {
        var directory = Directory.CreateTempSubdirectory("drift-reverse-legacy-block-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-block", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = storyParticipant };
            await store.AddAsync(bottle, ct);
            if (storyParticipant)
            {
                await store.RecordPickupAsync(30, bottle.Id, now, ct);
                await store.AppendAsync(bottle.Id, 30, "next", now, ct);
            }
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 3 }, ct);
            Assert.Equal(bottle.Id, (await store.TryPickupAsync(20, now, now.AddDays(-90), 10, false, ct, 123)).Bottle?.Id);
            Assert.True(await store.CanDeliverPickupAsync(20, bottle.Id, false, now, now.AddDays(-90), ct));
            await store.SaveAsync(new UserState { UserId = storyParticipant ? 30 : 10, BlockedUserIds = [20] }, ct);
            Assert.False(await store.CanDeliverPickupAsync(20, bottle.Id, false, now, now.AddDays(-90), ct));
            Assert.Equal(AtomicPickupFailure.ReplayUnavailable,
                (await store.TryPickupAsync(20, now.AddMinutes(2), now.AddDays(-90), 10, false, ct, 123)).Failure);
            Assert.Equal(2, (await store.GetAsync(20, ct)).PickupQuota);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Feedback_replay_returns_original_id_without_new_notifications()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-feedback-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.SaveAsync(new UserState { UserId = 20, IsProvidingFeedback = true }, ct);
            var ids = await Task.WhenAll(Enumerable.Range(0, 5)
                .Select(_ => store.SubmitFeedbackDraftAsync(20, "suggestion", 123, now, ct, [900])));
            Assert.Single(ids.Distinct());
            Assert.False((await store.GetAsync(20, ct)).IsProvidingFeedback);
            store = CreateStore(path);
            Assert.True(await store.HasProcessedTextAsync(20, 123, ct));
            Assert.Equal(ids[0], await store.SubmitFeedbackDraftAsync(20, "suggestion", 123, now, ct, [900]));
            Assert.Single(await store.ListFeedbackAsync(0, 10, true, ct));
            Assert.Single(await store.GetDueFeedbackNotificationsAsync(now.AddMinutes(1), 10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Draft_message_receipts_deduplicate_retries_across_modes_and_restarts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-draft-receipts-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var compose = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsComposing = true, ComposeDraftId = compose }, ct);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.AppendComposeDraftAsync(20, compose, "hello", 20, 100, ct)));
            await store.AppendComposeDraftAsync(20, compose, "hello", 20, 101, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendComposeDraftAsync(20, compose, new string('x', 30), 20, 102, ct));
            store = CreateStore(path);
            Assert.Equal("hello\nhello", (await store.GetAsync(20, ct)).Draft);
            await store.AppendComposeDraftAsync(20, compose, "ok", 20, 102, ct);
            Assert.Equal("hello\nhello\nok", (await store.GetAsync(20, ct)).Draft);

            var bottle = await AddBottle(store, 10, now, "reply");
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var reply = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsReplying = true, ReplyThreadId = thread.Id, ReplyDraftId = reply }, ct);
            await store.AppendReplyDraftAsync(20, reply, "replayed", ct, 100);
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => store.AppendReplyDraftAsync(20, reply, "reply", ct, 103)));
            Assert.Equal("reply", (await store.GetAsync(20, ct)).ReplyDraft);

            var storyBottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "receipt-story", AuthorUserId = 10, Content = "start", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(storyBottle, ct);
            await store.RecordPickupAsync(20, storyBottle.Id, now, ct);
            var storyDraft = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsContinuingStory = true, StoryBottleId = storyBottle.Id, StoryDraftId = storyDraft }, ct);
            await store.AppendDraftAsync(storyBottle.Id, 20, "replayed", now, ct, storyDraft, 103);
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => store.AppendDraftAsync(storyBottle.Id, 20, "next", now, ct, storyDraft, 104)));
            Assert.Equal("next", (await store.GetAsync(20, ct)).StoryDraft);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_draft_id_prevents_stale_submit_cancel_and_append()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-draft-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "draft-id", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var oldId = Guid.NewGuid();
            var newId = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsContinuingStory = true, StoryBottleId = bottle.Id, StoryDraftId = newId, StoryDraftSegmentCount = 1, StoryDraft = "续写" }, ct);
            Assert.False(await store.CancelDraftAsync(20, oldId, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitDraftAsync(bottle.Id, 20, oldId, "续写", now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendDraftAsync(bottle.Id, 20, "旧内容", now, ct, oldId));
            await store.AppendDraftAsync(bottle.Id, 20, "下一句", now, ct, newId);
            var story = await store.SubmitDraftAsync(bottle.Id, 20, newId, "续写\n下一句", now, ct);
            Assert.Equal(2, story.Segments.Count);
            Assert.False(await store.CancelDraftAsync(20, newId, ct));
            Assert.Null((await store.GetAsync(20, ct)).StoryDraftId);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_completion_notifications_wait_for_review_and_cancel_on_deletion()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-notice-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-notice", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            var closedAt = now.AddDays(7);
            await store.CloseExpiredAsync(closedAt, ct);
            var notice = Assert.Single(await store.GetDueCompletionNotificationsAsync(closedAt, 10, ct));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", closedAt, ct));
            Assert.Empty(await store.GetDueCompletionNotificationsAsync(closedAt, 10, ct));
            Assert.False(await store.TryClaimStoryNotificationAsync(notice.Id, closedAt, ct));
            var report = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ResolveSegmentReportAsync(report.Id, 900, false, closedAt, ct));
            Assert.Single(await store.GetDueCompletionNotificationsAsync(closedAt, 10, ct));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 30, "violence", closedAt, ct));
            report = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ResolveSegmentReportAsync(report.Id, 900, true, closedAt, ct, report.Revision));
            Assert.False(await store.TryClaimStoryNotificationAsync(notice.Id, closedAt, ct));
            Assert.Empty(await store.GetDueCompletionNotificationsAsync(closedAt, 10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Stale_reply_draft_buttons_cannot_cancel_or_commit_a_new_draft_in_same_thread()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-reply-draft-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 101, now, "draft");
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, ct);
            var oldDraft = Guid.NewGuid();
            var newDraft = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 102, IsReplying = true, ReplyThreadId = thread.Id, ReplyDraftId = newDraft, ReplyDraft = "new" }, ct);
            Assert.False(await store.CancelReplyAsync(102, oldDraft, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendReplyDraftAsync(102, oldDraft, "stale", ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitReplyAsync(new Domain.Conversations.ConversationMessage
            {
                Id = Guid.NewGuid(), ThreadId = thread.Id, ReplyDraftId = oldDraft, FromUserId = 102, ToUserId = 101, Content = "new", CreatedAtUtc = now
            }, now, ct));
            Assert.Equal(newDraft, (await store.GetAsync(102, ct)).ReplyDraftId);
            await store.AppendReplyDraftAsync(102, newDraft, "next", ct);
            Assert.Equal("new\nnext", (await store.GetAsync(102, ct)).ReplyDraft);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(i => store.AppendReplyDraftAsync(102, newDraft, $"line-{i}", ct)));
            Assert.Equal(10, (await store.GetAsync(102, ct)).ReplyDraft.Split('\n').Distinct().Count());
            Assert.True(await store.CancelReplyAsync(102, newDraft, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendReplyDraftAsync(102, newDraft, "late", ct));
            Assert.False((await store.GetAsync(102, ct)).IsReplying);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Night_empty_pickups_are_recorded_atomically_without_spending_quota()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.Parse("2026-12-25T15:30:00Z");
        await store.ConfirmAgeForTestAsync(31, now, ct);
            await store.SaveAsync(new UserState { UserId = 31, PickupQuota = 2 }, ct);
            var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
                store.TryPickupAsync(31, now, now.AddDays(-1), 10, true, ct)));
            Assert.All(attempts, result => Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.NoEligibleBottle, result.Failure));
            Assert.Equal(3, (await store.GetAsync(31, ct)).PickupQuota);
            Assert.Equal(8, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ProductEvents WHERE EventName='night_sea_pool_empty'"));
            await store.TryPickupAsync(31, now.AddHours(-1), now.AddDays(-1), 10, true, ct);
            Assert.Equal(8, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ProductEvents WHERE EventName='night_sea_pool_empty'"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task First_publish_return_metric_counts_unique_mature_authors_on_next_utc_day()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-author-retention-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.Parse("2027-01-15T12:00:00Z");
            await store.RecordEventAsync(1, "publish", null, now.AddDays(-4), ct);
            await store.RecordEventAsync(1, "publish", null, now.AddDays(-3), ct);
            await store.RecordEventAsync(1, "start", null, now.AddDays(-3), ct);
            await store.RecordEventAsync(2, "publish", null, now.AddDays(-3), ct);
            await store.RecordEventAsync(2, "start", null, now.AddDays(-2).AddHours(1), ct);
            await store.RecordEventAsync(3, "publish", null, now.AddDays(-1), ct);
            await store.RecordEventAsync(4, "publish", null, now.AddDays(1), ct);
            await store.RecordEventAsync(5, "publish", null, now.AddDays(-60), ct);
            await store.RecordEventAsync(5, "publish", null, now.AddDays(-4), ct);
            await store.RecordEventAsync(5, "start", null, now.AddDays(-3), ct);
            var metrics = await store.GetProductAnalyticsAsync(now, ct);
            Assert.Equal(2, metrics.FirstPublishMatureAuthors);
            Assert.Equal(2, metrics.FirstPublishNextDayAuthors);
            Assert.Equal(100, metrics.FirstPublishNextDayReturnPercent);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Legacy_block_migration_preserves_existing_and_rejects_invalid_ids()
    {
        var directory = Directory.CreateTempSubdirectory("drift-block-migration-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO UserStates VALUES(10,'{"blockedUserIds":[10,20,20,-1,"30",null]}'),(11,'bad json');
                    INSERT INTO Blocks VALUES(10,21,'original');
                    DELETE FROM SchemaMigrations WHERE MigrationId='20270125_legacy_user_blocks';
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            await store.InitializeAsync();
            await store.InitializeAsync();
            Assert.True(await store.IsBlockedAsync(10, 20, CancellationToken.None));
            Assert.True(await store.IsBlockedAsync(10, 21, CancellationToken.None));
            Assert.False(await store.IsBlockedAsync(10, 10, CancellationToken.None));
            Assert.False(await store.IsBlockedAsync(10, 30, CancellationToken.None));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM Blocks WHERE BlockedAt='original'"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Legacy_story_alert_migration_cancels_only_reviewed_story_alerts()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-alert-migration-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            foreach (var reviewed in new[] { false, true })
            {
                var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = Guid.NewGuid().ToString("N"), AuthorUserId = 10, Content = "story", CreatedAt = now, IsStoryBottle = true };
                await store.AddAsync(bottle, ct);
                await store.RecordPickupAsync(20, bottle.Id, now, ct);
                Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct, [900]));
                if (reviewed) Assert.True(await store.ResolveSegmentReportAsync((await store.ListSegmentReportsAsync(10, ct)).Single(r => r.BottleId == bottle.Id).Id, 900, false, now, ct));
            }
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    UPDATE AdminReportAlertOutbox SET Source='bottle';
                    UPDATE AdminReportAlertOutbox SET Status='Pending' WHERE Status='Cancelled';
                    DELETE FROM SchemaMigrations WHERE MigrationId='20270124_legacy_story_alert_source';
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await CreateStore(path).InitializeAsync();
            Assert.Equal(2, await ScalarIntForTest(path, "SELECT COUNT(*) FROM AdminReportAlertOutbox WHERE Source='story'"));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM AdminReportAlertOutbox WHERE Status='Cancelled'"));
            Assert.Single(await store.GetDueAsync(now, 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_alert_timestamp_migration_uses_report_creation_not_retry_time()
    {
        var directory = Directory.CreateTempSubdirectory("drift-alert-time-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid().ToString("D");
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    ALTER TABLE BlindRiskAlerts DROP COLUMN CreatedAtUtc;
                    DELETE FROM SchemaMigrations WHERE MigrationId='20270122_blind_alert_creation';
                    INSERT INTO BlindExchangeReports(ExchangeId,ReporterUserId,Reason,CreatedAtUtc) VALUES($id,101,'minor',$created);
                    INSERT INTO BlindRiskAlerts(ExchangeId,AdminUserId,Reason,AvailableAtUtc) VALUES($id,900,'minor',$retry);
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$created", now.AddHours(-1).ToString("O"));
                cmd.Parameters.AddWithValue("$retry", now.AddMinutes(5).ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await CreateStore(path).InitializeAsync();
            Assert.Equal(1, await store.GetOverdueSevereReportAlertsAsync(now.AddMinutes(-30), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_legacy_consent_migration_withdraws_exchange_and_requires_fresh_consent()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            await store.SubmitPhotoAsync(id, 101, "a", new string('A', 64), now, ct);
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE BlindExchangeInvites SET ConsentVersion='legacy' WHERE UserId=101; DELETE FROM SchemaMigrations WHERE MigrationId='20270104_blind_own_photo_consent'";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await CreateStore(path).InitializeAsync();
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangePhotos"));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangeMembers"));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangeInvites WHERE AcceptedAtUtc IS NOT NULL"));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchanges WHERE Status='Withdrawn'"));
            Assert.Null(await store.GetCurrentAsync(101, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Pickup_rolls_back_quota_and_notification_when_activity_write_fails()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-activity-atomic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "atomic");
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 2 }, ct);
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER fail_activity BEFORE INSERT ON ProductEvents BEGIN SELECT RAISE(ABORT,'test failure'); END";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await Assert.ThrowsAsync<SqliteException>(() => store.TryPickupAsync(20, now, now.AddDays(-1), 10, false, ct));
            Assert.False(await store.HasPickedAsync(20, bottle.Id, ct));
            Assert.Equal(2, (await store.GetAsync(20, ct)).PickupQuota);
            Assert.Empty(await store.ListAuthorTimelineAsync(10, 0, 10, ct));
            Assert.Empty(await store.GetDueNotificationsAsync(now.AddHours(1), 10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Activity_notification_expired_leases_stop_after_five_claims()
    {
        var directory = Directory.CreateTempSubdirectory("drift-activity-lease-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "activity-lease", AuthorUserId = 10, Content = "start", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            await store.RecordBottleEventAsync(20, bottle.Id, "pickup", now, ct);
            var item = Assert.Single(await store.GetDueNotificationsAsync(now.AddHours(1), 10, ct));
            now = now.AddHours(1);
            for (var i = 0; i < 5; i++)
            {
                store = CreateStore(path);
                Assert.True(await store.TryClaimNotificationAsync(item.Id, now, ct));
                Assert.False(await store.TryClaimNotificationAsync(item.Id, now, ct));
                now = now.AddMinutes(11);
            }
            Assert.False(await CreateStore(path).TryClaimNotificationAsync(item.Id, now, ct));
            Assert.Equal(1, await store.GetFailedNotificationDeliveriesAsync(ct));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM NotificationOutbox WHERE Status='Failed' AND Attempts=5"));
            Assert.Empty(await store.GetDueNotificationsAsync(now.AddHours(1), 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Notification_retries_stop_after_repeated_failures_and_legacy_failed_rows_recover()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-outbox-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.Parse("2026-12-25T15:30:00Z");
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "retry-test", AuthorUserId = 10, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            await store.RecordBottleEventAsync(20, bottle.Id, "pickup", now, ct);
            var item = Assert.Single(await store.GetDueNotificationsAsync(now.AddHours(1), 10, ct));
            for (var i = 0; i < 5; i++)
            {
                var at = now.AddHours(i + 1);
                Assert.True(await store.TryClaimNotificationAsync(item.Id, at, ct));
                await store.RetryNotificationAsync(item.Id, at, ct);
            }
            Assert.Empty(await store.GetDueNotificationsAsync(now.AddHours(14), 10, ct));
            Assert.Equal(1, await store.GetFailedNotificationDeliveriesAsync(ct));
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE NotificationOutbox SET Status='Failed'; INSERT INTO StoryCompletionOutbox(StoryId,RecipientUserId,Status,AvailableAtUtc) VALUES($story,10,'Failed',$at); DELETE FROM SchemaMigrations WHERE MigrationId='20261229_recover_failed_notification_outbox'";
                cmd.Parameters.AddWithValue("$story", bottle.Id.ToString("D"));
                cmd.Parameters.AddWithValue("$at", now.ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await CreateStore(path).InitializeAsync();
            Assert.Single(await store.GetDueNotificationsAsync(now.AddHours(14), 10, ct));
            Assert.Single(await store.GetDueCompletionNotificationsAsync(now.AddHours(14), 10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Severe_alert_lease_can_be_reclaimed_after_dispatcher_failure()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-alert-lease-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.AddReportAsync(20, 10, Guid.NewGuid(), now, ct, "violence", [900]);
            var alert = Assert.Single(await store.GetDueAsync(now, 10, ct));
            Assert.True(await store.TryClaimAsync(alert.Id, now, ct));
            Assert.Empty(await store.GetDueAsync(now.AddMinutes(9), 10, ct));
            Assert.Equal(alert.Id, Assert.Single(await store.GetDueAsync(now.AddMinutes(10), 10, ct)).Id);
            Assert.True(await store.TryClaimAsync(alert.Id, now.AddMinutes(10), ct));
            Assert.False(await store.TryClaimAsync(alert.Id, now.AddMinutes(10), ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Notification_lease_can_be_reclaimed_after_restart()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-notification-lease-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = new DateTimeOffset(2026, 6, 30, 16, 0, 0, TimeSpan.Zero);
        await store.ConfirmAgeForTestAsync(10, now, ct);
            Assert.True(await store.ToggleReminderSubscriptionAsync(10, now, ct));
            var cycle = Application.NightSea.NightSeaPolicy.CycleDate(now);
            await store.EnqueueOpenRemindersAsync(cycle, now, ct);
            var item = Assert.Single(await store.GetDueNotificationsAsync(now, 10, ct));
            Assert.True(await store.TryClaimNotificationAsync(item.Id, now, ct));
            var reopened = CreateStore(path);
            Assert.Empty(await reopened.GetDueNotificationsAsync(now.AddMinutes(9), 10, ct));
            Assert.Single(await reopened.GetDueNotificationsAsync(now.AddMinutes(10), 10, ct));
            Assert.True(await reopened.TryClaimNotificationAsync(item.Id, now.AddMinutes(10), ct));
            Assert.False(await reopened.TryClaimNotificationAsync(item.Id, now.AddMinutes(10), ct));
            Assert.False(await reopened.ToggleReminderSubscriptionAsync(10, now, ct));
            Assert.False(await reopened.IsReminderActiveAsync(10, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Report_service_does_not_reapply_hold_after_concurrent_review()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-review-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "review-race", AuthorUserId = 10, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var reports = new ReviewBeforeReturnReports(store);
            var service = new Application.Risk.ModerationService(new SystemClock(), store, store, reports, store, store);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            Assert.True((await service.ReportBottleAsync(20, bottle.Id, ct)).Added);
            Assert.True(reports.Reviewed);
            Assert.True(await store.AddLikeAsync(30, bottle.Id, ct) == false);
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            Assert.True(await store.AddLikeAsync(30, bottle.Id, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class ReviewBeforeReturnReports(SqliteStore store) : Application.Risk.Contracts.IAtomicReportHoldRepository
    {
        public bool Reviewed { get; private set; }
        public async Task<bool> AddAuthorizedReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId,
            DateTimeOffset reportedAtUtc, CancellationToken ct, string reason, IReadOnlyCollection<long>? adminUserIds)
        {
            var added = await store.AddAuthorizedReportAsync(reporterUserId, targetAuthorUserId, bottleId, reportedAtUtc, ct, reason, adminUserIds);
            Reviewed = await store.ReviewReportAsync(bottleId, targetAuthorUserId, 900, reportedAtUtc.AddSeconds(1), ct);
            return added;
        }
        public async Task<bool> AddReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId,
            DateTimeOffset reportedAtUtc, CancellationToken ct, string reason = "other", IReadOnlyCollection<long>? adminUserIds = null)
        {
            var added = await store.AddReportAsync(reporterUserId, targetAuthorUserId, bottleId, reportedAtUtc, ct, reason, adminUserIds);
            Reviewed = await store.ReviewReportAsync(bottleId, targetAuthorUserId, 900, reportedAtUtc.AddSeconds(1), ct);
            return added;
        }
        public Task<int> CountDistinctReportersAsync(long author, CancellationToken ct) => store.CountDistinctReportersAsync(author, ct);
        public Task<int> CountDistinctReportersAsync(long author, Guid bottle, CancellationToken ct) => store.CountDistinctReportersAsync(author, bottle, ct);
    }

    [Fact]
    public async Task Anonymous_thread_participants_are_not_disclosed_to_outsiders()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-thread-access-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var thread = await store.GetOrCreateAsync(Guid.NewGuid(), 10, 20, DateTimeOffset.UtcNow, ct);
            var service = new Application.Conversations.ConversationService(new SystemClock(), store, store, store, store, store, store, store);
            Assert.Equal(20, await service.GetOtherParticipantAsync(10, thread.Id, ct));
            Assert.Equal(10, await service.GetOtherParticipantAsync(20, thread.Id, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetOtherParticipantAsync(30, thread.Id, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Ordinary_report_can_escalate_once_to_severe_and_notify_admin()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-report-upgrade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            Assert.True(await store.AddReportAsync(20, 10, id, now, ct, "other", [900]));
            Assert.True(await store.AddReportAsync(20, 10, id, now.AddSeconds(1), ct, "minor", [900]));
            Assert.False(await store.AddReportAsync(20, 10, id, now.AddSeconds(2), ct, "minor", [900]));
            Assert.Equal(1, await store.CountDistinctReportersAsync(10, id, ct));
            var alert = Assert.Single(await store.GetDueAsync(now.AddMinutes(1), 10, ct));
            Assert.Equal("minor", alert.Reason);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Multiple_personal_blocks_never_delete_or_ban_the_author()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-block-penalty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "block-penalty", AuthorUserId = 10, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var moderation = new Application.Risk.ModerationService(new SystemClock(), store, store, store, store, store);
            for (long user = 100; user < 115; user++)
            {
                var result = await moderation.BlockUserAsync(user, 10, ct);
                Assert.False(result.Purged);
                Assert.False(result.Banned);
                Assert.True(await store.IsBlockedAsync(user, 10, ct));
            }
            Assert.Null(await store.GetBannedUntilAsync(10, ct));
            Assert.False((await ((Application.Bottles.Contracts.IBottleRepository)store).GetByIdAsync(bottle.Id, ct))!.IsDeleted);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Night_window_metric_counts_interactions_by_beijing_time_not_pool()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-window-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var day = new DateTimeOffset(2026, 6, 30, 0, 0, 0, TimeSpan.Zero);
            await store.RecordEventAsync(1, "publish", null, day.AddHours(15).AddSeconds(-1), ct);
            await store.RecordEventAsync(1, "reply", null, day.AddHours(15), ct);
            await store.RecordEventAsync(2, "like", null, day.AddHours(19).AddSeconds(-1), ct);
            await store.RecordEventAsync(2, "pickup", null, day.AddHours(19), ct);
            await store.RecordEventAsync(2, "start", null, day.AddHours(16), ct);
            var metrics = await store.GetProductAnalyticsAsync(day.AddDays(1), ct);
            Assert.Equal(2, metrics.SevenDayNightWindowActions);
            Assert.Equal(50, metrics.NightWindowActionPercent);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Night_window_metric_does_not_round_ticks_across_boundaries()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-ticks-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var opens = new DateTimeOffset(2026, 6, 30, 15, 0, 0, TimeSpan.Zero);
            var closes = opens.AddHours(4);
            foreach (var at in new[] { opens.AddTicks(-1), opens, closes.AddTicks(-1), closes })
                await store.RecordEventAsync(1, "publish", null, at, ct);
            var metrics = await store.GetProductAnalyticsAsync(closes.AddMinutes(1), ct);
            Assert.Equal(4, metrics.SevenDayInteractionActions);
            Assert.Equal(2, metrics.SevenDayNightWindowActions);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Retention_uses_exact_utc_dates_at_midnight()
    {
        var directory = Directory.CreateTempSubdirectory("drift-retention-ticks-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var midnight = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
            await store.RegisterUserAsync(1, midnight.AddTicks(-1), 3, ct);
            await store.RecordEventAsync(1, "publish", null, midnight.AddTicks(-1), ct);
            await store.RecordEventAsync(1, "pickup", null, midnight, ct);
            await store.RecordEventAsync(1, "like", null, midnight.AddDays(1).AddTicks(-1), ct);
            var metrics = await store.GetProductAnalyticsAsync(midnight.AddDays(2), ct);
            Assert.Equal(1, metrics.DayOneCohortUsers);
            Assert.Equal(1, metrics.DayOneRetainedUsers);
            Assert.Equal(1, metrics.FirstPublishMatureAuthors);
            Assert.Equal(1, metrics.FirstPublishNextDayAuthors);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Reply_entry_preserves_existing_compose_draft()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-reply-state-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "reply-state", AuthorUserId = 10, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            await store.SaveAsync(new UserState { UserId = 20, IsComposing = true, Draft = "保留" }, ct);
            var service = new Application.Conversations.ConversationService(new SystemClock(), store, store, store, store, store, store, store);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartFromBottleAsync(20, bottle.Id, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartFromThreadAsync(20, thread.Id, ct));
            var state = await store.GetAsync(20, ct);
            Assert.True(state.IsComposing);
            Assert.False(state.IsReplying);
            Assert.Equal("保留", state.Draft);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Pickup_respects_large_legacy_block_list_without_expanding_sql_parameters()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-block-list-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "blocked", AuthorUserId = 10, Content = "test", CreatedAt = now }, ct);
            var allowed = new Bottle { Id = Guid.NewGuid(), BottleNo = "allowed", AuthorUserId = 50000, Content = "test", CreatedAt = now };
            await store.AddAsync(allowed, ct);
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 2, BlockedUserIds = Enumerable.Range(1, 40000).Select(i => (long)i).ToHashSet() }, ct);
            var result = await store.TryPickupAsync(20, now, now.AddDays(-1), 10, false, ct);
            Assert.Equal(allowed.Id, result.Bottle?.Id);
            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.NoEligibleBottle,
                (await store.TryPickupAsync(20, now.AddMinutes(2), now.AddDays(-1), 10, false, ct)).Failure);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Likes_recheck_visibility_and_blocks_at_write_time()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-like-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "like-security", AuthorUserId = 10, Content = "test", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            await store.AddBlockAsync(10, 20, now, ct);
            Assert.False(await store.AddLikeAsync(20, bottle.Id, ct));
            Assert.False(await store.AddLikeAsync(40, bottle.Id, ct));
            Assert.True(await store.AddLikeAsync(30, bottle.Id, ct));
            await store.BanAsync(30, now.AddHours(1), "test", ct);
            Assert.False(await store.AddLikeAsync(30, bottle.Id, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Compose_does_not_reward_or_replace_an_active_conversation_or_banned_user()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-compose-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new SystemClock();
            var night = new Application.NightSea.NightSeaService(store, clock);
            var service = new Application.Bottles.BottleService(clock, store, store, store, store, store, nightSea: night);
        await store.ConfirmAgeForTestAsync(101, clock.UtcNow, ct);
            await store.SaveAsync(new UserState { UserId = 101, IsReplying = true, Draft = "保留" }, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartComposeAsync(101, ct, nightSea: true));
            var state = await store.GetAsync(101, ct);
            Assert.True(state.IsReplying);
            Assert.False(state.IsComposing);
            Assert.Equal("保留", state.Draft);
            await store.BanAsync(102, clock.UtcNow.AddHours(1), "test", ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartComposeAsync(102, ct));
            Assert.False((await store.GetAsync(102, ct)).IsComposing);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Analytics_excludes_future_registrations_and_daily_activity()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-analytics-clock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "analytics.db"));
            await store.InitializeAsync();
            var now = new DateTimeOffset(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);
            var ct = CancellationToken.None;
            await store.RegisterUserAsync(1, now.AddMinutes(-1), 3, ct);
            await store.RegisterUserAsync(2, now.AddMinutes(1), 3, ct);
            await store.RecordEventAsync(1, "start", null, now, ct);
            await store.RecordEventAsync(2, "start", null, now.AddMinutes(1), ct);
            var metrics = await store.GetProductAnalyticsAsync(now, ct);
            Assert.Equal(1, metrics.RegisteredUsers);
            Assert.Equal(1, metrics.DailyActiveUsers);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Analytics_rolling_week_excludes_old_and_future_events()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-analytics-window-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "analytics.db"));
            await store.InitializeAsync();
            var now = new DateTimeOffset(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);
            var ct = CancellationToken.None;
            await store.RecordEventAsync(1, "pickup", Guid.NewGuid(), now.AddDays(-7).AddTicks(-1), ct);
            await store.RecordEventAsync(2, "pickup", Guid.NewGuid(), now.AddDays(-7), ct);
            await store.RecordEventAsync(3, "pickup", Guid.NewGuid(), now, ct);
            await store.RecordEventAsync(4, "pickup", Guid.NewGuid(), now.AddTicks(1), ct);
            var metrics = await store.GetProductAnalyticsAsync(now, ct);
            Assert.Equal(1d, metrics.AveragePickupsPerActiveUser);
            Assert.Equal(2, metrics.SevenDayInteractionActions);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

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
            await store.RecordEventAsync(101, "pickup", bottleId, today.AddDays(-10), CancellationToken.None);
            await store.RecordEventAsync(102, "pickup", bottleId, today.AddDays(-9), CancellationToken.None);
            await store.RecordEventAsync(102, "reply", bottleId, today.AddDays(1), CancellationToken.None);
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
            Assert.Equal(50, analytics.ReplyRatePercent);
            Assert.Equal(100, analytics.ReportRatePercent);

            Assert.True(await store.DeleteBottleAsync(bottleId, today, CancellationToken.None));
            var afterDeletion = await store.GetProductAnalyticsAsync(today, CancellationToken.None);
            Assert.Equal(analytics.ReportRatePercent, afterDeletion.ReportRatePercent);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Story_reports_count_once_in_bottle_report_rate_and_activity()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-metrics-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-metrics", AuthorUserId = 101,
                Content = "opening", CreatedAt = now.AddDays(-1), IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordEventAsync(101, "publish", bottle.Id, now.AddDays(-1), ct);
            await store.SaveAsync(new UserState { UserId = 102, PickupQuota = 1 }, ct);
            await store.TryPickupAsync(102, now.AddMinutes(-2), now.AddDays(-90), 10, false, ct);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 102, "other", now, ct));
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 102, "other", now, ct));
            var metrics = await store.GetProductAnalyticsAsync(now.AddMinutes(1), ct);
            Assert.Equal(100, metrics.ReportRatePercent);
            Assert.True(await store.ResolveSegmentReportAsync(
                Assert.Single(await store.ListSegmentReportsAsync(10, ct)).Id, 900, false, now.AddMinutes(1), ct));
            Assert.Equal(100, (await store.GetProductAnalyticsAsync(now.AddMinutes(2), ct)).ReportRatePercent);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Analytics_counts_empty_pickups_but_excludes_registration_from_activity_and_retention()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-active-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var today = new DateTimeOffset(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);
            await store.RegisterUserAsync(101, today.AddDays(-2), 3, ct);
            await store.RegisterUserAsync(102, today.AddDays(-2), 3, ct);
            await store.RecordEventAsync(101, "night_sea_pool_empty", null, today.AddDays(-1), ct);
            await store.RecordEventAsync(101, "night_sea_pool_empty", null, today, ct);
            await store.RecordEventAsync(103, "registration", null, today, ct);
            await store.RecordEventAsync(102, "start", null, today.AddDays(-1), ct);
            await store.RecordEventAsync(102, "pickup", null, today, ct);

            var metrics = await store.GetProductAnalyticsAsync(today, ct);
            Assert.Equal(2, metrics.DailyActiveUsers);
            Assert.Equal(2, metrics.DayOneCohortUsers);
            Assert.Equal(2, metrics.DayOneRetainedUsers);
            Assert.Equal(0.5, metrics.AveragePickupsPerActiveUser);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Report_rate_counts_published_bottles_once_across_escalation_and_review()
    {
        var directory = Directory.CreateTempSubdirectory("drift-report-rate-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow.AddHours(-1);
            var first = new Bottle { Id = Guid.NewGuid(), BottleNo = "rate-first", AuthorUserId = 10, Content = "a", CreatedAt = now };
            var second = new Bottle { Id = Guid.NewGuid(), BottleNo = "rate-second", AuthorUserId = 20, Content = "b", CreatedAt = now };
            await store.AddAsync(first, ct);
            await store.AddAsync(second, ct);
            Assert.True(await store.AddReportAsync(30, 10, first.Id, now.AddMinutes(1), ct));
            Assert.True(await store.AddReportAsync(30, 10, first.Id, now.AddMinutes(2), ct, "minor"));
            Assert.True(await store.AddReportAsync(40, 10, first.Id, now.AddMinutes(3), ct, "violence"));
            var report = Assert.Single(await store.ListReportsAsync(0, 10, ct));
            Assert.True(await store.ReviewReportAsync(first.Id, 10, 900, now.AddMinutes(4), ct, report.Revision));
            Assert.False(await store.AddReportAsync(30, 10, first.Id, now.AddMinutes(5), ct, "minor"));
            var metrics = await store.GetProductAnalyticsAsync(now.AddMinutes(6), ct);
            Assert.Equal(2, metrics.PublishedBottlesInReportWindow);
            Assert.Equal(1, metrics.ReportedBottlesInReportWindow);
            Assert.Equal(50, metrics.ReportRatePercent);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Analytics_uses_photo_release_time_for_report_cohort()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-cohort-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var photo = new Bottle { Id = Guid.NewGuid(), BottleNo = "old-photo", AuthorUserId = 10, Content = "photo", CreatedAt = now.AddDays(-10) };
            await store.AddPhotoBottleAsync(photo, "file", new string('A', 64), new[] { new string('A', 22) }, ct);
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE PhotoBottleRecords SET Status='Quarantined' WHERE BottleId=$b; DELETE FROM ProductEvents WHERE BottleId=$b AND EventName='publish'; DELETE FROM BottleEvents WHERE BottleId=$b AND EventType='publish';";
                cmd.Parameters.AddWithValue("$b", photo.Id.ToString("D"));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Assert.True(await store.ResolvePhotoBottleAsync(photo.Id, true, ct));
            Assert.True(await store.AddReportAsync(20, 10, photo.Id, now.AddMinutes(1), ct));
            var metrics = await store.GetProductAnalyticsAsync(now.AddMinutes(2), ct);
            Assert.Equal(100, metrics.ReportRatePercent);
        }
        finally { Directory.Delete(directory, recursive: true); }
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
            var migrationCount = await ScalarIntForTest(path, "SELECT COUNT(*) FROM SchemaMigrations");
            await store.InitializeAsync();
            Assert.Equal(migrationCount, await ScalarIntForTest(path, "SELECT COUNT(*) FROM SchemaMigrations"));
            Assert.True(migrationCount > 0);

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
            await store.RecordBottleEventAsync(9001, bottleId, "reply", now.AddMinutes(11), CancellationToken.None);

            var timeline = await store.ListAuthorTimelineAsync(9001, 0, 10, CancellationToken.None);
            Assert.Equal(3, timeline.Count);
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BottleEvents WHERE EventType='reply' AND ActorUserId=AuthorUserId"));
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
            await store.RecordEventAsync(9001, $"timeline_n:{notification.Id + 1}", null, now.AddMinutes(33), CancellationToken.None);
            await store.RecordEventAsync(9999, $"timeline_n:{notification.Id}", null, now.AddMinutes(33), CancellationToken.None);
            Assert.Equal(0, (await store.GetProductAnalyticsAsync(now.AddHours(1), CancellationToken.None)).EngagementTimelineOpeners);
            Assert.False(await store.RecordNotificationTimelineOpenAsync(9999, $"timeline_n:{notification.Id}", now.AddMinutes(33), CancellationToken.None));
            Assert.False(await store.RecordNotificationTimelineOpenAsync(9001, $"timeline_n:{notification.Id + 1}", now.AddMinutes(33), CancellationToken.None));
            Assert.False(await store.RecordNotificationTimelineOpenAsync(9001, $"timeline_n:{notification.Id}", now.AddMinutes(31), CancellationToken.None));
            var opens = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.RecordNotificationTimelineOpenAsync(
                9001, $"timeline_n:{notification.Id}", now.AddMinutes(33), CancellationToken.None)));
            Assert.Single(opens.Where(inserted => inserted));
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
    public async Task Conversation_message_reports_are_recipient_only_idempotent_and_redactable()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-message-report-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "reports.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottleId = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = bottleId, BottleNo = "message-report-test", AuthorUserId = 11, Content = "start", CreatedAt = now }, CancellationToken.None);
            var thread = await store.GetOrCreateAsync(bottleId, 11, 22, now, CancellationToken.None);
            var messageId = Guid.NewGuid();
            await store.AddAsync(new Domain.Conversations.ConversationMessage { Id = messageId, ThreadId = thread.Id, FromUserId = 22, ToUserId = 11, Content = "reported text", CreatedAtUtc = now }, CancellationToken.None);

            Assert.False(await store.AddConversationReportAsync(22, messageId, "violence", now, CancellationToken.None));
            Assert.True(await store.AddConversationReportAsync(11, messageId, "violence", now, CancellationToken.None));
            Assert.False(await store.AddConversationReportAsync(11, messageId, "other", now, CancellationToken.None));
            var report = Assert.Single(await store.ListConversationReportsAsync(0, 10, CancellationToken.None));
            Assert.Equal("reported text", report.Content);
            Assert.True(await store.ResolveConversationReportAsync(report.Id, 99, true, now.AddMinutes(1), CancellationToken.None));
            Assert.Empty(await store.ListConversationReportsAsync(0, 10, CancellationToken.None));

            await using var db = new SqliteConnection(TestConnection(Path.Combine(directory, "reports.db")));
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT Content,IsDeleted FROM Messages WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", messageId.ToString("D"));
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("[内容已被管理员删除]", reader.GetString(0));
            Assert.Equal(1, reader.GetInt32(1));
            await reader.DisposeAsync();
            await using var audit = db.CreateCommand();
            audit.CommandText = "SELECT COUNT(*) FROM AdminAudit WHERE AdminUserId=99 AND Action='message.delete' AND Target=$target";
            audit.Parameters.AddWithValue("$target", report.Id.ToString());
            Assert.Equal(1L, (long)(await audit.ExecuteScalarAsync())!);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Global_block_in_either_direction_stops_conversation_start_and_commit()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-conversation-block-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blocks.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottleId = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = bottleId, BottleNo = "conversation-block-test", AuthorUserId = 11, Content = "start", CreatedAt = now }, CancellationToken.None);
            await store.RecordPickupAsync(22, bottleId, now, CancellationToken.None);
            var service = new Application.Conversations.ConversationService(new FixedClock(now), store, store, store,
                store, store, store, store);

            await store.AddBlockAsync(11, 22, now, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartFromBottleAsync(22, bottleId, CancellationToken.None));

            await using (var db = new SqliteConnection(TestConnection(Path.Combine(directory, "blocks.db"))))
            {
                await db.OpenAsync();
                await using var remove = db.CreateCommand();
                remove.CommandText = "DELETE FROM Blocks WHERE BlockerUserId=11 AND BlockedUserId=22";
                await remove.ExecuteNonQueryAsync();
            }
            await service.StartFromBottleAsync(22, bottleId, CancellationToken.None);
            await service.AppendDraftAsync(22, "reply", CancellationToken.None);
            await store.AddBlockAsync(22, 11, now, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CommitSendAsync(22, CancellationToken.None));
            Assert.True((await store.GetAsync(22, CancellationToken.None)).IsReplying);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Concurrent_reply_commits_write_one_message_and_clear_draft_atomically()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-conversation-commit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "conversation.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottleId = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = bottleId, BottleNo = "conversation-commit-test", AuthorUserId = 11, Content = "start", CreatedAt = now }, CancellationToken.None);
            await store.RecordPickupAsync(22, bottleId, now, CancellationToken.None);
            var service = new Application.Conversations.ConversationService(new FixedClock(now), store, store, store,
                store, store, store, store);
            await service.StartFromBottleAsync(22, bottleId, CancellationToken.None);
            await service.AppendDraftAsync(22, "one reply", CancellationToken.None);

            async Task<bool> TryCommitAsync()
            {
                try
                {
                    await service.CommitSendAsync(22, CancellationToken.None);
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            }

            var results = await Task.WhenAll(TryCommitAsync(), TryCommitAsync());
            Assert.Single(results.Where(x => x));
            Assert.False((await store.GetAsync(22, CancellationToken.None)).IsReplying);

            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync();
            await using var count = db.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM Messages WHERE FromUserId=22 AND Content='one reply'";
            Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Concurrent_state_saves_preserve_permanent_user_and_thread_blocks()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-user-state-blocks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "state.db"));
            await store.InitializeAsync();
            await store.SaveAsync(new UserState { UserId = 77, Draft = "kept", BlockedUserIds = [700] }, CancellationToken.None);
            var stale = await store.GetAsync(77, CancellationToken.None);
            stale.IsComposing = true;

            var blockedUsers = Enumerable.Range(1000, 20).Select(value => (long)value).ToArray();
            var blockedThreads = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
            var updates = blockedUsers.Select(userId => store.AddBlockedUserAsync(77, userId, CancellationToken.None))
                .Concat(blockedThreads.Select(threadId => store.AddBlockedThreadAsync(77, threadId, CancellationToken.None)))
                .Append(store.SaveAsync(stale, CancellationToken.None));
            await Task.WhenAll(updates);

            var current = await store.GetAsync(77, CancellationToken.None);
            Assert.True(current.IsComposing);
            Assert.Equal("kept", current.Draft);
            Assert.Contains(700, current.BlockedUserIds);
            Assert.All(blockedUsers, userId => Assert.Contains(userId, current.BlockedUserIds));
            Assert.All(blockedThreads, threadId => Assert.Contains(threadId, current.BlockedThreadIds));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Night_access_and_reward_cannot_be_bypassed_at_repository_boundary()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-gate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "night.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var open = DateTimeOffset.Parse("2026-12-25T15:00:00Z");
            var closed = open.AddHours(-1);
            var cycle = Application.NightSea.NightSeaPolicy.CycleDate(open);
            await store.SaveAsync(new UserState { UserId = 31, PickupQuota = 2 }, ct);
            await AddBottle(store, 99, closed, "night", nightSea: true);
            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.NightAccessDenied,
                (await store.TryPickupAsync(31, open, closed.AddDays(-1), 10, true, ct)).Failure);
            Assert.False(await store.TryGrantParticipationRewardAsync(31, cycle, open, ct));
        await store.ConfirmAgeForTestAsync(31, open, ct);
            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.NightAccessDenied,
                (await store.TryPickupAsync(31, closed, closed.AddDays(-1), 10, true, ct)).Failure);
            Assert.False(await store.TryGrantParticipationRewardAsync(31, cycle, closed, ct));
            Assert.False(await store.TryGrantParticipationRewardAsync(31, cycle.AddDays(1), open, ct));
            var service = new Application.NightSea.NightSeaService(store, new FixedClock(closed));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.BeginParticipationAsync(31, ct));
            await store.BanAsync(31, open.AddHours(1), "test", ct);
            Assert.False(await store.TryGrantParticipationRewardAsync(31, cycle, open, ct));
            await store.UnbanAsync(31, ct);
            Assert.True(await store.TryGrantParticipationRewardAsync(31, cycle, open, ct));
            Assert.False(await store.TryGrantParticipationRewardAsync(31, cycle, open.AddHours(2), ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_submission_and_blind_reveal_recheck_expiry_in_transaction()
    {
        var directory = Directory.CreateTempSubdirectory("drift-expiry-clock-");
        try
        {
            var start = DateTimeOffset.Parse("2026-12-25T15:00:00Z");
            var connection = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            var store = new SqliteStore(connection, new FixedClock(start.AddDays(8)));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var story = new Bottle { Id = Guid.NewGuid(), BottleNo = "expired-story", AuthorUserId = 101, Content = "start", CreatedAt = start, IsStoryBottle = true };
            await store.AddAsync(story, ct);
            await store.RecordPickupAsync(102, story.Id, start, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(story.Id, 102, "late", start, ct));
            var early = new SqliteStore(connection, new FixedClock(start));
            await early.InviteAsync(900, 101, start, ct);
            await early.InviteAsync(900, 102, start, ct);
            await early.AcceptInviteAsync(101, "blind-own-photo-consent-v2", start, ct);
            var exchange = Assert.IsType<Guid>(await early.AcceptInviteAsync(102, "blind-own-photo-consent-v2", start, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitPhotoAsync(exchange, 101, "safe", new string('A', 64), start, ct));
            Assert.False(await store.ConfirmRevealAsync(101, exchange, start, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Publish_rechecks_ban_and_uses_transaction_time_for_both_media_types()
    {
        var directory = Directory.CreateTempSubdirectory("drift-publish-clock-");
        try
        {
            var earlier = DateTimeOffset.Parse("2026-12-25T15:00:00Z");
            var later = earlier.AddMinutes(2);
            var store = new SqliteStore($"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False", new FixedClock(later));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var service = new Application.Bottles.BottleService(new FixedClock(earlier), store, store, store, store, store,
                nightSea: new Application.NightSea.NightSeaService(store, new FixedClock(earlier)));
            await service.StartComposeAsync(101, ct);
            await service.AppendDraftAsync(101, "hello", ct);
            await store.BanAsync(101, later.AddMinutes(1), "test", ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PublishAsync(101, ct));
            await store.UnbanAsync(101, ct);
            var published = await service.PublishAsync(101, ct);
            Assert.Equal(later, (await ((Application.Bottles.Contracts.IBottleRepository)store).GetByIdAsync(published.bottleId, ct))!.CreatedAt);
            Assert.Equal(later, (await store.GetAsync(101, ct)).LastPublishAtUtc);
            await store.BanAsync(102, later.AddMinutes(1), "test", ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddPhotoBottleAsync(
                new Bottle { Id = Guid.NewGuid(), BottleNo = "photo-clock", AuthorUserId = 102, Content = "", CreatedAt = earlier },
                "file", new string('A', 64), [new string('A', 22)], ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Night_reminders_recheck_ban_and_window_at_transaction_time()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-reminder-clock-").FullName;
        try
        {
            var open = DateTimeOffset.Parse("2026-12-25T18:59:59Z");
            var closed = open.AddSeconds(1);
            var path = Path.Combine(directory, "test.db");
            var store = new SqliteStore(TestConnection(path), new FixedClock(closed));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.ConfirmAgeForTestAsync(31, open, ct);
            Assert.True(await store.SetReminderSubscriptionAsync(31, true, open, ct));
            await store.EnqueueOpenRemindersAsync(Application.NightSea.NightSeaPolicy.CycleDate(open), open, ct);
            Assert.Empty(await store.GetDueNotificationsAsync(closed, 10, ct));
            await store.BanAsync(31, closed.AddDays(1), "test", ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetReminderSubscriptionAsync(31, true, open, ct));
            Assert.False(await store.SetReminderSubscriptionAsync(31, false, open, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Night_pickup_rechecks_time_after_obtaining_write_transaction()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-clock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "night.db");
            var open = DateTimeOffset.Parse("2026-12-25T18:59:59Z");
            var closed = open.AddSeconds(1);
            var store = new SqliteStore($"Data Source={path};Pooling=False", new FixedClock(closed));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
        await store.ConfirmAgeForTestAsync(31, open, ct);
            await AddBottle(store, 99, open, "night", nightSea: true);
            var result = await store.TryPickupAsync(31, open, open.AddDays(-1), 10, true, ct);
            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.NightAccessDenied, result.Failure);
            Assert.False(result.RewardGranted);
            Assert.False(await store.TryGrantParticipationRewardAsync(31, Application.NightSea.NightSeaPolicy.CycleDate(open), open, ct));
            Assert.Equal(0, (await store.GetAsync(31, ct)).PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Night_sea_consent_reward_and_reminder_subscription_are_persistent_and_idempotent()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-reward-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "night.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var now = new DateTimeOffset(2026, 12, 25, 15, 30, 0, TimeSpan.Zero);
            var night = new Application.NightSea.NightSeaService(store, new FixedClock(now));
            Assert.False(await night.HasAdultConsentAsync(31, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => night.BeginParticipationAsync(31, CancellationToken.None));
        await night.ConfirmAgeForTestAsync(31, CancellationToken.None);
            Assert.True(await CreateStore(path).HasAdultConsentAsync(31, now, CancellationToken.None));

            var rewards = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => night.BeginParticipationAsync(31, CancellationToken.None)));
            Assert.Single(rewards.Where(x => x));
            Assert.Equal(1, (await store.GetAsync(31, CancellationToken.None)).PickupQuota);
            Assert.True(await night.ToggleReminderSubscriptionAsync(31, CancellationToken.None));
            Assert.True(await night.TryEnqueueOpenRemindersAsync(CancellationToken.None));
            Assert.True(await new Application.NightSea.NightSeaService(CreateStore(path), new FixedClock(now)).TryEnqueueOpenRemindersAsync(CancellationToken.None));
            Assert.True(await night.TryEnqueueOpenRemindersAsync(CancellationToken.None));
            var reminder = Assert.Single(await store.GetDueNotificationsAsync(now, 20, CancellationToken.None));
            Assert.Equal("night_open", reminder.NotificationType);
            Assert.Equal(Application.NightSea.NightSeaPolicy.CycleStartUtc(new DateOnly(2026, 12, 25)), reminder.BucketStartUtc);
            Assert.False(await night.ToggleReminderSubscriptionAsync(31, CancellationToken.None));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Night_sea_pool_is_separate_and_direct_service_calls_enforce_age_and_hours()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-pool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "night.db"));
            await store.InitializeAsync();
            var date = new DateTimeOffset(2026, 12, 25, 15, 15, 0, TimeSpan.Zero);
            var clock = new FixedClock(date);
            var night = new Application.NightSea.NightSeaService(store, clock);
            var service = new Application.Bottles.BottleService(clock, store, store, store, store, store, nightSea: night);
            var nightBottle = await AddBottle(store, 99, date, "sleeping-night", nightSea: true);
            await store.ConfirmAgeForTestAsync(99, date, CancellationToken.None);
            var dayBottle = await AddBottle(store, 98, date, "regular-day");

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PickupAsync(31, CancellationToken.None, nightSea: true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartComposeAsync(31, CancellationToken.None, nightSea: true));
        await night.ConfirmAgeForTestAsync(31, CancellationToken.None);
            var nightPick = await service.PickupAsync(31, CancellationToken.None, nightSea: true);
            Assert.Equal("sleeping-night", nightPick.content);
            Assert.True((await ((Application.Bottles.Contracts.IBottleRepository)store).GetByIdAsync(nightPick.bottleId, CancellationToken.None))!.IsNightSea);

            await store.SaveAsync(new UserState { UserId = 32, PickupQuota = 1 }, CancellationToken.None);
            var dayPick = await service.PickupAsync(32, CancellationToken.None);
            Assert.Equal("regular-day", dayPick.content);
            await store.RecordBottleEventAsync(99, nightBottle.Id, "publish", date, CancellationToken.None);
            await store.RecordBottleEventAsync(31, nightBottle.Id, "pickup", date, CancellationToken.None);
            await store.RecordBottleEventAsync(98, dayBottle.Id, "publish", date, CancellationToken.None);
            await store.RecordBottleEventAsync(32, dayBottle.Id, "pickup", date, CancellationToken.None);
            await store.RecordEventAsync(33, "night_sea_pool_empty", null, date, CancellationToken.None);
            var metrics = await store.GetProductAnalyticsAsync(date.AddDays(1), CancellationToken.None);
            Assert.Equal(2, metrics.SevenDayNightSeaEvents);
            Assert.Equal(4, metrics.SevenDayBottleActivityEvents);
            Assert.Equal(50, metrics.NightSeaActivityPercent);
            Assert.Equal(2, metrics.SevenDayNightSeaPickupAttempts);
            Assert.Equal(1, metrics.SevenDayNightSeaEmptyPickups);
            Assert.Equal(50, metrics.NightSeaPoolEmptyRatePercent);
        }
        finally { Directory.Delete(directory, recursive: true); }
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
            Assert.Empty(await initialized.ListAuditAsync(10, CancellationToken.None));

            var readOnlyConnection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "ready.db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();
            Assert.False(await new SqliteStore(readOnlyConnection).IsDatabaseReadyAsync(CancellationToken.None));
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

            var notificationId = await store.AddFeedbackAsync(34, "建议", "通知测试", now, CancellationToken.None, [9001, 9002, 9001]);
            await store.AddFeedbackAsync(35, "建议", "合并测试", now, CancellationToken.None, [9001]);
            var due = await store.GetDueFeedbackNotificationsAsync(now, 10, CancellationToken.None);
            Assert.Equal(2, due.Count);
            Assert.All(due, x => Assert.Equal(notificationId, x.FeedbackId));
            var notice = due.Single(x => x.AdminUserId == 9001);
            Assert.True(await store.TryClaimFeedbackNotificationAsync(notice.Id, now, CancellationToken.None));
            Assert.False(await store.TryClaimFeedbackNotificationAsync(notice.Id, now, CancellationToken.None));
            await store.RetryFeedbackNotificationAsync(notice.Id, now, CancellationToken.None);
            Assert.DoesNotContain(await store.GetDueFeedbackNotificationsAsync(now.AddMinutes(4), 10, CancellationToken.None), x => x.Id == notice.Id);
            Assert.True(await store.TryClaimFeedbackNotificationAsync(notice.Id, now.AddMinutes(5), CancellationToken.None));
            await store.CompleteFeedbackNotificationAsync(notice.Id, CancellationToken.None);
            await store.AddFeedbackAsync(36, "建议", "限频测试", DateTimeOffset.UtcNow, CancellationToken.None, [9001]);
            Assert.DoesNotContain(await store.GetDueFeedbackNotificationsAsync(DateTimeOffset.UtcNow.AddSeconds(30), 10, CancellationToken.None), x => x.AdminUserId == 9001);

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
    public async Task Bottle_review_history_migrates_legacy_decisions()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-review-history-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = id, BottleNo = "history", AuthorUserId = 50, Content = "test", CreatedAt = now }, ct);
            Assert.True(await store.AddReportAsync(11, 50, id, now, ct));
            Assert.True(await store.ReviewReportAsync(id, 50, 900, now.AddSeconds(1), ct));
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "DROP TABLE BottleReportReviewHistory; DELETE FROM SchemaMigrations WHERE MigrationId='20270106_bottle_report_review_history'";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await store.InitializeAsync();
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BottleReportReviewHistory WHERE ReviewedBy=900"));
            Assert.True(await store.AddReportAsync(12, 50, id, now.AddSeconds(2), ct));
            Assert.True(await store.ReviewReportAsync(id, 50, -1, now.AddSeconds(3), ct));
            Assert.Equal(2, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BottleReportReviewHistory"));
        }
        finally { Directory.Delete(directory, recursive: true); }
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
            Assert.Empty(await store.ListEligibleForPickupAsync(now, now.AddDays(-1), false, CancellationToken.None));
            Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None));

            Assert.True(await store.ReviewReportAsync(bottleId, 50, 99, now.AddSeconds(1), CancellationToken.None));
            Assert.Single(await store.ListEligibleForPickupAsync(now.AddSeconds(2), now.AddDays(-1), false, CancellationToken.None));
            Assert.Empty(await store.ListReportsAsync(0, 10, CancellationToken.None));

            Assert.True(await store.AddReportAsync(12, 50, bottleId, now.AddSeconds(3), CancellationToken.None));
            Assert.Empty(await store.ListEligibleForPickupAsync(now.AddSeconds(3), now.AddDays(-1), false, CancellationToken.None));
            Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None));
            Assert.True(await store.ReviewReportAsync(bottleId, 50, 99, now.AddSeconds(4), CancellationToken.None));
            Assert.Empty(await store.ListReportsAsync(0, 10, CancellationToken.None));

            Assert.False(await store.AddReportAsync(11, 50, bottleId, now.AddSeconds(5), CancellationToken.None));
            Assert.True(await store.AddReportAsync(13, 50, bottleId, now.AddSeconds(5), CancellationToken.None));
            Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None));
            Assert.Equal(1, await store.CountDistinctReportersAsync(50, bottleId, CancellationToken.None));
            Assert.True(await store.ReviewReportAsync(bottleId, 50, 99, now.AddSeconds(6), CancellationToken.None));
            Assert.Equal(3, await ScalarIntForTest(Path.Combine(directory, "reports.db"), "SELECT COUNT(*) FROM BottleReportReviewHistory"));
            Assert.False(await store.ReviewReportAsync(bottleId, 50, 99, now.AddSeconds(6), CancellationToken.None));
            Assert.Equal(3, await ScalarIntForTest(Path.Combine(directory, "reports.db"), "SELECT COUNT(*) FROM BottleReportReviewHistory"));

            var moderation = new ModerationService(new FixedClock(now.AddSeconds(7)), store, store, store, store, store);
            (bool Added, int DistinctReporters, bool Escalated) last = default;
            for (var reporterId = 100; reporterId < 106; reporterId++)
            {
                await store.RecordPickupAsync(reporterId, bottleId, now, CancellationToken.None);
                last = await moderation.ReportBottleAsync(reporterId, bottleId, CancellationToken.None);
            }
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
    public async Task Serious_bottle_report_reason_is_persisted_for_admin_review()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-serious-report-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "reports.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 50, now, "urgent review");
            var moderation = new ModerationService(new FixedClock(now), store, store, store, store, store);

            await Assert.ThrowsAsync<InvalidOperationException>(() => moderation.ReportBottleAsync(11, bottle.Id, CancellationToken.None, "minor"));
            Assert.Empty(await store.ListReportsAsync(0, 10, CancellationToken.None));
            await store.RecordPickupAsync(11, bottle.Id, now, CancellationToken.None);
            await store.RecordPickupAsync(12, bottle.Id, now, CancellationToken.None);
            var result = await moderation.ReportBottleAsync(11, bottle.Id, CancellationToken.None, "minor", new long[] { 90 });

            Assert.True(result.Added);
            Assert.Empty(await store.ListEligibleForPickupAsync(now, now.AddDays(-1), false, CancellationToken.None));
            Assert.Equal("minor", Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None)).Reasons);
            Assert.True((await moderation.ReportBottleAsync(12, bottle.Id, CancellationToken.None, "violence", new long[] { 90 })).Added);
            var alerts = await store.GetDueAsync(now, 10, CancellationToken.None);
            Assert.Equal(2, alerts.Count);
            Assert.Equal(2, await store.GetOverdueSevereReportAlertsAsync(now, CancellationToken.None));
            Assert.All(alerts, alert =>
            {
                Assert.Equal(90, alert.AdminUserId);
                Assert.Equal(bottle.Id, alert.BottleId);
                Assert.Equal(2, alert.DistinctReporterCount);
            });
            Assert.False((await moderation.ReportBottleAsync(11, bottle.Id, CancellationToken.None, "minor", new long[] { 90 })).Added);
            Assert.Equal(2, (await store.GetDueAsync(now, 10, CancellationToken.None)).Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Severe_report_alert_outbox_is_idempotent_leased_and_retried_after_restart()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-report-alert-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "alerts.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottleId = Guid.NewGuid();
            await store.EnqueueAsync(11, bottleId, "minor", 2, new long[] { 90, 90, -1 }, now, CancellationToken.None);
            await store.EnqueueAsync(11, bottleId, "minor", 3, new long[] { 90 }, now.AddSeconds(1), CancellationToken.None);

            var alert = Assert.Single(await store.GetDueAsync(now.AddSeconds(1), 10, CancellationToken.None));
            Assert.Equal(90, alert.AdminUserId);
            Assert.Equal(2, alert.DistinctReporterCount);
            var dashboard = await store.GetDashboardAsync(now.AddSeconds(1), CancellationToken.None);
            Assert.Equal(1, dashboard.PendingSevereReportAlerts);
            Assert.Equal(now, dashboard.OldestSevereReportAlertUtc);
            Assert.Equal(1, dashboard.PendingOutboxDeliveries);
            Assert.True(await store.TryClaimAsync(alert.Id, now.AddSeconds(1), CancellationToken.None));
            Assert.False(await store.TryClaimAsync(alert.Id, now.AddSeconds(1), CancellationToken.None));
            await store.RetryAsync(alert.Id, now.AddSeconds(1), CancellationToken.None);

            var restarted = CreateStore(path);
            await restarted.InitializeAsync();
            Assert.Empty(await restarted.GetDueAsync(now.AddSeconds(30), 10, CancellationToken.None));
            var retried = Assert.Single(await restarted.GetDueAsync(now.AddSeconds(32), 10, CancellationToken.None));
            Assert.Equal(bottleId, retried.BottleId);
            Assert.True(await restarted.TryClaimAsync(retried.Id, now.AddSeconds(32), CancellationToken.None));
            await restarted.CompleteAsync(retried.Id, now.AddSeconds(33), CancellationToken.None);
            Assert.Empty(await restarted.GetDueAsync(now.AddDays(1), 10, CancellationToken.None));
            Assert.Equal(0, (await restarted.GetDashboardAsync(now.AddDays(1), CancellationToken.None)).PendingSevereReportAlerts);
            Assert.Equal(0, (await restarted.GetDashboardAsync(now.AddDays(1), CancellationToken.None)).PendingOutboxDeliveries);

            await restarted.EnqueueAsync(11, bottleId, "minor", 4, new long[] { 90 }, now.AddDays(2), CancellationToken.None);
            var reopenedAlert = Assert.Single(await restarted.GetDueAsync(now.AddDays(2), 10, CancellationToken.None));
            Assert.Equal(4, reopenedAlert.DistinctReporterCount);
            await restarted.CompleteAsync(reopenedAlert.Id, now.AddDays(2).AddSeconds(1), CancellationToken.None);

            await restarted.EnqueueAsync(12, bottleId, "violence", 1, new long[] { 91 }, now, CancellationToken.None);
            var persistentAlert = Assert.Single(await restarted.GetDueAsync(now.AddDays(1), 10, CancellationToken.None));
            var attemptAt = now.AddDays(1);
            for (var attempt = 0; attempt < 5; attempt++)
            {
                Assert.True(await restarted.TryClaimAsync(persistentAlert.Id, attemptAt, CancellationToken.None));
                await restarted.RetryAsync(persistentAlert.Id, attemptAt, CancellationToken.None);
                attemptAt = attemptAt.AddHours(2);
            }
            Assert.Empty(await restarted.GetDueAsync(attemptAt, 10, CancellationToken.None));
            Assert.Equal(persistentAlert.Id, Assert.Single(await restarted.ListFailedRiskAlertsAsync(10, 0, CancellationToken.None)).Id);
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

            Assert.False(await store.AddReportAsync(11, 50, bottle.Id, reviewedAt, CancellationToken.None));
            Assert.Empty(await store.ListReportsAsync(0, 10, CancellationToken.None));
            Assert.True(await store.AddReportAsync(12, 50, bottle.Id, reviewedAt, CancellationToken.None));

            Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None));
            Assert.Equal(1, await store.CountDistinctReportersAsync(50, bottle.Id, CancellationToken.None));
            Assert.Empty(await store.ListEligibleForPickupAsync(reviewedAt, reviewedAt.AddDays(-1), false, CancellationToken.None));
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

            var pickup = await store.TryPickupAsync(10, now, now.AddDays(-1), 10, false, CancellationToken.None);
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

            var result = await store.TryPickupAsync(10, now, now.AddDays(-1), 1, false, CancellationToken.None);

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
            Assert.False(await store.ResolvePhotoBottleAsync(cropBottle.Id, true, CancellationToken.None));
            Assert.Equal("tg-file-2", await store.GetPendingPhotoFileIdAsync(cropBottle.Id, CancellationToken.None));
            Assert.Equal(1, (await store.GetAsync(1, CancellationToken.None)).PickupQuota);
            Assert.Equal(0, (await store.GetAsync(2, CancellationToken.None)).PickupQuota);
            Assert.Single(await store.ListPhotoReviewQueueAsync(0, 10, CancellationToken.None));
            Assert.Single(await store.ListEligibleForPickupAsync(DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow.AddDays(-1), false, CancellationToken.None));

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
    public async Task Concurrent_unique_photo_uploads_by_same_user_enforce_cooldown_and_quota()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-photo-quota-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "quota.db"));
            await store.InitializeAsync();
            var black = await Fingerprint(SolidImage(0, 0, 0));
            var white = await Fingerprint(SolidImage(255, 255, 255));

            async Task<bool> Upload(string file, string sha, IReadOnlyList<string> hashes)
            {
                try
                {
                    var result = await store.AddPhotoBottleAsync(PhotoBottle(77), file, sha, hashes, CancellationToken.None);
                    return result.Status == Application.Bottles.Contracts.PhotoBottleStatus.Published;
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("发布太频繁")) { return false; }
            }
            var results = await Task.WhenAll(Upload("unique-black", black.Sha256, black.PerceptualHashes),
                Upload("unique-white", white.Sha256, white.PerceptualHashes));
            Assert.Single(results, success => success);
            Assert.Equal(1, (await store.GetAsync(77, CancellationToken.None)).PickupQuota);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Photo_review_rejects_legacy_lowercase_exact_hash()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-legacy-hash-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.AddPhotoBottleAsync(PhotoBottle(1), "a", new string('A', 64), ["0000000000000000000000"], ct);
            var pending = await store.AddPhotoBottleAsync(PhotoBottle(2), "b", new string('B', 64), ["00000000000001FF000000"], ct);
            Assert.Equal(PhotoBottleStatus.Quarantined, pending.Status);
            await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE PhotoBottleRecords SET Sha256=$sha WHERE Status='Published'";
                cmd.Parameters.AddWithValue("$sha", new string('b', 64));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Assert.False(await store.ResolvePhotoWithAuditAsync(pending.BottleId!.Value, true, 900, DateTimeOffset.UtcNow, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Photo_review_cannot_publish_a_duplicate_of_a_recently_released_photo()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-review-duplicate-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var first = await store.AddPhotoBottleAsync(PhotoBottle(1), "a", new string('A', 64), ["0000000000000000000000"], ct);
            var second = await store.AddPhotoBottleAsync(PhotoBottle(2), "b", new string('B', 64), ["000000000000000F000000"], ct);
            var third = await store.AddPhotoBottleAsync(PhotoBottle(3), "c", new string('C', 64), ["000000000000001F000000"], ct);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Published, first.Status);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Quarantined, second.Status);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Quarantined, third.Status);
            Assert.True(await store.ResolvePhotoWithAuditAsync(second.BottleId!.Value, true, 900, DateTimeOffset.UtcNow, ct));
            Assert.False(await store.ResolvePhotoWithAuditAsync(third.BottleId!.Value, true, 900, DateTimeOffset.UtcNow, ct));
            Assert.Equal(0, (await store.GetAsync(3, ct)).PickupQuota);
            Assert.True(await store.ResolvePhotoWithAuditAsync(third.BottleId.Value, false, 900, DateTimeOffset.UtcNow, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Conversation_availability_requires_published_photo()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-conversation-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.AddPhotoBottleAsync(PhotoBottle(1), "a", new string('A', 64), ["0000000000000000000000"], ct);
            var pending = await store.AddPhotoBottleAsync(PhotoBottle(2), "b", new string('B', 64), ["000000000000000F000000"], ct);
            var bottles = (Application.Bottles.Contracts.IBottleRepository)store;
            Assert.Equal(PhotoBottleStatus.Quarantined, pending.Status);
            Assert.False(await bottles.IsAvailableForConversationAsync(pending.BottleId!.Value, ct));
            Assert.True(await store.ResolvePhotoWithAuditAsync(pending.BottleId.Value, true, 900, DateTimeOffset.UtcNow, ct));
            Assert.True(await bottles.IsAvailableForConversationAsync(pending.BottleId.Value, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Rejected_quarantine_does_not_keep_similar_images_in_review()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-rejected-reference-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var first = await store.AddPhotoBottleAsync(PhotoBottle(1), "a", new string('A', 64), ["0000000000000000000000"], ct);
            var pending = await store.AddPhotoBottleAsync(PhotoBottle(2), "b", new string('B', 64), ["00000000000001FF000000"], ct);
            Assert.Equal(PhotoBottleStatus.Published, first.Status);
            Assert.Equal(PhotoBottleStatus.Quarantined, pending.Status);
            Assert.True(await store.ResolvePhotoWithAuditAsync(pending.BottleId!.Value, false, 900, DateTimeOffset.UtcNow, ct));
            var next = await store.AddPhotoBottleAsync(PhotoBottle(3), "c", new string('C', 64), ["00000000000007FF000000"], ct);
            Assert.Equal(PhotoBottleStatus.Published, next.Status);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Similarity_to_quarantined_photo_requires_review_without_auto_rejecting()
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
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Quarantined, third.Status);
            Assert.Equal(0, (await store.GetAsync(3, CancellationToken.None)).PickupQuota);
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

    private static async Task<Bottle> AddBottle(SqliteStore store, long authorId, DateTimeOffset createdAt, string suffix, bool nightSea = false)
    {
        var bottle = new Bottle
        {
            Id = Guid.NewGuid(), BottleNo = $"{Guid.NewGuid():N}"[..16], AuthorUserId = authorId,
            Content = suffix, CreatedAt = createdAt, IsNightSea = nightSea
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

    [Fact]
    public async Task Story_pickup_uses_last_continuation_instead_of_original_bottle_expiry()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-expiry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var recent = new Bottle { Id = Guid.NewGuid(), BottleNo = "recent-story", AuthorUserId = 30, Content = "start", CreatedAt = now.AddDays(-8), IsStoryBottle = true };
            await store.SaveAsync(new UserState { UserId = 30, IsComposing = true, IsStoryDraft = true, Draft = "start" }, ct);
            await store.PublishBottleAsync(recent, recent.CreatedAt, TimeSpan.FromMinutes(1), ct);
            await store.RecordPickupAsync(40, recent.Id, now.AddDays(-2), ct);
            await store.AppendAsync(recent.Id, 40, "next", now.AddDays(-2), ct);
            await store.DeleteExpiredAsync(now.AddDays(-3), now, ct);
            await store.SaveAsync(new UserState { UserId = 100, PickupQuota = 3 }, ct);
            var pickup = await store.TryPickupAsync(100, now, now.AddDays(-3), 100, false, ct);
            Assert.Equal(recent.Id, pickup.Bottle?.Id);
            await store.SaveAsync(new UserState { UserId = 101, PickupQuota = 3 }, ct);
            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.NoEligibleBottle, (await store.TryPickupAsync(101, now.AddDays(5), now.AddDays(2), 100, false, ct)).Failure);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_continuations_are_atomic_unique_per_user_and_close_at_five_segments()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var start = DateTimeOffset.UtcNow;
            await store.SaveAsync(new UserState { UserId = 1, IsComposing = true, IsStoryDraft = true, Draft = "开头" }, CancellationToken.None);
            var root = new Bottle { Id = Guid.NewGuid(), BottleNo = "20261222-story01", AuthorUserId = 1, Content = "开头", CreatedAt = start, IsStoryBottle = true };
            Assert.Equal(1, await store.PublishBottleAsync(root, start, TimeSpan.FromMinutes(1), CancellationToken.None));
            var story = Assert.IsType<Application.Stories.StorySnapshot>(await store.GetAsync(root.Id, start, CancellationToken.None));
            Assert.Single(story.Segments);

            await store.RecordPickupAsync(2, root.Id, start.AddMinutes(1), CancellationToken.None);
            story = await store.AppendAsync(root.Id, 2, "第二段", start.AddMinutes(1), CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(root.Id, 2, "重复段", start.AddMinutes(2), CancellationToken.None));
            await store.RecordPickupAsync(3, root.Id, start.AddMinutes(2), CancellationToken.None);
            story = await store.AppendAsync(root.Id, 3, "第三段", start.AddMinutes(2), CancellationToken.None);
            await store.RecordPickupAsync(4, root.Id, start.AddMinutes(3), CancellationToken.None);
            story = await store.AppendAsync(root.Id, 4, "第四段", start.AddMinutes(3), CancellationToken.None);
            await store.RecordPickupAsync(5, root.Id, start.AddMinutes(4), CancellationToken.None);
            story = await store.AppendAsync(root.Id, 5, "第五段", start.AddMinutes(4), CancellationToken.None);

            Assert.True(story.IsClosed);
            Assert.Equal(new[] { 1, 2, 3, 4, 5 }, story.Segments.Select(segment => segment.Sequence));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(root.Id, 6, "第六段", start.AddMinutes(5), CancellationToken.None));
            Assert.Equal(new[] { 1L, 2L, 3L, 4L, 5L }, story.ParticipantIds.Order().ToArray());
            var due = await store.GetDueCompletionNotificationsAsync(start.AddMinutes(5), 10, CancellationToken.None);
            Assert.Equal(5, due.Count);
            Assert.True(await store.TryClaimStoryNotificationAsync(due[0].Id, start.AddMinutes(5), CancellationToken.None));
            Assert.False(await store.TryClaimStoryNotificationAsync(due[0].Id, start.AddMinutes(5), CancellationToken.None));
            await store.RetryStoryNotificationAsync(due[0].Id, start.AddMinutes(5), CancellationToken.None);
            var pendingBeforeRetry = await store.GetDueCompletionNotificationsAsync(start.AddMinutes(6), 10, CancellationToken.None);
            Assert.Equal(4, pendingBeforeRetry.Count);
            Assert.DoesNotContain(pendingBeforeRetry, item => item.Id == due[0].Id);
            Assert.Equal(5, (await store.GetDueCompletionNotificationsAsync(start.AddMinutes(11), 10, CancellationToken.None)).Count);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var claimAt = start.AddMinutes(11 + attempt * 3);
                store = CreateStore(Path.Combine(directory, "story.db"));
                Assert.True(await store.TryClaimStoryNotificationAsync(due[0].Id, claimAt, CancellationToken.None));
                Assert.False(await store.TryClaimStoryNotificationAsync(due[0].Id, claimAt, CancellationToken.None));
            }
            Assert.False(await store.TryClaimStoryNotificationAsync(due[0].Id, start.AddMinutes(23), CancellationToken.None));
            Assert.Equal(1, await ScalarIntForTest(Path.Combine(directory, "story.db"),
                "SELECT COUNT(*) FROM StoryCompletionOutbox WHERE Status='Failed' AND Attempts=5"));
            Assert.True(await store.AddReportAsync(99, 1, root.Id, start.AddMinutes(12), CancellationToken.None));
            Assert.Contains("第五段", Assert.Single(await store.ListReportsAsync(0, 10, CancellationToken.None)).Content, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Pickup_rejects_banned_users_and_reverse_blocks_including_story_contributors()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-pickup-block-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "pickup.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "pickup-story", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AppendAsync(bottle.Id, 20, "续段", now, ct);
            await store.SaveAsync(new UserState { UserId = 30, PickupQuota = 3 }, ct);
            await store.BanAsync(30, now.AddHours(1), "test", ct);
            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.Banned, (await store.TryPickupAsync(30, now, now.AddDays(-1), 10, false, ct)).Failure);
            await store.UnbanAsync(30, ct);
            await store.AddBlockAsync(20, 30, now, ct);
            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.NoEligibleBottle, (await store.TryPickupAsync(30, now, now.AddDays(-1), 10, false, ct)).Failure);
            await store.SaveAsync(new UserState { UserId = 40, PickupQuota = 1 }, ct);
            await store.AddBlockAsync(10, 40, now, ct);
            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.NoEligibleBottle, (await store.TryPickupAsync(40, now, now.AddDays(-1), 10, false, ct)).Failure);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_access_rejects_corrupt_contributor_without_hiding_unrelated_stories()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-state-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var story = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-a", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            var other = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-b", AuthorUserId = 10,
                Content = "other", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(story, ct);
            await store.AddAsync(other, ct);
            await store.RecordPickupAsync(20, story.Id, now, ct);
            await store.AppendAsync(story.Id, 20, "second", now, ct);
            await store.RecordPickupAsync(30, story.Id, now, ct);
            var service = new StoryService(store, store, new SystemClock(), store, store, store);
            await service.StartContinuationAsync(30, story.Id, ct);
            await service.AppendDraftAsync(30, "third", ct);
            var draft = (await store.GetAsync(30, ct)).StoryDraftId!.Value;
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES(20,'{\"userId\":999}') ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.Null(await store.GetAuthorizedAsync(story.Id, 30, false, now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendDraftAsync(story.Id, 30, "more", now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitDraftAsync(story.Id, 30, draft, "third", now, ct));
            var completed = await store.ListCompletedAsync(10, now.AddDays(8), 6, 0, ct);
            Assert.Equal(other.Id, Assert.Single(completed).BottleId);
            Assert.NotNull(await store.GetAuthorizedAsync(other.Id, 10, true, now.AddDays(8), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_read_and_submission_respect_blocks_with_any_contributor()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-participant-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-participants", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AppendAsync(bottle.Id, 20, "第二段", now, ct);
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            var service = new StoryService(store, store, new SystemClock(), store, store, store);
            Assert.Equal(2, (await service.GetPickedAsync(30, bottle.Id, ct)).Segments.Count);
            await service.StartContinuationAsync(30, bottle.Id, ct);
            await service.AppendDraftAsync(30, "第三段", ct);
            await store.AddBlockAsync(20, 30, now, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPickedAsync(30, bottle.Id, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendDraftAsync(bottle.Id, 30, "追加", now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitDraftAsync(bottle.Id, 30, Guid.NewGuid(), "第三段", now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_access_and_drafts_hide_banned_contributors_until_unbanned()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-ban-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-ban", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AppendAsync(bottle.Id, 20, "第二段", now, ct);
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            var service = new StoryService(store, store, new SystemClock(), store, store, store);
            await service.StartContinuationAsync(30, bottle.Id, ct);
            await service.AppendDraftAsync(30, "第三段", ct);
            var draft = (await store.GetAsync(30, ct)).StoryDraftId!.Value;
            await store.BanAsync(20, now.AddDays(1), "test", ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPickedAsync(30, bottle.Id, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.AppendDraftAsync(30, "追加", ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendDraftAsync(bottle.Id, 30, "追加", now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitDraftAsync(bottle.Id, 30, draft, "第三段", now, ct));
            await store.UnbanAsync(20, ct);
            Assert.Equal(2, (await service.GetPickedAsync(30, bottle.Id, ct)).Segments.Count);
            Assert.Equal(3, (await service.SubmitAsync(30, ct, draft)).Segments.Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_service_rechecks_permanent_blocks_before_start_and_submit()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-block-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story-block.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle
            {
                Id = Guid.NewGuid(), BottleNo = "20260630-block01", AuthorUserId = 10,
                Content = "开头", CreatedAt = now, IsStoryBottle = true
            };
            await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsStoryDraft = true, Draft = bottle.Content }, CancellationToken.None);
            Assert.Equal(1, await store.PublishBottleAsync(bottle, now, TimeSpan.FromDays(7), CancellationToken.None));
            var service = new StoryService(store, store, new SystemClock(), store, store, store);

            await store.RecordPickupAsync(20, bottle.Id, now, CancellationToken.None);
            await service.StartContinuationAsync(20, bottle.Id, CancellationToken.None);
            await service.AppendDraftAsync(20, "续写草稿", CancellationToken.None);
            Assert.True(await store.AddBlockAsync(10, 20, DateTimeOffset.UtcNow, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.SubmitAsync(20, CancellationToken.None, Guid.Empty));

            await store.RecordPickupAsync(21, bottle.Id, now, CancellationToken.None);
            Assert.True(await store.AddBlockAsync(21, 10, DateTimeOffset.UtcNow, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartContinuationAsync(21, bottle.Id, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPickedAsync(21, bottle.Id, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPickedAsync(99, bottle.Id, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Night_publish_requires_persisted_consent_and_no_active_ban()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-publish-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "night.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "night-gate", AuthorUserId = 10, Content = "夜海", CreatedAt = now, IsNightSea = true };
            await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsNightSeaDraft = true, Draft = bottle.Content }, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.PublishBottleAsync(bottle, now, TimeSpan.Zero, ct));
        await store.ConfirmAgeForTestAsync(10, now, ct);
            await store.BanAsync(10, now.AddDays(1), "test", ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.PublishBottleAsync(bottle, now, TimeSpan.Zero, ct));
            await store.UnbanAsync(10, ct);
            await store.PublishBottleAsync(bottle, now, TimeSpan.Zero, ct);
            Assert.Equal(1, await ScalarIntForTest(Path.Combine(directory, "night.db"), "SELECT COUNT(*) FROM Bottles WHERE BottleNo='night-gate'"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_continuation_hourly_limit_is_enforced_in_the_write_transaction()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-limit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            var ids = new List<Guid>();
            for (var i = 0; i < 6; i++)
            {
                var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = $"story-limit-{i}", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
                await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsStoryDraft = true, Draft = bottle.Content }, ct);
                await store.PublishBottleAsync(bottle, now, TimeSpan.FromDays(7), ct);
                await store.RecordPickupAsync(20, bottle.Id, now, ct);
                ids.Add(bottle.Id);
            }
            foreach (var id in ids.Take(5)) await store.AppendAsync(id, 20, "续写", now, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(ids[5], 20, "第六次", now, ct));
            Assert.Single((await store.GetAsync(ids[5], now, ct))!.Segments);
            Assert.Equal(2, (await store.AppendAsync(ids[5], 20, "稍后续写", now.AddHours(1), ct)).Segments.Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Banned_user_can_still_block_a_picked_author()
    {
        var directory = Directory.CreateTempSubdirectory("drift-banned-block-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "banned-block", AuthorUserId = 10, Content = "test", CreatedAt = now };
            Assert.False(await store.AddBlockAsync(0, 10, now, ct));
            Assert.False(await store.AddBlockAsync(20, 0, now, ct));
            Assert.False(await store.AddBlockAsync(20, 20, now, ct));
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.BanAsync(20, now.AddDays(1), "test", ct);
            var service = new Application.Risk.ModerationService(new Application.Common.SystemClock(), store, store, store, store, store);
            Assert.True((await service.BlockBottleAuthorAsync(20, bottle.Id, ct)).Added);
            var restarted = CreateStore(path);
            Assert.True(await restarted.IsBlockedAsync(20, 10, ct));
            Assert.False((await service.BlockUserAsync(20, 10, ct)).Added);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnsureNotBannedAsync(20, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Bottle_author_block_requires_a_real_pickup()
    {
        var directory = Directory.CreateTempSubdirectory("drift-block-eligibility-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "block-eligibility", AuthorUserId = 10, Content = "测试", CreatedAt = now, IsNightSea = true };
            await store.AddAsync(bottle, ct);
            var service = new Application.Risk.ModerationService(new Application.Common.SystemClock(), store, store, store, store, store);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.BlockBottleAuthorAsync(20, bottle.Id, ct));
            Assert.False(await store.IsBlockedAsync(20, 10, ct));
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            Assert.True((await service.BlockBottleAuthorAsync(20, bottle.Id, ct)).Added);
            Assert.True(await store.IsBlockedAsync(20, 10, ct));
            Assert.False((await service.BlockBottleAuthorAsync(20, bottle.Id, ct)).Added);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Like_uses_transaction_clock_for_ban_expiry()
    {
        var directory = Directory.CreateTempSubdirectory("drift-like-clock-");
        try
        {
            var connection = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            var now = DateTimeOffset.UtcNow;
            var early = new SqliteStore(connection, new FixedClock(now));
            var late = new SqliteStore(connection, new FixedClock(now.AddMinutes(2)));
            var ct = CancellationToken.None;
            await early.InitializeAsync();
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "like-clock", AuthorUserId = 10, Content = "测试", CreatedAt = now };
            await early.AddAsync(bottle, ct);
            await early.RecordPickupAsync(20, bottle.Id, now, ct);
            await early.BanAsync(20, now.AddMinutes(1), "test", ct);
            Assert.False(await early.AddLikeAsync(20, bottle.Id, ct));
            Assert.True(await late.AddLikeAsync(20, bottle.Id, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_like_rechecks_reports_and_blocks_against_all_authors()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-like-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-like", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AppendAsync(bottle.Id, 20, "续写", now, ct);
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 2, 30, "minor", now, ct));
            Assert.False(await store.AddLikeAsync(30, bottle.Id, ct));
            var report = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ResolveSegmentReportAsync(report.Id, 900, false, now, ct));
            await store.BanAsync(20, now.AddDays(1), "test", ct);
            Assert.False(await store.AddLikeAsync(30, bottle.Id, ct));
            await store.UnbanAsync(20, ct);
            Assert.True(await store.AddBlockAsync(20, 30, now, ct));
            Assert.False(await store.AddLikeAsync(30, bottle.Id, ct));
            Assert.Equal(0, await store.CountLikesAsync(bottle.Id, ct));
            await store.RecordPickupAsync(40, bottle.Id, now, ct);
            Assert.True(await store.AddLikeAsync(40, bottle.Id, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Severe_message_report_pauses_queued_delivery_until_review(bool delete)
    {
        var directory = Directory.CreateTempSubdirectory("drift-message-hold-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "message-hold", AuthorUserId = 10, Content = "开头", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 20, ToUserId = 10, Content = "回复", CreatedAtUtc = now };
            await store.AddAsync(message, ct);
            var delivery = Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            var service = new Application.Conversations.ConversationService(new FixedClock(now), store, store, store, store, store, store, store);
            await service.StartFromThreadAsync(10, thread.Id, ct);
            await service.AppendDraftAsync(10, "draft", ct);
            Assert.True(await store.AddConversationReportAsync(10, message.Id, "minor", now, ct));
            var report = Assert.Single(await store.ListConversationReportsAsync(0, 10, ct));
            Assert.Equal(0, await store.GetDueOutboxDeliveriesAsync(now, ct));
            Assert.False(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CommitSendAsync(10, ct));
            Assert.True((await store.GetAsync(10, ct)).IsReplying);
            Assert.Empty(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            Assert.Equal(0, await store.GetDueOutboxDeliveriesAsync(now, ct));
            Assert.True(await store.ResolveConversationReportAsync(report.Id, 900, delete, now, ct));
            Assert.Equal(delete ? 0 : 1, await store.GetDueOutboxDeliveriesAsync(now, ct));
            var later = now.AddMinutes(1);
            Assert.Equal(!delete, await store.TryClaimConversationDeliveryAsync(delivery.Id, later, ct));
            Assert.Empty(await store.GetDueConversationDeliveriesAsync(later, 10, ct));
            await service.CommitSendAsync(10, ct);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bottle_review_pauses_conversation_delivery_and_resumes_on_retention(bool story)
    {
        var directory = Directory.CreateTempSubdirectory("drift-bottle-delivery-hold-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "delivery-hold", AuthorUserId = 10,
                Content = "开头", CreatedAt = now, IsStoryBottle = story };
            await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsStoryDraft = story, Draft = bottle.Content }, ct);
            await store.PublishBottleAsync(bottle, now, TimeSpan.Zero, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            await store.AddAsync(new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id,
                FromUserId = 20, ToUserId = 10, Content = "回复", CreatedAtUtc = now }, ct);
            var delivery = Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            Assert.Equal(1, await store.GetDueOutboxDeliveriesAsync(now, ct));
            if (story)
                Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct));
            else
                Assert.True(await store.AddReportAsync(20, 10, bottle.Id, now, ct));
            Assert.Empty(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            Assert.Equal(0, await store.GetDueOutboxDeliveriesAsync(now, ct));
            Assert.False(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
            if (story)
            {
                var report = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
                Assert.True(await store.ResolveSegmentReportAsync(report.Id, 900, false, now, ct));
            }
            else
                Assert.True(await store.ReviewReportAsync(bottle.Id, 10, 900, now, ct));
            Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            Assert.Equal(1, await store.GetDueOutboxDeliveriesAsync(now, ct));
            Assert.True(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
            await store.SetModerationHoldAsync(bottle.Id, true, now, ct);
            Assert.Equal(0, await store.GetDueOutboxDeliveriesAsync(now.AddMinutes(3), ct));
            await store.SetModerationHoldAsync(bottle.Id, false, now, ct);
            Assert.Equal(1, await store.GetDueOutboxDeliveriesAsync(now.AddMinutes(3), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Failed_notification_health_counts_each_delivery_queue_only_when_failed()
    {
        var directory = Directory.CreateTempSubdirectory("drift-failed-health-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            Assert.Equal(0, await store.GetFailedNotificationDeliveriesAsync(ct));
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ConversationMessageOutbox(MessageId,Status,AvailableAtUtc) VALUES('m','Failed','now');
                INSERT INTO StoryCompletionOutbox(StoryId,RecipientUserId,Status,AvailableAtUtc) VALUES('s',1,'Failed','now');
                INSERT INTO FeedbackNotificationOutbox(AdminUserId,FeedbackId,Status,AvailableAtUtc) VALUES(1,1,'Failed','now');
                INSERT INTO BlindPairNotices(ExchangeId,RecipientUserId,Status,AvailableAtUtc) VALUES('e',1,'Failed','now');
                INSERT INTO BlindReviewNotices(ExchangeId,RecipientUserId,Ready,Status,AvailableAtUtc) VALUES('e',1,1,'Failed','now');
                """;
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.Equal(5, await store.GetFailedNotificationDeliveriesAsync(ct));
            cmd.CommandText = "UPDATE ConversationMessageOutbox SET Status='Cancelled';";
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.Equal(4, await store.GetFailedNotificationDeliveriesAsync(ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Reply_commit_and_delivery_respect_legacy_user_blocks()
    {
        var directory = Directory.CreateTempSubdirectory("drift-reply-legacy-block-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "hello");
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var draftId = Guid.NewGuid();
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, ReplyDraftId = draftId, FromUserId = 20, ToUserId = 10, Content = "reply", CreatedAtUtc = now };
            await store.SaveAsync(new UserState { UserId = 20, IsReplying = true, ReplyThreadId = thread.Id, ReplyDraftId = draftId, ReplyDraft = message.Content }, ct);
            await store.SaveAsync(new UserState { UserId = 10, BlockedUserIds = [20] }, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendReplyDraftAsync(20, draftId, "extra", ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitReplyAsync(message, now, ct));
            await using (var db = new SqliteConnection(TestConnection(path)))
            {
                await db.OpenAsync(ct);
                await using var reset = db.CreateCommand();
                reset.CommandText = "DELETE FROM UserStates WHERE UserId=10";
                await reset.ExecuteNonQueryAsync(ct);
            }
            await store.CommitReplyAsync(message, now, ct);
            var delivery = Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            await store.SaveAsync(new UserState { UserId = 20, BlockedUserIds = [10] }, ct);
            Assert.False(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
            Assert.Empty(await store.GetDueConversationDeliveriesAsync(now.AddHours(1), 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Reply_edit_rejects_corrupt_other_participant_state()
    {
        var directory = Directory.CreateTempSubdirectory("drift-reply-corrupt-state-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "hello");
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var draft = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsReplying = true, ReplyThreadId = thread.Id, ReplyDraftId = draft }, ct);
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES(10,'{broken')";
            await cmd.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendReplyDraftAsync(20, draft, "reply", ct));
            Assert.Empty((await store.GetAsync(20, ct)).ReplyDraft);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Reply_draft_cannot_be_edited_when_photo_returns_to_review()
    {
        var directory = Directory.CreateTempSubdirectory("drift-reply-photo-review-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = await AddBottle(store, 10, now, "hello");
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var draftId = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsReplying = true, ReplyThreadId = thread.Id, ReplyDraftId = draftId }, ct);
            await using var db = new SqliteConnection(TestConnection(path));
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO PhotoBottleRecords(BottleId,ImageFileId,Sha256,FingerprintsJson,Status,CreatedAtUtc) VALUES($id,'file','hash','[]','Pending', $at)";
            cmd.Parameters.AddWithValue("$id", bottle.Id.ToString());
            cmd.Parameters.AddWithValue("$at", now.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendReplyDraftAsync(20, draftId, "reply", ct));
            cmd.CommandText = "UPDATE PhotoBottleRecords SET Status='Published' WHERE BottleId=$id";
            await cmd.ExecuteNonQueryAsync(ct);
            await store.AppendReplyDraftAsync(20, draftId, "reply", ct);
            Assert.Equal("reply", (await store.GetAsync(20, ct)).ReplyDraft);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Conversation_delivery_expired_leases_stop_after_five_claims()
    {
        var directory = Directory.CreateTempSubdirectory("drift-reply-lease-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "reply-lease", AuthorUserId = 10, Content = "start", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            await store.AddAsync(new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id,
                FromUserId = 20, ToUserId = 10, Content = "reply", CreatedAtUtc = now }, ct);
            var delivery = Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            for (var attempt = 0; attempt < 5; attempt++)
            {
                store = CreateStore(path);
                Assert.True(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
                Assert.False(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
                now = now.AddMinutes(3);
            }
            Assert.False(await CreateStore(path).TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ConversationMessageOutbox WHERE Status='Failed' AND Attempts=5"));
            Assert.Empty(await store.GetDueConversationDeliveriesAsync(now.AddHours(1), 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Deleting_reported_message_cancels_inflight_delivery_retries()
    {
        var directory = Directory.CreateTempSubdirectory("drift-message-delete-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "message-delete", AuthorUserId = 10, Content = "开头", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 20, ToUserId = 10, Content = "回复", CreatedAtUtc = now };
            await store.AddAsync(message, ct);
            var delivery = Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            Assert.True(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
            Assert.True(await store.AddConversationReportAsync(10, message.Id, "minor", now, ct));
            var report = Assert.Single(await store.ListConversationReportsAsync(0, 10, ct));
            Assert.True(await store.ResolveConversationReportAsync(report.Id, 900, true, now, ct));
            await store.RetryConversationDeliveryAsync(delivery.Id, now, ct);
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM ConversationMessageOutbox WHERE Status='Cancelled'"));
            Assert.Empty(await store.GetDueConversationDeliveriesAsync(now.AddHours(1), 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_report_blocks_reply_commit_and_cancels_queued_delivery()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-reply-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-reply-hold", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsStoryDraft = true, Draft = bottle.Content }, ct);
            await store.PublishBottleAsync(bottle, now, TimeSpan.Zero, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 10, 20, now, ct);
            var message = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 20, ToUserId = 10, Content = "回复", CreatedAtUtc = now };
            await store.SaveAsync(new UserState { UserId = 20, IsReplying = true, ReplyThreadId = thread.Id, ReplyDraft = message.Content }, ct);
            await store.SaveAsync(new UserState { UserId = 10, BlockedThreadIds = [thread.Id] }, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitReplyAsync(message, now, ct));
            await using (var db = new SqliteConnection(TestConnection(Path.Combine(directory, "story.db"))))
            {
                await db.OpenAsync(ct);
                await using var reset = db.CreateCommand();
                reset.CommandText = "DELETE FROM UserStates WHERE UserId=10";
                await reset.ExecuteNonQueryAsync(ct);
            }
            await store.CommitReplyAsync(message, now, ct);
            var delivery = Assert.Single(await store.GetDueConversationDeliveriesAsync(now, 10, ct));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct));
            Assert.False(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
            var next = new ConversationMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 20, ToUserId = 10, Content = "再回复", CreatedAtUtc = now };
            await store.SaveAsync(new UserState { UserId = 20, IsReplying = true, ReplyThreadId = thread.Id, ReplyDraft = next.Content }, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitReplyAsync(next, now, ct));
            Assert.True((await store.GetAsync(20, ct)).IsReplying);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_segment_report_holds_story_until_all_reports_resolved()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-report-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-report", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsStoryDraft = true, Draft = bottle.Content }, ct);
            await store.PublishBottleAsync(bottle, now, TimeSpan.FromDays(7), ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.RecordPickupAsync(21, bottle.Id, now, ct);
            await store.SaveAsync(new UserState { UserId = 21, IsContinuingStory = true, StoryBottleId = bottle.Id, StoryDraft = "草稿" }, ct);
            await store.RecordPickupAsync(22, bottle.Id, now, ct);
            await store.RecordPickupAsync(23, bottle.Id, now, ct);
            await store.BanAsync(24, now.AddHours(1), "test", ct);
            await store.RecordPickupAsync(24, bottle.Id, now, ct);
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 24, "minor", now, ct));
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 99, "minor", now, ct));
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 10, "minor", now, ct));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct, [900]));
            var alerts = await store.GetDueAsync(now, 10, ct);
            Assert.Equal(bottle.Id, Assert.Single(alerts).BottleId);
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 20, "other", now, ct));
            Assert.Null(await store.GetAsync(bottle.Id, now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendDraftAsync(bottle.Id, 21, "追加", now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitDraftAsync(bottle.Id, 21, Guid.NewGuid(), "草稿", now, ct));
            var report = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.Equal(10, report.AuthorUserId);
            Assert.True(await store.ResolveSegmentReportAsync(report.Id, 900, false, now, ct));
            Assert.NotNull(await store.GetAsync(bottle.Id, now, ct));
            Assert.False(await store.ResolveSegmentReportAsync(report.Id, 900, true, now, ct));
            Assert.Equal(1, await ScalarIntForTest(Path.Combine(directory, "story.db"),
                "SELECT COUNT(*) FROM AdminAudit WHERE AdminUserId=900 AND Action='story.report.retain'"));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 21, "other", now, ct));
            var second = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ResolveSegmentReportAsync(second.Id, 900, true, now, ct, second.Revision));
            Assert.Equal(1, await ScalarIntForTest(Path.Combine(directory, "story.db"),
                "SELECT COUNT(*) FROM AdminAudit WHERE AdminUserId=900 AND Action='story.report.delete'"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_submission_checks_blocks_and_clears_draft_atomically_under_duplicate_commit()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-atomic-submit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-atomic-submit", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsStoryDraft = true, Draft = bottle.Content }, CancellationToken.None);
            Assert.Equal(1, await store.PublishBottleAsync(bottle, now, TimeSpan.FromDays(7), CancellationToken.None));

            await store.RecordPickupAsync(21, bottle.Id, now, CancellationToken.None);
            await store.SaveAsync(new UserState { UserId = 21, IsContinuingStory = true, StoryBottleId = bottle.Id, StoryDraft = "受屏蔽续写" }, CancellationToken.None);
            await store.AddBlockAsync(10, 21, now, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitDraftAsync(bottle.Id, 21, Guid.NewGuid(), "受屏蔽续写", now.AddSeconds(1), CancellationToken.None));
            Assert.Single((await store.GetAsync(bottle.Id, now.AddSeconds(2), CancellationToken.None))!.Segments);
            Assert.True((await store.GetAsync(21, CancellationToken.None)).IsContinuingStory);

            await using (var db = new SqliteConnection(TestConnection(Path.Combine(directory, "story.db"))))
            {
                await db.OpenAsync();
                await using var remove = db.CreateCommand();
                remove.CommandText = "DELETE FROM Blocks WHERE BlockerUserId IN (10,21) AND BlockedUserId IN (10,21)";
                await remove.ExecuteNonQueryAsync();
            }
            var draftId = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 21, IsContinuingStory = true, StoryBottleId = bottle.Id, StoryDraftId = draftId, StoryDraftSegmentCount = 1, StoryDraft = "唯一提交" }, CancellationToken.None);

            await store.BanAsync(21, now.AddDays(1), "test", CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendDraftAsync(bottle.Id, 21, "追加", now, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitDraftAsync(bottle.Id, 21, draftId, "唯一提交", now, CancellationToken.None));
            await store.UnbanAsync(21, CancellationToken.None);

            async Task<bool> SubmitAsync()
            {
                try
                {
                    await store.SubmitDraftAsync(bottle.Id, 21, draftId, "唯一提交", now.AddMinutes(1), CancellationToken.None);
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            }

            var results = await Task.WhenAll(SubmitAsync(), SubmitAsync());
            Assert.Single(results.Where(success => success));
            var story = await store.GetAsync(bottle.Id, now.AddMinutes(2), CancellationToken.None);
            Assert.Equal(new[] { 1, 2 }, story!.Segments.Select(segment => segment.Sequence));
            var userState = await store.GetAsync(21, CancellationToken.None);
            Assert.False(userState.IsContinuingStory);
            Assert.Null(userState.StoryBottleId);
            Assert.Equal("", userState.StoryDraft);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_service_replays_committed_draft_without_consuming_a_new_draft()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-receipt-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "story.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-receipt", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsStoryDraft = true, Draft = bottle.Content }, ct);
            await store.PublishBottleAsync(bottle, now, TimeSpan.FromMinutes(1), ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var draft = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsContinuingStory = true, StoryBottleId = bottle.Id, StoryDraftId = draft, StoryDraftSegmentCount = 1, StoryDraft = "续写" }, ct);
            var service = new Application.Stories.StoryService(store, store, new Application.Common.SystemClock(), store, store, store);
            var results = await Task.WhenAll(service.SubmitAsync(20, ct, draft), service.SubmitAsync(20, ct, draft));
            Assert.All(results, story => Assert.Equal(2, story.Segments.Count));
            Assert.Equal(bottle.Id, await store.FindSubmittedDraftAsync(20, draft, ct));
            Assert.Null(await store.FindSubmittedDraftAsync(21, draft, ct));
            var nextDraft = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 20, IsContinuingStory = true, StoryBottleId = bottle.Id, StoryDraftId = nextDraft, StoryDraft = "新草稿" }, ct);
            Assert.Equal(2, (await service.SubmitAsync(20, ct, draft)).Segments.Count);
            Assert.Equal(nextDraft, (await store.GetAsync(20, ct)).StoryDraftId);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_draft_append_racing_submit_cannot_restore_a_committed_draft()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-draft-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-draft-race", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.SaveAsync(new UserState { UserId = 10, IsComposing = true, IsStoryDraft = true, Draft = bottle.Content }, CancellationToken.None);
            Assert.Equal(1, await store.PublishBottleAsync(bottle, now, TimeSpan.FromDays(7), CancellationToken.None));
            await store.RecordPickupAsync(21, bottle.Id, now, CancellationToken.None);
            var draftId = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 21, IsContinuingStory = true, StoryBottleId = bottle.Id, StoryDraftId = draftId, StoryDraft = "初稿" }, CancellationToken.None);

            async Task<bool> AppendAsync()
            {
                try { await store.AppendDraftAsync(bottle.Id, 21, "并发追加", now.AddMinutes(1), CancellationToken.None); return true; }
                catch (InvalidOperationException) { return false; }
            }
            async Task<bool> SubmitAsync()
            {
                try { await store.SubmitDraftAsync(bottle.Id, 21, draftId, "初稿", now.AddMinutes(1), CancellationToken.None); return true; }
                catch (InvalidOperationException) { return false; }
            }

            var outcomes = await Task.WhenAll(AppendAsync(), SubmitAsync());
            Assert.Single(outcomes.Where(succeeded => succeeded));
            var state = await store.GetAsync(21, CancellationToken.None);
            var story = await store.GetAsync(bottle.Id, now.AddMinutes(2), CancellationToken.None);
            if (outcomes[0])
            {
                Assert.True(state.IsContinuingStory);
                Assert.Equal("初稿\n并发追加", state.StoryDraft);
                Assert.Single(story!.Segments);
            }
            else
            {
                Assert.False(state.IsContinuingStory);
                Assert.Equal("", state.StoryDraft);
                Assert.Equal(2, story!.Segments.Count);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Expired_stories_are_closed_in_bounded_batches()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-batch-").FullName;
        try
        {
            var path = Path.Combine(directory, "story.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var created = DateTimeOffset.UtcNow.AddDays(-8);
            for (var i = 1; i <= 101; i++)
            {
                await store.SaveAsync(new UserState { UserId = i, IsComposing = true, IsStoryDraft = true, Draft = "开头" }, ct);
                var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = $"batch-{i}", AuthorUserId = i, Content = "开头", CreatedAt = created, IsStoryBottle = true };
                await store.PublishBottleAsync(bottle, created, TimeSpan.FromMinutes(1), ct);
            }
            async Task<long> OpenCount()
            {
                await using var db = new SqliteConnection(TestConnection(path));
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM StoryBottles WHERE IsClosed=0";
                return (long)(await cmd.ExecuteScalarAsync(ct))!;
            }
            await store.SaveAsync(new UserState { UserId = 999, PickupQuota = 1 }, ct);
            var pickup = await store.TryPickupAsync(999, created.AddDays(8), created.AddDays(-1), 10, false, ct);
            Assert.Equal(AtomicPickupFailure.NoEligibleBottle, pickup.Failure);
            Assert.Equal(101, await OpenCount());
            await store.CloseExpiredAsync(created.AddDays(8), ct);
            Assert.Equal(1, await OpenCount());
            await store.CloseExpiredAsync(created.AddDays(8), ct);
            Assert.Equal(0, await OpenCount());
            await store.CloseExpiredAsync(created.AddDays(8), ct);
            Assert.Equal(0, await OpenCount());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Story_closes_after_seven_days_without_continuation_and_is_not_pickable()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-timeout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var created = DateTimeOffset.UtcNow.AddDays(-7);
            await store.SaveAsync(new UserState { UserId = 1, IsComposing = true, IsStoryDraft = true, Draft = "沉睡的开头" }, CancellationToken.None);
            var root = new Bottle { Id = Guid.NewGuid(), BottleNo = "20261222-story02", AuthorUserId = 1, Content = "沉睡的开头", CreatedAt = created, IsStoryBottle = true };
            await store.PublishBottleAsync(root, created, TimeSpan.FromMinutes(1), CancellationToken.None);
            var timeout = created.AddDays(7);

            var story = await store.GetAsync(root.Id, timeout, CancellationToken.None);

            Assert.NotNull(story);
            Assert.True(story.IsClosed);
            Assert.Single(await store.GetDueCompletionNotificationsAsync(timeout, 10, CancellationToken.None));
            await store.SaveAsync(new UserState { UserId = 2, PickupQuota = 1 }, CancellationToken.None);
            Assert.Equal(Application.Bottles.Contracts.AtomicPickupFailure.NoEligibleBottle,
                (await store.TryPickupAsync(2, timeout, timeout.AddDays(-90), 10, false, CancellationToken.None)).Failure);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Story_continuation_rate_uses_story_pickups_as_denominator()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-metrics-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var story = new Bottle { Id = Guid.NewGuid(), BottleNo = "20261222-story03", AuthorUserId = 1, Content = "开头", CreatedAt = now.AddDays(-20), IsStoryBottle = true };
            await store.AddAsync(story, CancellationToken.None);
            await store.RecordEventAsync(2, "pickup", story.Id, now.AddDays(-10), CancellationToken.None);
            await store.RecordEventAsync(2, "story_continue", story.Id, now.AddDays(-9), CancellationToken.None);
            await store.RecordEventAsync(3, "pickup", story.Id, now.AddDays(-10), CancellationToken.None);
            await store.RecordEventAsync(3, "story_continue", story.Id, now.AddDays(-2), CancellationToken.None);
            await store.RecordEventAsync(4, "pickup", story.Id, now.AddMinutes(-30), CancellationToken.None);
            var otherStory = new Bottle { Id = Guid.NewGuid(), BottleNo = "20261222-story04", AuthorUserId = 1, Content = "另一个开头", CreatedAt = now.AddDays(-20), IsStoryBottle = true };
            await store.AddAsync(otherStory, CancellationToken.None);
            await store.RecordEventAsync(2, "pickup", otherStory.Id, now.AddDays(-10), CancellationToken.None);
            await store.RecordEventAsync(2, "story_continue", otherStory.Id, now.AddDays(-9), CancellationToken.None);
            await store.RecordEventAsync(3, "story_continue", otherStory.Id, now.AddDays(-9), CancellationToken.None);
            await store.RecordEventAsync(2, "pickup", otherStory.Id, now.AddDays(-10), CancellationToken.None);
            await store.RecordEventAsync(2, "pickup", otherStory.Id, now.AddDays(-10), CancellationToken.None);

            var metrics = await store.GetProductAnalyticsAsync(now, CancellationToken.None);

            Assert.Equal(2, metrics.MatureStoryPickups);
            Assert.Equal(1, metrics.MatureStoryContinuers);
            Assert.Equal(50d, metrics.StoryContinuationRatePercent, 8);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Completed_story_can_be_reopened_by_author_and_participants_only()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-view-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-view", AuthorUserId = 10, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, CancellationToken.None);
            for (var userId = 11; userId <= 14; userId++)
            {
                await store.RecordPickupAsync(userId, bottle.Id, now, CancellationToken.None);
                await store.AppendAsync(bottle.Id, userId, $"第 {userId} 段", now.AddMinutes(userId), CancellationToken.None);
            }

            var service = new Application.Stories.StoryService(store, store, new SystemClock(), store, store, store);
            Assert.Equal(5, (await service.GetCompletedAsync(10, bottle.Id, CancellationToken.None)).Segments.Count);
            Assert.Equal(5, (await service.GetCompletedAsync(12, bottle.Id, CancellationToken.None)).Segments.Count);
            await store.RecordPickupAsync(99, bottle.Id, now, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPickedAsync(99, bottle.Id, CancellationToken.None));
            Assert.Equal(5, (await service.GetPickedAsync(12, bottle.Id, CancellationToken.None)).Segments.Count);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetCompletedAsync(99, bottle.Id, CancellationToken.None));
            Assert.Equal(bottle.Id, Assert.Single(await service.ListCompletedAsync(10, 1, CancellationToken.None)).BottleId);
            Assert.Equal(bottle.Id, Assert.Single(await service.ListCompletedAsync(12, 1, CancellationToken.None)).BottleId);
            Assert.Empty(await service.ListCompletedAsync(99, 1, CancellationToken.None));
            Assert.Empty(await service.ListCompletedAsync(10, 2, CancellationToken.None));
            await store.AddBlockAsync(12, 14, now, CancellationToken.None);
            Assert.Empty(await service.ListCompletedAsync(12, 1, CancellationToken.None));
            await store.BanAsync(10, now.AddDays(1), "test", CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetCompletedAsync(10, bottle.Id, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPickedAsync(10, bottle.Id, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ListCompletedAsync(10, 1, CancellationToken.None));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Completed_story_list_paginates_expired_stories_and_excludes_holds()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-list-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "story.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var ids = new List<Guid>();
            for (var i = 0; i < 7; i++)
            {
                var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = $"list-{i}", AuthorUserId = 10,
                    Content = "开头", CreatedAt = now.AddDays(-8).AddMinutes(i), IsStoryBottle = true };
                await store.AddAsync(bottle, ct);
                ids.Add(bottle.Id);
            }
            var service = new Application.Stories.StoryService(store, store, new SystemClock(), store, store, store);
            var first = await service.ListCompletedAsync(10, 1, ct);
            var second = await service.ListCompletedAsync(10, 2, ct);
            Assert.Equal(6, first.Count);
            Assert.Equal(2, second.Count);
            Assert.Equal(ids.AsEnumerable().Reverse().Take(5), first.Take(5).Select(s => s.BottleId));
            Assert.Equal(ids.Take(2).Reverse(), second.Select(s => s.BottleId));
            await store.SetModerationHoldAsync(ids[6], true, now, ct);
            Assert.DoesNotContain(await service.ListCompletedAsync(10, 1, ct), s => s.BottleId == ids[6]);
            Assert.Empty(await service.ListCompletedAsync(99, 1, ct));
            Assert.True((await service.GetCompletedAsync(10, ids[0], ct)).IsClosed);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_expiry_uses_transaction_clock_for_reads_and_background_sweeps()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-expiry-clock-");
        try
        {
            var connection = $"Data Source={Path.Combine(directory.FullName, "story.db")};Pooling=False";
            var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var early = new SqliteStore(connection, new FixedClock(start.AddDays(7).AddTicks(-1)));
            var late = new SqliteStore(connection, new FixedClock(start.AddDays(7)));
            var ct = CancellationToken.None;
            await early.InitializeAsync();
            var root = new Bottle { Id = Guid.NewGuid(), BottleNo = "expiry-clock", AuthorUserId = 1, Content = "start", CreatedAt = start, IsStoryBottle = true };
            await early.AddAsync(root, ct);

            Assert.False((await early.GetAsync(root.Id, start.AddDays(8), ct))!.IsClosed);
            await early.CloseExpiredAsync(start.AddDays(8), ct);
            Assert.Empty(await early.GetDueCompletionNotificationsAsync(start.AddDays(8), 10, ct));
            Assert.True((await late.GetAsync(root.Id, start.AddDays(6), ct))!.IsClosed);
            Assert.Single(await late.GetDueCompletionNotificationsAsync(start.AddDays(7), 10, ct));

            var second = new Bottle { Id = Guid.NewGuid(), BottleNo = "expiry-clock-2", AuthorUserId = 2, Content = "start", CreatedAt = start, IsStoryBottle = true };
            await early.AddAsync(second, ct);
            await late.CloseExpiredAsync(start.AddDays(6), ct);
            Assert.True((await late.GetAsync(second.Id, start.AddDays(6), ct))!.IsClosed);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_draft_cannot_append_after_transaction_clock_reaches_expiry()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-draft-clock-");
        try
        {
            var connection = $"Data Source={Path.Combine(directory.FullName, "story.db")};Pooling=False";
            var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var early = new SqliteStore(connection, new FixedClock(start.AddDays(7).AddTicks(-1)));
            var late = new SqliteStore(connection, new FixedClock(start.AddDays(7)));
            var ct = CancellationToken.None;
            await early.InitializeAsync();
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "draft-clock", AuthorUserId = 1, Content = "start", CreatedAt = start, IsStoryBottle = true };
            await early.AddAsync(bottle, ct);
            await early.RecordPickupAsync(2, bottle.Id, start, ct);
            var draft = Guid.NewGuid();
            await early.SaveAsync(new UserState { UserId = 2, IsContinuingStory = true, StoryBottleId = bottle.Id, StoryDraftId = draft }, ct);
            await early.AppendDraftAsync(bottle.Id, 2, "first", start, ct, draft, 1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => late.AppendDraftAsync(bottle.Id, 2, "late", start, ct, draft, 2));
            Assert.Equal("first", (await late.GetAsync(2, ct)).StoryDraft);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_clock_rollback_cannot_move_last_activity_backwards()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-clock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var root = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-clock", AuthorUserId = 1, Content = "start", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(root, ct);
            await store.RecordPickupAsync(2, root.Id, now, ct);
            await store.RecordPickupAsync(3, root.Id, now, ct);
            await store.AppendAsync(root.Id, 2, "second", now.AddMinutes(2), ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(root.Id, 3, "third", now.AddMinutes(1), ct));
            var story = (await store.GetAsync(root.Id, now.AddMinutes(2), ct))!;
            Assert.Equal(2, story.Segments.Count);
            Assert.Equal(now.AddMinutes(2), story.LastSegmentAtUtc);
            Assert.Equal(3, (await store.AppendAsync(root.Id, 3, "third", now.AddMinutes(3), ct)).Segments.Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Concurrent_story_writers_get_unique_sequences_and_stop_at_five_segments()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "story.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var root = new Bottle { Id = Guid.NewGuid(), BottleNo = "20261222-story04", AuthorUserId = 1, Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(root, CancellationToken.None);
            foreach (var userId in Enumerable.Range(2, 12)) await store.RecordPickupAsync(userId, root.Id, now, CancellationToken.None);
            var results = await Task.WhenAll(Enumerable.Range(2, 12).Select(async userId =>
            {
                try { await store.AppendAsync(root.Id, userId, $"续写-{userId}", now.AddSeconds(12), CancellationToken.None); return true; }
                catch (InvalidOperationException) { return false; }
            }));

            var story = await store.GetAsync(root.Id, now.AddMinutes(1), CancellationToken.None);
            Assert.Equal(4, results.Count(result => result));
            Assert.Equal(new[] { 1, 2, 3, 4, 5 }, story!.Segments.Select(segment => segment.Sequence));
            Assert.Equal(5, story.Segments.Select(segment => segment.AuthorUserId).Distinct().Count());
            Assert.True(story.IsClosed);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Blind_photo_preflight_and_commit_reject_newly_blocked_pair()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-preflight-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            Assert.True(await store.CanSubmitPhotoAsync(id, 101, now, ct));
            await store.AddBlockAsync(102, 101, now, ct);
            Assert.False(await store.CanSubmitPhotoAsync(id, 101, now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitPhotoAsync(id, 101, "safe", new string('A', 64), now, ct));
            Assert.Empty(await store.ListReviewQueueAsync(10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_review_challenge_is_bound_to_admin_expires_and_is_single_use()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-challenge-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            Assert.False(await store.ReviewPhotoAsync(900, id, 101, true, now, ct));
            Assert.False(await store.ReviewPhotoAsync(900, id, 101, true, now, ct, approvalToken: "invalid"));
            Assert.Null(await store.IssueReviewApprovalAsync(102, id, 101, now, ct));
            var old = Assert.IsType<string>(await store.IssueReviewApprovalAsync(900, id, 101, now, ct));
            Assert.False(await store.ApproveWithTokenAsync(901, old, now, ct));
            Assert.False(await store.ApproveWithTokenAsync(900, old, now.AddMinutes(6), ct));
            var token = Assert.IsType<string>(await store.IssueReviewApprovalAsync(900, id, 101, now, ct));
            Assert.Null(await store.GetReviewApprovalAsync(-42, id, 101, now, ct));
            var webToken = Assert.IsType<string>(await store.IssueReviewApprovalAsync(-42, id, 101, now, ct));
            Assert.Equal(webToken, await store.GetReviewApprovalAsync(-42, id, 101, now, ct));
            Assert.Null(await store.GetReviewApprovalAsync(-42, id, 102, now, ct));
            Assert.Null(await store.GetReviewApprovalAsync(-42, id, 101, now.AddMinutes(6), ct));
            Assert.False(await store.ApproveWithTokenAsync(900, token, now, ct));
            Assert.False(await store.ApproveWithTokenAsync(900, token, now, ct, Application.BlindExchange.BlindReviewChecks.Ordinary));
            Assert.Null(await store.RecordReviewCheckAsync(901, token, Application.BlindExchange.BlindReviewChecks.Ordinary, now, ct));
            Assert.Null(await store.RecordReviewCheckAsync(900, token, Application.BlindExchange.BlindReviewChecks.Ordinary, now.AddMinutes(6), ct));
            Assert.Null(await store.RecordReviewCheckAsync(900, token, Application.BlindExchange.BlindReviewChecks.Adult, now, ct));
            Assert.False(await store.ApproveWithTokenAsync(900, token, now, ct, Application.BlindExchange.BlindReviewChecks.Required));
            await store.ConfirmTelegramChecksAsync(900, token, now, ct);
            Assert.True(await store.ApproveWithTokenAsync(900, token, now, ct, Application.BlindExchange.BlindReviewChecks.Required));
            Assert.False(await store.ApproveWithTokenAsync(900, token, now, ct));
            Assert.Equal(1, await ScalarIntForTest(Path.Combine(directory, "blind.db"),
                "SELECT COUNT(*) FROM AdminAudit WHERE Action='blind.photo.approve' AND Details LIKE '%普通档%本人%成年%自愿同意%'"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_exchange_can_withdraw_after_confirmation_only_before_delivery_starts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-withdraw-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, id, now, ct);
            await store.ConfirmRevealAsync(102, id, now, ct);
            Assert.True((await store.GetCurrentAsync(101, now, ct))!.CanWithdraw);
            var deliveries = await store.GetDueDeliveriesAsync(now, 10, ct);
            Assert.True(await store.WithdrawAsync(101, id, now, ct));
            Assert.False(await store.TryClaimDeliveryAsync(deliveries[0].Id, now, ct));
            Assert.Empty(await store.GetDueDeliveriesAsync(now, 10, ct));
            Assert.Equal(0, await ScalarIntForTest(Path.Combine(directory, "blind.db"), "SELECT COUNT(*) FROM BlindExchangePhotos"));
            Assert.Equal(id, Assert.Single(await store.ListResettableExchangesAsync(ct)).Id);
            Assert.False(await store.ResetClosedExchangeAsync(id, 0, now, ct));
            Assert.True(await store.ResetClosedExchangeAsync(id, -1, now, ct));
            Assert.False(await store.ResetClosedExchangeAsync(id, 900, now, ct));
            Assert.True(await store.HasUnacceptedInviteAsync(101, ct));
            Assert.True(await store.HasUnacceptedInviteAsync(102, ct));
            Assert.False(await store.HasWaitingInviteAsync(101, ct));
            Assert.Null(await store.GetCurrentAsync(101, now, ct));
            Assert.Null(await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct));
            Assert.True(await store.HasWaitingInviteAsync(101, ct));
            var newId = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            Assert.False(await store.HasWaitingInviteAsync(101, ct));
            Assert.False(await store.HasWaitingInviteAsync(102, ct));
            Assert.NotEqual(id, newId);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Pickup_excludes_both_block_directions_without_legacy_state()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-block-directions-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blocks.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Domain.Bottles.Bottle
            {
                Id = Guid.NewGuid(), BottleNo = "block-test", AuthorUserId = 101,
                Content = "test", CreatedAt = now
            };
            await store.AddAsync(bottle, ct);
            await store.RegisterUserAsync(102, now, 3, ct);
            await store.RegisterUserAsync(103, now, 3, ct);
            await store.AddBlockAsync(102, 101, now, ct);
            await store.AddBlockAsync(101, 103, now, ct);
            Assert.Equal(AtomicPickupFailure.NoEligibleBottle,
                (await store.TryPickupAsync(102, now, now.AddDays(-90), 10, false, ct)).Failure);
            Assert.Equal(AtomicPickupFailure.NoEligibleBottle,
                (await store.TryPickupAsync(103, now, now.AddDays(-90), 10, false, ct)).Failure);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_risk_new_report_after_review_notifies_again()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-repeat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            Assert.True(await store.ReportAsync(id, 101, "minor", now, ct, [900]));
            var report = Assert.Single(await store.ListReportsAsync(10, ct));
            var alert = Assert.Single(await store.GetDueRiskAlertsAsync(now, 10, ct));
            Assert.True(await store.TryClaimRiskAlertAsync(alert.Id, now, ct));
            Assert.True(await store.CanDeliverRiskAlertAsync(alert.Id, ct));
            await store.CompleteRiskAlertAsync(alert.Id, ct);
            Assert.True(await store.ResolveReportAsync(report.Id, 900, now, ct, report.Reason));
            Assert.False(await store.CanDeliverRiskAlertAsync(alert.Id, ct));
            Assert.True(await store.ReportAsync(id, 102, "minor", now, ct, [900]));
            var next = Assert.Single(await store.GetDueRiskAlertsAsync(now, 10, ct));
            Assert.NotEqual(alert.Id, next.Id);
            Assert.Equal("minor", next.Reason);
            Assert.False(await store.ReportAsync(id, 102, "minor", now, ct, [900]));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_risk_pair_exclusion_migration_backfills_existing_reports()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-exclusion-migration-");
        try
        {
            var path = Path.Combine(directory.FullName, "blind.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            Assert.True(await store.ReportAsync(id, 101, "minor", now, ct, [900]));
            await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "DROP TABLE BlindRiskPairExclusions; DELETE FROM SchemaMigrations WHERE MigrationId='20270129_blind_risk_pair_exclusions'";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            var restarted = CreateStore(path);
            await restarted.InitializeAsync();
            var report = Assert.Single(await restarted.ListReportsAsync(10, ct));
            Assert.True(await restarted.ResolveReportAsync(report.Id, 900, now, ct, report.Reason));
            Assert.True(await restarted.ResetClosedExchangeAsync(id, 900, now, ct));
            Assert.Null(await restarted.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct));
            Assert.Null(await restarted.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Reported_blind_exchange_requires_all_reviews_before_reset_and_fresh_consent()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-reported-reset-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            Assert.True(await store.ReportAsync(id, 101, "minor", now, ct, [900]));
            Assert.True(await store.ReportAsync(id, 102, "consent", now, ct, [900]));
            Assert.Empty(await store.ListResettableExchangesAsync(ct));
            Assert.False(await store.ResetClosedExchangeAsync(id, 900, now, ct));
            var reports = await store.ListReportsAsync(10, ct);
            Assert.True(await store.ResolveReportAsync(reports[0].Id, 900, now, ct, reports[0].Reason));
            Assert.False(await store.ResetClosedExchangeAsync(id, 900, now, ct));
            Assert.True(await store.ResolveReportAsync(reports[1].Id, 900, now, ct, reports[1].Reason));
            Assert.Equal(id, Assert.Single(await store.ListResettableExchangesAsync(ct)).Id);
            Assert.True(await store.ResetClosedExchangeAsync(id, 900, now, ct));
            Assert.Null(await store.GetCurrentAsync(101, now, ct));
            Assert.Null(await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct));
            Assert.Null(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            await store.InviteAsync(900, 103, now, ct);
            var next = Assert.IsType<Guid>(await store.AcceptInviteAsync(103, "blind-own-photo-consent-v2", now, ct));
            Assert.Equal(103, (await store.GetCurrentAsync(101, now, ct))!.PartnerUserId);
            Assert.NotEqual(id, next);
            Assert.False(await store.ReportAsync(id, 101, "consent", now, ct, [900]));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_risk_escalation_reopens_review_and_notifies_without_duplicate_alerts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-escalate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            Assert.True(await store.ReportAsync(id, 101, "other", now, ct, [900]));
            var first = Assert.Single(await store.ListReportsAsync(10, ct));
            var oldAlert = Assert.Single(await store.GetDueRiskAlertsAsync(now, 10, ct));
            Assert.True(await store.TryClaimRiskAlertAsync(oldAlert.Id, now, ct));
            Assert.True(await store.ResolveReportAsync(first.Id, 900, now, ct, first.Reason));
            Assert.False(await store.TryClaimRiskAlertAsync(oldAlert.Id, now.AddMinutes(3), ct));
            Assert.True(await store.ReportAsync(id, 101, "minor", now, ct, [900]));
            Assert.False(await store.ReportAsync(id, 101, "minor", now, ct, [900]));
            var reopened = Assert.Single(await store.ListReportsAsync(10, ct));
            Assert.Equal(first.Id, reopened.Id);
            Assert.Equal("minor", reopened.Reason);
            Assert.False(await store.ResolveReportAsync(first.Id, 900, now, ct, first.Reason));
            Assert.Equal("minor", Assert.Single(await store.ListReportsAsync(10, ct)).Reason);
            Assert.Equal("minor", Assert.Single(await store.GetDueRiskAlertsAsync(now.AddMinutes(3), 10, ct)).Reason);
            Assert.False(await store.ReportAsync(id, 101, "consent", now, ct, [900]));
            Assert.Empty(await store.GetDueDeliveriesAsync(now, 10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_risk_report_before_reveal_stops_review_and_delivery()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-early-report-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            Assert.False(await store.ReportAsync(id, 999, "minor", now, ct, [900]));
            Assert.True(await store.ReportAsync(id, 102, "consent", now, ct, [900]));
            Assert.False(await store.ReviewPhotoAsync(900, id, 101, true, now, ct));
            Assert.False(await store.ConfirmRevealAsync(101, id, now, ct));
            Assert.Empty(await store.GetDueDeliveriesAsync(now, 10, ct));
            Assert.Empty(await store.ListReviewQueueAsync(10, ct));
            Assert.Single(await store.GetDueRiskAlertsAsync(now, 10, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_notice_claim_rechecks_expiry_and_ban_at_transaction_time()
    {
        var directory = Directory.CreateTempSubdirectory("drift-notice-clock-");
        try
        {
            var connection = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            var now = DateTimeOffset.UtcNow;
            var store = new SqliteStore(connection, new FixedClock(now));
            var expired = new SqliteStore(connection, new FixedClock(now.AddHours(48)));
            var ct = CancellationToken.None;
            await store.InitializeAsync();
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var exchange = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            var pairs = await store.GetDuePairNoticesAsync(now, 10, ct);
            Assert.Equal(2, pairs.Count);
            Assert.False(await expired.TryClaimPairNoticeAsync(pairs[0].Id, now, ct));
            await store.SubmitPhotoAsync(exchange, 101, "safe-a", new string('A', 64), now, ct);
            Assert.True(await store.ReviewPhotoAsync(900, exchange, 101, false, now, ct));
            var reviews = await store.GetDueReviewNoticesAsync(now, 10, ct);
            Assert.Equal(2, reviews.Count);
            await store.SetBanWithAuditAsync(101, now.AddDays(1), "test", 900, now, ct);
            var banned = reviews.Single(n => n.RecipientUserId == 101);
            Assert.False(await store.TryClaimReviewNoticeAsync(banned.Id, now, ct));
            Assert.False(await store.TryClaimReviewNoticeAsync(reviews.Single(n => n.RecipientUserId == 102).Id, now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_notices_marked_failed_are_not_retried_and_are_visible_in_dashboard()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-notice-failed-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var exchange = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            var pair = (await store.GetDuePairNoticesAsync(now, 10, ct))[0];
            Assert.True(await store.TryClaimPairNoticeAsync(pair.Id, now, ct));
            await store.FailPairNoticeAsync(pair.Id, ct);
            Assert.DoesNotContain(await store.GetDuePairNoticesAsync(now.AddMinutes(3), 10, ct), n => n.Id == pair.Id);
            await store.SubmitPhotoAsync(exchange, 101, "safe-a", new string('A', 64), now, ct);
            Assert.True(await store.ReviewPhotoAsync(900, exchange, 101, false, now, ct));
            var review = (await store.GetDueReviewNoticesAsync(now, 10, ct))[0];
            Assert.True(await store.TryClaimReviewNoticeAsync(review.Id, now, ct));
            await store.FailReviewNoticeAsync(review.Id, ct);
            Assert.DoesNotContain(await store.GetDueReviewNoticesAsync(now.AddMinutes(3), 10, ct), n => n.Id == review.Id);
            // Rejection cancels the obsolete failed pairing notice.
            Assert.Equal(1, (await store.GetDashboardAsync(now, ct)).FailedBlindNotifications);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_exchange_risk_report_is_member_only_and_cancels_pending_delivery()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-report-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            var pairNotices = await store.GetDuePairNoticesAsync(now, 10, ct);
            Assert.Equal(2, pairNotices.Count);
            Assert.True(await store.TryClaimPairNoticeAsync(pairNotices[0].Id, now, ct));
            Assert.False(await store.TryClaimPairNoticeAsync(pairNotices[0].Id, now, ct));
            await store.RetryPairNoticeAsync(pairNotices[0].Id, now, ct);
            Assert.Single(await store.GetDuePairNoticesAsync(now.AddMinutes(4), 10, ct));
            Assert.Equal(2, (await store.GetDuePairNoticesAsync(now.AddMinutes(6), 10, ct)).Count);
            Assert.False(await store.ReportAsync(id, 999, "minor", now, ct));
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, id, now, ct);
            await store.ConfirmRevealAsync(102, id, now, ct);
            Assert.False(await store.ReportAsync(id, 999, "minor", now, ct));
            Assert.True(await store.ReportAsync(id, 101, "minor", now, ct, [900, 900, 901, 0]));
            Assert.False(await store.ReportAsync(id, 101, "minor", now, ct, [900, 901]));
            var alerts = await store.GetDueRiskAlertsAsync(now, 10, ct);
            Assert.Equal(2, alerts.Count);
            Assert.Equal(2, await store.GetOverdueSevereReportAlertsAsync(now, ct));
            Assert.All(alerts, alert => Assert.Equal("minor", alert.Reason));
            Assert.True(await store.TryClaimRiskAlertAsync(alerts[0].Id, now, ct));
            Assert.False(await store.TryClaimRiskAlertAsync(alerts[0].Id, now, ct));
            await store.RetryRiskAlertAsync(alerts[0].Id, now, ct);
            Assert.Single(await store.GetDueRiskAlertsAsync(now.AddMinutes(4), 10, ct));
            Assert.True(await store.TryClaimRiskAlertAsync(alerts[0].Id, now.AddMinutes(6), ct));
            await store.CompleteRiskAlertAsync(alerts[0].Id, ct);
            Assert.Single(await store.GetDueRiskAlertsAsync(now.AddMinutes(7), 10, ct));
            Assert.Empty(await store.GetDueDeliveriesAsync(now, 10, ct));
            var report = Assert.Single(await store.ListReportsAsync(10, ct));
            Assert.Equal("minor", report.Reason);
            Assert.True(await store.ResolveReportAsync(report.Id, 900, now, ct, report.Reason));
            Assert.False(await store.ResolveReportAsync(report.Id, 900, now, ct, report.Reason));
            Assert.Empty(await store.ListReportsAsync(10, ct));
            Assert.Empty(await store.GetDueRiskAlertsAsync(now.AddMinutes(7), 10, ct));
            Assert.True(await store.ReportAsync(id, 102, "minor", now.AddMinutes(8), ct, [900, 901]));
            var renewed = await store.GetDueRiskAlertsAsync(now.AddMinutes(8), 10, ct);
            Assert.Equal(2, renewed.Count);
            await store.CompleteRiskAlertAsync(alerts[0].Id, ct);
            Assert.Equal(2, (await store.GetDueRiskAlertsAsync(now.AddMinutes(8), 10, ct)).Count);
            Assert.False(await store.ReportAsync(id, 102, "minor", now.AddMinutes(8), ct, [900, 901]));
            Assert.Equal(2, (await store.GetDueRiskAlertsAsync(now.AddMinutes(8), 10, ct)).Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_exchange_never_queues_a_photo_until_both_approved_and_both_confirm_reveal()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow.AddMinutes(-1);
            await store.InviteAsync(900, 101, now, CancellationToken.None);
            await store.InviteAsync(900, 102, now.AddSeconds(1), CancellationToken.None);
            Assert.Null(await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now.AddSeconds(2), CancellationToken.None));
            var exchangeId = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now.AddSeconds(3), CancellationToken.None));
            Assert.Equal(exchangeId, await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now.AddSeconds(3), CancellationToken.None));
            Assert.Equal(1, await ScalarIntForTest(Path.Combine(directory, "blind.db"),
                "SELECT COUNT(*) FROM BlindExchangeAudit WHERE ActorUserId=102 AND Action='consent:blind-own-photo-consent-v2'"));
            Assert.Equal(exchangeId, (await store.GetCurrentAsync(101, now, CancellationToken.None))?.Id);
            Assert.Equal(exchangeId, (await store.GetCurrentAsync(102, now, CancellationToken.None))?.Id);

            await store.SubmitPhotoAsync(exchangeId, 101, "safe-a", new string('A', 64), now.AddSeconds(4), CancellationToken.None);
            await store.SubmitPhotoAsync(exchangeId, 102, "safe-b", new string('B', 64), now.AddSeconds(5), CancellationToken.None);
            Assert.Equal(2, (await store.ListReviewQueueAsync(10, CancellationToken.None)).Count);
            Assert.Empty(await store.ListReviewQueueAsync(10, CancellationToken.None, 101));
            Assert.Empty(await store.ListReviewQueueAsync(10, CancellationToken.None, 102));
            Assert.Equal(2, (await store.ListReviewQueueAsync(10, CancellationToken.None, 900)).Count);
            Assert.Null(await store.GetReviewPhotoFileIdAsync(exchangeId, 101, CancellationToken.None, 102));
            Assert.Equal("safe-a", await store.GetReviewPhotoFileIdAsync(exchangeId, 101, CancellationToken.None, 900));
            Assert.False(await store.ReviewPhotoAsync(-42, exchangeId, 101, true, now.AddSeconds(6), CancellationToken.None, 102));
            Assert.False(await store.ReviewPhotoAsync(101, exchangeId, 101, true, now.AddSeconds(6), CancellationToken.None));
            Assert.False(await store.ReviewPhotoAsync(102, exchangeId, 101, false, now.AddSeconds(6), CancellationToken.None));
            Assert.False(await store.ReviewPhotoAsync(0, exchangeId, 101, true, now.AddSeconds(6), CancellationToken.None));
            Assert.True(await store.ApproveTestPhotoAsync(900, exchangeId, 101, true, now.AddSeconds(6), CancellationToken.None));
            Assert.False(await store.ConfirmRevealAsync(101, exchangeId, now.AddSeconds(7), CancellationToken.None));
            Assert.Empty(await store.GetDueDeliveriesAsync(now.AddSeconds(7), 10, CancellationToken.None));

            Assert.True(await store.ApproveTestPhotoAsync(900, exchangeId, 102, true, now.AddSeconds(8), CancellationToken.None));
            var readyNotices = await store.GetDueReviewNoticesAsync(now.AddSeconds(9), 10, CancellationToken.None);
            Assert.Equal(2, readyNotices.Count);
            Assert.All(readyNotices, notice => Assert.True(notice.Ready));
            Assert.Equal("Ready", (await store.GetCurrentAsync(101, now.AddSeconds(9), CancellationToken.None))?.Status);
            Assert.True(await store.ConfirmRevealAsync(101, exchangeId, now.AddSeconds(10), CancellationToken.None));
            Assert.Null(await store.GetMutuallyAuthorizedPhotoAsync(exchangeId, 101, now.AddSeconds(11), [900], false, CancellationToken.None));
            Assert.Equal("Revealing", (await store.GetCurrentAsync(101, now.AddSeconds(11), CancellationToken.None))?.Status);
            Assert.Empty(await store.GetDueDeliveriesAsync(now.AddSeconds(11), 10, CancellationToken.None));

            Assert.True(await store.ConfirmRevealAsync(102, exchangeId, now.AddSeconds(12), CancellationToken.None));
            Assert.Equal(new Application.BlindExchange.BlindAuthorizedPhoto("safe-b", new string('B', 64)), await store.GetMutuallyAuthorizedPhotoAsync(exchangeId, 101, now.AddSeconds(12), [900], true, CancellationToken.None));
            Assert.Equal(new Application.BlindExchange.BlindAuthorizedPhoto("safe-a", new string('A', 64)), await store.GetMutuallyAuthorizedPhotoAsync(exchangeId, 102, now.AddSeconds(12), [900], true, CancellationToken.None));
            Assert.Null(await store.GetMutuallyAuthorizedPhotoAsync(exchangeId, 999, now.AddSeconds(12), [900], false, CancellationToken.None));
            Assert.Null(await store.GetMutuallyAuthorizedPhotoAsync(exchangeId, 101, now.AddSeconds(12), [101], false, CancellationToken.None));
            Assert.Null(await store.GetMutuallyAuthorizedPhotoAsync(exchangeId, 101, now.AddDays(3), [900], false, CancellationToken.None));
            var repeated = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
                store.ConfirmRevealAsync(102, exchangeId, now.AddSeconds(12), CancellationToken.None)));
            Assert.All(repeated, Assert.True);
            Assert.Equal(1, await ScalarIntForTest(Path.Combine(directory, "blind.db"),
                "SELECT COUNT(*) FROM BlindExchangeAudit WHERE ExchangeId='" + exchangeId.ToString("D") + "' AND Action='both_revealed'"));
            Assert.Empty(await store.GetDueReviewNoticesAsync(now.AddSeconds(13), 10, CancellationToken.None));
            Assert.False(await store.TryClaimReviewNoticeAsync(readyNotices[0].Id, now.AddSeconds(13), CancellationToken.None));
            Assert.False((await store.GetCurrentAsync(101, now, CancellationToken.None))!.PhotoDelivered);
            var deliveries = await store.GetDueDeliveriesAsync(now.AddSeconds(13), 10, CancellationToken.None);
            Assert.Equal(2, deliveries.Count);
            Assert.Contains(deliveries, item => item.RecipientUserId == 101);
            Assert.Contains(deliveries, item => item.RecipientUserId == 102);
            Assert.Equal("safe-b", (await store.GetMutuallyAuthorizedPhotoAsync(exchangeId, 101, now.AddSeconds(13), [900], false, CancellationToken.None))!.FileId);
            Assert.Equal("safe-a", (await store.GetMutuallyAuthorizedPhotoAsync(exchangeId, 102, now.AddSeconds(13), [900], false, CancellationToken.None))!.FileId);

            var delivery = deliveries[0];
            Assert.True(await store.TryClaimDeliveryAsync(delivery.Id, now.AddSeconds(14), CancellationToken.None));
            Assert.False((await store.GetCurrentAsync(101, now.AddSeconds(14), CancellationToken.None))!.CanWithdraw);
            Assert.False(await store.WithdrawAsync(101, exchangeId, now.AddSeconds(14), CancellationToken.None));
            Assert.False(await store.TryClaimDeliveryAsync(delivery.Id, now.AddSeconds(14), CancellationToken.None));
            var retry = delivery;
            var attemptAt = now.AddSeconds(15);
            await store.CompleteDeliveryAsync(retry.Id, attemptAt.AddSeconds(1), CancellationToken.None);
            Assert.True((await store.GetCurrentAsync(retry.RecipientUserId, now, CancellationToken.None))!.PhotoDelivered);
            var otherDelivery = Assert.Single(await store.GetDueDeliveriesAsync(attemptAt.AddMinutes(1), 10, CancellationToken.None));
            Assert.NotEqual(delivery.Id, otherDelivery.Id);
            Assert.True(await store.TryClaimDeliveryAsync(otherDelivery.Id, attemptAt.AddMinutes(1), CancellationToken.None));
            Assert.Equal(2, await ScalarIntForTest(Path.Combine(directory, "blind.db"), "SELECT COUNT(*) FROM BlindExchangePhotos WHERE ExchangeId='" + exchangeId.ToString("D") + "'"));
            await store.CompleteDeliveryAsync(otherDelivery.Id, attemptAt.AddMinutes(1).AddSeconds(1), CancellationToken.None);
            Assert.Empty(await store.GetDueDeliveriesAsync(attemptAt.AddMinutes(2), 10, CancellationToken.None));
            Assert.Equal(0, await ScalarIntForTest(Path.Combine(directory, "blind.db"), "SELECT COUNT(*) FROM BlindExchangePhotos WHERE ExchangeId='" + exchangeId.ToString("D") + "'"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blind_portal_notice_does_not_prevent_withdrawal_or_expiry(bool expire)
    {
        var directory = Directory.CreateTempSubdirectory("drift-portal-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "blind.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow.AddMinutes(-1);
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, id, now, ct);
            await store.ConfirmRevealAsync(102, id, now, ct);
            var initial = await store.GetDueDeliveriesAsync(now, 10, ct);
            Assert.True(await store.TryClaimDeliveryAsync(initial[0].Id, now, ct, portal: true));
            await store.RetryPortalNoticeAsync(initial[0].Id, now, false, ct);
            Assert.False(await store.TryClaimDeliveryAsync(initial[0].Id, now, ct, portal: true));
            var retryAt = now.AddMinutes(6);
            foreach (var notice in await store.GetDueDeliveriesAsync(retryAt, 10, ct))
            {
                Assert.True(await store.TryClaimDeliveryAsync(notice.Id, retryAt, ct, portal: true));
                await store.CompletePortalNoticeAsync(notice.Id, retryAt, ct);
            }
            Assert.NotNull(await store.GetMutuallyAuthorizedPhotoAsync(id, 101, now, [900], false, ct));
            if (expire) await store.CloseExpiredExchangesAsync(now.AddDays(3), ct);
            else Assert.True(await store.WithdrawAsync(101, id, now, ct));
            Assert.Null(await store.GetMutuallyAuthorizedPhotoAsync(id, 102, now, [900], false, ct));
            Assert.Equal(0, await ScalarIntForTest(Path.Combine(directory.FullName, "blind.db"), "SELECT COUNT(*) FROM BlindExchangePhotos"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_portal_notice_forbidden_and_abandoned_claim_are_not_photo_delivery_failures()
    {
        var directory = Directory.CreateTempSubdirectory("drift-portal-retry-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "blind.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, id, now, ct);
            await store.ConfirmRevealAsync(102, id, now, ct);
            var due = await store.GetDueDeliveriesAsync(now, 10, ct);
            Assert.True(await store.TryClaimDeliveryAsync(due[0].Id, now, ct, portal: true));
            await store.RetryPortalNoticeAsync(due[0].Id, now, true, ct);
            Assert.True(await store.TryClaimDeliveryAsync(due[1].Id, now, ct, portal: true));
            var recovered = await store.GetDueDeliveriesAsync(now.AddMinutes(3), 10, ct);
            Assert.Equal(due[1].Id, Assert.Single(recovered).Id);
            Assert.Equal(1, await store.GetFailedBlindPortalNoticesAsync(now.AddMinutes(3), ct));
            Assert.Equal(0, await store.GetUncertainBlindExchangesAsync(ct));
            Assert.NotNull(await store.GetMutuallyAuthorizedPhotoAsync(id, 101, now.AddMinutes(3), [900], false, ct));
            Assert.True(await store.WithdrawAsync(101, id, now.AddMinutes(3), ct));
            Assert.Equal(0, await store.GetFailedBlindPortalNoticesAsync(now.AddMinutes(3), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("expire")]
    [InlineData("report")]
    [InlineData("ban")]
    [InlineData("block")]
    public async Task Blind_inflight_delivery_is_preserved_as_uncertain_on_closure(string action)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-inflight-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "blind.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            await store.SubmitPhotoAsync(id, 101, "a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, id, now, ct);
            await store.ConfirmRevealAsync(102, id, now, ct);
            var deliveries = await store.GetDueDeliveriesAsync(now, 10, ct);
            Assert.True(await store.TryClaimDeliveryAsync(deliveries[0].Id, now, ct));
            if (action == "expire") await store.CloseExpiredExchangesAsync(now.AddHours(49), ct);
            else if (action == "report") Assert.True(await store.ReportAsync(id, 101, "consent", now, ct, [900]));
            else if (action == "ban") await store.SetBanWithAuditAsync(101, now.AddHours(1), "test", 900, now, ct);
            else if (action == "block") await store.AddBlockAsync(101, 102, now, ct);
            else Assert.True(await store.RevokeInviteAsync(900, 101, now, ct));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchanges WHERE Status='DeliveryUncertain'"));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangeAudit WHERE Action='delivery_uncertain'"));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangePhotos"));
            Assert.Empty(await store.GetDueDeliveriesAsync(now, 10, ct));
            Assert.False(await store.TryClaimDeliveryAsync(deliveries[1].Id, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Revocation_during_blind_review_upload_still_schedules_copy_cleanup()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-upload-revoke-");
        try
        {
            var store = CreateStore(Path.Combine(directory.FullName, "test.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var exchange = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            var attempt = Assert.IsType<long>(await store.BeginReviewUploadAsync(exchange, 101, 900, now, ct));
            Assert.True(await store.RevokeInviteAsync(900, 101, now, ct));

            await store.FinishReviewUploadAsync(attempt, 123, now, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SubmitPhotoAsync(exchange, 101, "file", new string('A', 64), now, ct));
            Assert.False(await store.ConfirmRevealAsync(102, exchange, now, ct));
            Assert.Null(await store.GetMutuallyAuthorizedPhotoAsync(exchange, 102, now, [900], false, ct));

            var copy = Assert.Single(await store.GetDueReviewCopiesAsync(now.AddMinutes(2), ct));
            Assert.Equal(900, copy.ChatId);
            Assert.Equal(123, copy.MessageId);
            Assert.True(await store.TryClaimReviewCopyAsync(copy.Id, now.AddMinutes(2), ct));
            await store.FinishReviewCopyAsync(copy.Id, true, now.AddMinutes(2), ct);
            Assert.Empty(await store.GetDueReviewCopiesAsync(now.AddMinutes(3), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_invite_revocation_cancels_reveal_and_rejects_reuse()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-revoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "blind.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            await store.SubmitPhotoAsync(id, 101, "a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, id, now, ct);
            await store.ConfirmRevealAsync(102, id, now, ct);
            var deliveries = await store.GetDueDeliveriesAsync(now, 10, ct);
            Assert.Equal(2, deliveries.Count);

            Assert.True(await store.RevokeInviteAsync(900, 101, now, ct));
            Assert.False(await store.RevokeInviteAsync(900, 101, now, ct));
            Assert.False(await store.HasUnacceptedInviteAsync(101, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct));
            Assert.False(await store.ConfirmRevealAsync(102, id, now, ct));
            Assert.Empty(await store.GetDueDeliveriesAsync(now, 10, ct));
            foreach (var delivery in deliveries) Assert.False(await store.TryClaimDeliveryAsync(delivery.Id, now, ct));
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangePhotos"));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM BlindExchangeAudit WHERE Action='invite_revoked:101'"));
            Assert.NotNull((await store.ListInvitesAsync(ct)).Single(x => x.UserId == 101).RevokedAtUtc);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Photo_band_backfill_paginates_past_invalid_fingerprints()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-backfill-pages-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var connection = $"Data Source={path};Pooling=False";
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync();
                await using var tx = db.BeginTransaction();
                await using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO PhotoBottleRecords VALUES($id,'file','hash',$fp,'Published','2020-01-01T00:00:00.0000000+00:00')";
                var id = cmd.Parameters.Add("$id", SqliteType.Text);
                var fp = cmd.Parameters.Add("$fp", SqliteType.Text);
                for (var i = 0; i < 451; i++)
                {
                    id.Value = i.ToString("D5");
                    fp.Value = i % 2 == 0 ? "[]" : "[\"0123456789abcdef\"]";
                    await cmd.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
            }
            await store.InitializeAsync();
            Assert.Equal(225, await ScalarIntForTest(path, "SELECT COUNT(DISTINCT BottleId) FROM PhotoFingerprintBands"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Concurrent_initializers_backfill_legacy_photo_bands_once()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-backfill-race-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var connection = $"Data Source={path};Pooling=False;Default Timeout=30";
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var hash = await Fingerprint(CreateTestImage());
            await store.AddPhotoBottleAsync(PhotoBottle(1), "file", hash.Sha256, hash.PerceptualHashes, CancellationToken.None);
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "DELETE FROM PhotoFingerprintBands";
                await cmd.ExecuteNonQueryAsync();
            }
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await start.Task;
                await new SqliteStore(connection).InitializeAsync();
            })).ToArray();
            start.SetResult();
            await Task.WhenAll(tasks);
            Assert.True(await ScalarIntForTest(path, "SELECT COUNT(*) FROM PhotoFingerprintBands") > 0);
            var duplicate = await store.AddPhotoBottleAsync(PhotoBottle(2), "other", hash.Sha256, hash.PerceptualHashes, CancellationToken.None);
            Assert.Equal(Application.Bottles.Contracts.PhotoBottleStatus.Duplicate, duplicate.Status);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Concurrent_initializers_apply_each_migration_once()
    {
        var directory = Directory.CreateTempSubdirectory("drift-migration-race-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var connection = $"Data Source={path};Pooling=False;Default Timeout=30";
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var initializers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await start.Task;
                await new SqliteStore(connection).InitializeAsync();
            })).ToArray();
            start.SetResult();
            await Task.WhenAll(initializers);
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM SchemaMigrations WHERE MigrationId='20270201_rate_limit_retention'"));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM sqlite_master WHERE name='IX_UserRateLimits_Window'"));
            Assert.True(await new SqliteStore(connection).IsDatabaseReadyAsync(CancellationToken.None));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Rate_limit_cleanup_retains_active_windows_and_rejects_long_windows()
    {
        var directory = Directory.CreateTempSubdirectory("drift-rate-retention-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            Assert.True(await store.TryAcquireAsync(1, "old", now.AddDays(-8), 1, TimeSpan.FromDays(1), ct));
            Assert.True(await store.TryAcquireAsync(2, "active", now.AddHours(-23), 1, TimeSpan.FromDays(1), ct));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.TryAcquireAsync(3, "too-long", now, 1, TimeSpan.FromDays(8), ct));
            await store.CloseExpiredAsync(now, ct);
            Assert.Equal(0, await ScalarIntForTest(path, "SELECT COUNT(*) FROM UserRateLimits WHERE UserId=1"));
            Assert.False(await store.TryAcquireAsync(2, "active", now, 1, TimeSpan.FromDays(1), ct));
            Assert.Equal(1, await ScalarIntForTest(path, "SELECT COUNT(*) FROM UserRateLimits WHERE UserId=2"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_expiry_sweep_uses_transaction_clock_instead_of_request_time()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-expiry-clock-");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var connection = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            var early = new SqliteStore(connection, new FixedClock(now.AddHours(48).AddTicks(-1)));
            var late = new SqliteStore(connection, new FixedClock(now.AddHours(48)));
            var store = new SqliteStore(connection);
            var ct = CancellationToken.None;
            await store.InitializeAsync();
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            await early.CloseExpiredExchangesAsync(now.AddHours(49), ct);
            Assert.NotNull(await early.GetCurrentAsync(101, now.AddHours(49), ct));
            await late.CloseExpiredExchangesAsync(now.AddHours(47), ct);
            Assert.Null(await late.GetCurrentAsync(101, now.AddHours(47), ct));
            Assert.Equal(1, await ScalarIntForTest(Path.Combine(directory.FullName, "test.db"),
                $"SELECT COUNT(*) FROM BlindExchangeAudit WHERE ExchangeId='{id:D}' AND Action='expired'"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_delivery_claim_rechecks_expiry_after_write_lock()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-claim-clock-");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var connection = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            await store.SubmitPhotoAsync(id, 101, "a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct);
            await store.ConfirmRevealAsync(101, id, now, ct);
            await store.ConfirmRevealAsync(102, id, now, ct);
            var pending = await store.GetDueDeliveriesAsync(now, 10, ct);
            Assert.Equal(2, pending.Count);
            var late = new SqliteStore(connection, new FixedClock(now.AddHours(49)));
            foreach (var delivery in pending) Assert.False(await late.TryClaimDeliveryAsync(delivery.Id, now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_exchange_skips_blocked_pairs_and_rechecks_before_reveal()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-block-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            foreach (var user in new long[] { 101, 102, 103 })
                await store.InviteAsync(900, user, now, ct);
            await store.AddBlockAsync(101, 102, now, ct);
            Assert.Null(await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct));
            Assert.Null(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now.AddSeconds(1), ct));
            var id = Assert.IsType<Guid>(await store.AcceptInviteAsync(103, "blind-own-photo-consent-v2", now.AddSeconds(2), ct));
            now = now.AddSeconds(3);
            Assert.Equal(101, (await store.GetCurrentAsync(103, now, ct))?.PartnerUserId);
            Assert.Null(await store.GetCurrentAsync(102, now, ct));
            Assert.True(await store.CanSubmitPhotoAsync(id, 101, now, ct));
            Assert.False(await store.CanSubmitPhotoAsync(id, 102, now, ct));
            await store.SubmitPhotoAsync(id, 101, "a", new string('A', 64), now, ct);
            Assert.False(await store.CanSubmitPhotoAsync(id, 101, now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitPhotoAsync(id, 103, "b", new string('A', 64), now, ct));
            await store.SubmitPhotoAsync(id, 103, "b", new string('B', 64), now, ct);
            await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct);
            await store.ApproveTestPhotoAsync(900, id, 103, true, now, ct);
            Assert.True(await store.ConfirmRevealAsync(101, id, now, ct));
            Assert.True(await store.ConfirmRevealAsync(103, id, now, ct));
            var pending = await store.GetDueDeliveriesAsync(now, 10, ct);
            Assert.Equal(2, pending.Count);
            await store.AddBlockAsync(103, 101, now, ct);
            Assert.False(await store.ConfirmRevealAsync(101, id, now, ct));
            Assert.False(await store.ConfirmRevealAsync(103, id, now, ct));
            Assert.Empty(await store.GetDueDeliveriesAsync(now, 10, ct));
            foreach (var delivery in pending)
                Assert.False(await store.TryClaimDeliveryAsync(delivery.Id, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_future_consent_cannot_pair_or_submit_after_clock_rollback()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-clock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            const string consent = "blind-own-photo-consent-v2";
            await store.InviteAsync(900, 10, now, ct);
            await store.InviteAsync(900, 20, now, ct);
            Assert.Null(await store.AcceptInviteAsync(10, consent, now.AddHours(1), ct));
            Assert.Null(await store.AcceptInviteAsync(20, consent, now, ct));
            var exchange = await store.AcceptInviteAsync(20, consent, now.AddHours(2), ct);
            Assert.NotNull(exchange);
            Assert.False(await store.CanSubmitPhotoAsync(exchange.Value, 20, now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SubmitPhotoAsync(exchange.Value, 20, "file", new string('A', 64), now, ct));
            Assert.True(await store.CanSubmitPhotoAsync(exchange.Value, 20, now.AddHours(2), ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_exchange_invite_cap_and_withdrawal_purge_pending_photo_ids()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-cap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            for (var userId = 1000; userId < 1050; userId++) await store.InviteAsync(900, userId, now, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.InviteAsync(900, 1050, now, CancellationToken.None));
            Assert.Equal(50, await store.CountInvitesAsync(CancellationToken.None));

            await store.AcceptInviteAsync(1000, "blind-own-photo-consent-v2", now, CancellationToken.None);
            var exchangeId = Assert.IsType<Guid>(await store.AcceptInviteAsync(1001, "blind-own-photo-consent-v2", now, CancellationToken.None));
            await store.SubmitPhotoAsync(exchangeId, 1000, "pending-file", new string('C', 64), now, CancellationToken.None);
            Assert.True(await store.WithdrawAsync(1000, exchangeId, now.AddSeconds(1), CancellationToken.None));
            Assert.Null(await store.GetReviewPhotoFileIdAsync(exchangeId, 1000, CancellationToken.None));
            Assert.Null(await store.GetCurrentAsync(1001, now.AddSeconds(2), CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Blind_invite_requires_current_version_and_cannot_precede_invitation()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-invite-clock-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = CreateStore(path);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.InviteAsync(900, 101, now.AddMinutes(1), ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.InviteAsync(900, -1, now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.InviteAsync(900, 900, now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AcceptInviteAsync(101, "old", now.AddMinutes(2), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct));
            var early = new SqliteStore($"Data Source={path};Pooling=False", new FixedClock(now));
            await Assert.ThrowsAsync<InvalidOperationException>(() => early.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now.AddMinutes(2), ct));
            var later = new SqliteStore($"Data Source={path};Pooling=False", new FixedClock(now.AddMinutes(2)));
            Assert.Null(await later.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct));
            Assert.False(await store.RevokeInviteAsync(900, 999, now, ct));
            Assert.True(await store.RevokeInviteAsync(900, 101, now.AddMinutes(3), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => later.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now.AddMinutes(4), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Concurrent_blind_invites_never_exceed_fifty_accounts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-invite-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = CreateStore(Path.Combine(directory, "blind.db"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            for (var userId = 2000; userId < 2049; userId++) await store.InviteAsync(900, userId, now, CancellationToken.None);

            var outcomes = await Task.WhenAll(Enumerable.Range(3000, 10).Select(async userId =>
            {
                try { await store.InviteAsync(900, userId, now, CancellationToken.None); return true; }
                catch (InvalidOperationException) { return false; }
            }));

            Assert.Single(outcomes.Where(accepted => accepted));
            Assert.Equal(50, await store.CountInvitesAsync(CancellationToken.None));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Blind_exchange_expiry_purges_unrevealed_photo_references()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-expiry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var databasePath = Path.Combine(directory, "blind.db");
            var store = CreateStore(databasePath);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow.AddHours(-50);
            await store.InviteAsync(900, 201, now, CancellationToken.None);
            await store.InviteAsync(900, 202, now.AddSeconds(1), CancellationToken.None);
            await store.AcceptInviteAsync(201, "blind-own-photo-consent-v2", now.AddSeconds(2), CancellationToken.None);
            var exchangeId = Assert.IsType<Guid>(await store.AcceptInviteAsync(202, "blind-own-photo-consent-v2", now.AddSeconds(3), CancellationToken.None));
            await store.SubmitPhotoAsync(exchangeId, 201, "expiring-file", new string('D', 64), now.AddSeconds(4), CancellationToken.None);

            Assert.Empty(await store.ListReviewQueueAsync(10, CancellationToken.None));
            Assert.Null(await store.GetReviewPhotoFileIdAsync(exchangeId, 201, CancellationToken.None));
            await store.CloseExpiredExchangesAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Null(await store.GetCurrentAsync(201, DateTimeOffset.UtcNow, CancellationToken.None));
            await using var db = new SqliteConnection(TestConnection(databasePath));
            await db.OpenAsync();
            await using var audit = db.CreateCommand();
            audit.CommandText = "SELECT COUNT(*) FROM BlindExchangeAudit WHERE ExchangeId=$id AND Action='expired'";
            audit.Parameters.AddWithValue("$id", exchangeId.ToString("D"));
            Assert.Equal(1L, (long)(await audit.ExecuteScalarAsync())!);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Blind_exchange_rejection_closes_pair_and_removes_both_photo_references()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-reject-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var databasePath = Path.Combine(directory, "blind.db");
            var store = CreateStore(databasePath);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 301, now, CancellationToken.None);
            await store.InviteAsync(900, 302, now.AddSeconds(1), CancellationToken.None);
            await store.AcceptInviteAsync(301, "blind-own-photo-consent-v2", now.AddSeconds(2), CancellationToken.None);
            var exchangeId = Assert.IsType<Guid>(await store.AcceptInviteAsync(302, "blind-own-photo-consent-v2", now.AddSeconds(3), CancellationToken.None));
            await store.SubmitPhotoAsync(exchangeId, 301, "review-a", new string('E', 64), now.AddSeconds(4), CancellationToken.None);
            await store.SubmitPhotoAsync(exchangeId, 302, "review-b", new string('F', 64), now.AddSeconds(5), CancellationToken.None);

            Assert.True(await store.ReviewPhotoAsync(900, exchangeId, 301, false, now.AddSeconds(6), CancellationToken.None));

            var notices = await store.GetDueReviewNoticesAsync(now.AddSeconds(7), 10, CancellationToken.None);
            Assert.Equal(2, notices.Count);
            Assert.All(notices, notice => Assert.False(notice.Ready));
            var noticeId = notices[0].Id;
            Assert.True(await store.TryClaimReviewNoticeAsync(noticeId, now.AddSeconds(7), CancellationToken.None));
            Assert.False(await store.TryClaimReviewNoticeAsync(noticeId, now.AddSeconds(7), CancellationToken.None));
            await store.RetryReviewNoticeAsync(noticeId, now.AddSeconds(7), CancellationToken.None);
            Assert.DoesNotContain(await store.GetDueReviewNoticesAsync(now.AddMinutes(4), 10, CancellationToken.None), n => n.Id == noticeId);
            var reopened = CreateStore(databasePath);
            Assert.Contains(await reopened.GetDueReviewNoticesAsync(now.AddMinutes(6), 10, CancellationToken.None), n => n.Id == noticeId);
            Assert.True(await reopened.TryClaimReviewNoticeAsync(noticeId, now.AddMinutes(6), CancellationToken.None));
            await reopened.CompleteReviewNoticeAsync(noticeId, now.AddMinutes(6), CancellationToken.None);
            Assert.DoesNotContain(await reopened.GetDueReviewNoticesAsync(now.AddMinutes(7), 10, CancellationToken.None), n => n.Id == noticeId);

            Assert.Empty(await store.ListReviewQueueAsync(10, CancellationToken.None));
            Assert.Null(await store.GetReviewPhotoFileIdAsync(exchangeId, 301, CancellationToken.None));
            Assert.Null(await store.GetReviewPhotoFileIdAsync(exchangeId, 302, CancellationToken.None));
            Assert.Null(await store.GetCurrentAsync(301, now.AddSeconds(7), CancellationToken.None));
            await using var db = new SqliteConnection(TestConnection(databasePath));
            await db.OpenAsync();
            await using var audit = db.CreateCommand();
            audit.CommandText = "SELECT COUNT(*) FROM BlindExchangeAudit WHERE ExchangeId=$id AND ActorUserId=900 AND Action='photo_rejected'";
            audit.Parameters.AddWithValue("$id", exchangeId.ToString("D"));
            Assert.Equal(1L, (long)(await audit.ExecuteScalarAsync())!);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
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
