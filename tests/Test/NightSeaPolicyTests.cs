using Application.NightSea;
using Application.Common;
using Application.Bottles;
using Application.Bottles.Contracts;
using Application.Users;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Domain.Bottles;

namespace Test;

public sealed class NightSeaPolicyTests
{
    [Fact]
    public async Task Corrupt_state_does_not_start_night_draft_or_consume_reward()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-state-owner-");
        try
        {
            var now = DateTimeOffset.Parse("2026-06-30T15:00:00Z");
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection, new MutableClock { UtcNow = now });
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.ConfirmAgeForTestAsync(42, now, ct);
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES(42,'{\"userId\":999}')";
            await cmd.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryStartNightComposeAsync(42, Guid.NewGuid(), now, ct));
            var cycle = NightSeaPolicy.CycleDate(now);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryGrantParticipationRewardAsync(42, cycle, now, ct));
            cmd.CommandText = "SELECT COUNT(*) FROM NightSeaRewards WHERE UserId=42";
            Assert.Equal(0L, await cmd.ExecuteScalarAsync(ct));
            cmd.CommandText = "UPDATE UserStates SET Json='{\"userId\":42}' WHERE UserId=42";
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.True(await store.TryGrantParticipationRewardAsync(42, cycle, now, ct));
            Assert.False(await store.TryGrantParticipationRewardAsync(42, cycle, now, ct));
            Assert.Equal(1, (await store.GetAsync(42, ct)).PickupQuota);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Existing_night_draft_cannot_be_edited_after_consent_revocation_or_ban(bool revoke)
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-draft-revoke-");
        try
        {
            var now = DateTimeOffset.Parse("2026-06-30T15:00:00Z");
            var clock = new MutableClock { UtcNow = now };
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString(), clock);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.ConfirmAgeForTestAsync(42, now.AddMinutes(-1), ct);
            var draft = Guid.NewGuid();
            Assert.True((await store.TryStartNightComposeAsync(42, draft, now, ct)).Started);
            await store.AppendComposeDraftAsync(42, draft, "first", 500, null, ct);
            if (revoke) await store.RevokeAdultAsync(42, now, ct);
            else await store.BanAsync(42, now.AddDays(1), "test", ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendComposeDraftAsync(42, draft, "more", 500, null, ct));
            Assert.Equal("first", (await store.GetAsync(42, ct)).Draft);
            Assert.True(await store.CancelComposeAsync(42, draft, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Cancelled_claim_cannot_send_after_resubscription()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-claim-");
        try
        {
            var open = DateTimeOffset.Parse("2026-06-30T15:00:00Z");
            var clock = new MutableClock { UtcNow = open };
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString(), clock);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var night = new NightSeaService(store, clock);
            await store.ConfirmAgeForTestAsync(42, open.AddMinutes(-1), ct);
            await store.SetReminderSubscriptionAsync(42, true, open, ct);
            await night.TryEnqueueOpenRemindersAsync(ct);
            var notice = Assert.Single(await store.GetDueNotificationsAsync(open, 10, ct));
            Assert.True(await store.TryClaimNotificationAsync(notice.Id, open, ct));
            Assert.True(await night.CanSendClaimedReminderAsync(notice.Id, 42, notice.BucketStartUtc, ct));
            Assert.False(await night.CanSendClaimedReminderAsync(notice.Id, 43, notice.BucketStartUtc, ct));
            await store.SetReminderSubscriptionAsync(42, false, open, ct);
            await store.SetReminderSubscriptionAsync(42, true, open, ct);
            Assert.False(await night.CanSendClaimedReminderAsync(notice.Id, 42, notice.BucketStartUtc, ct));
            clock.UtcNow = open.AddHours(4);
            Assert.False(await night.CanSendClaimedReminderAsync(notice.Id, 42, notice.BucketStartUtc, ct));
        }
        finally { directory.Delete(recursive: true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publishing_a_preopened_night_draft_grants_the_current_cycle_reward(bool photo)
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-publish-boundary-");
        try
        {
            var opening = DateTimeOffset.Parse("2026-06-30T15:00:00Z");
            var clock = new MutableClock { UtcNow = opening.AddSeconds(-1) };
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString(), clock);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.ConfirmAgeForTestAsync(42, clock.UtcNow, ct);
            var draft = Guid.NewGuid();
            Assert.True((await store.TryStartNightComposeAsync(42, draft, clock.UtcNow, ct)).Started);
            Assert.Equal(0, (await store.GetAsync(42, ct)).PickupQuota);
            var state = await store.GetAsync(42, ct);
            state.Draft = "night";
            await store.SaveAsync(state, ct);
            clock.UtcNow = opening;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "boundary", AuthorUserId = 42,
                Content = "night", CreatedAt = opening, IsNightSea = true };
            if (photo)
            {
                var result = await store.AddPhotoBottleAsync(bottle, "file", new string('A', 64),
                    [new string('A', 22)], ct, draft, expectedDraftText: "night");
                Assert.Equal(PhotoBottleStatus.Published, result.Status);
            }
            else await store.PublishBottleAsync(bottle, opening, TimeSpan.Zero, ct, draft);
            Assert.Equal(2, (await store.GetAsync(42, ct)).PickupQuota);
            Assert.False(await store.TryGrantParticipationRewardAsync(42, NightSeaPolicy.CycleDate(opening), opening, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Night_reward_is_shared_across_entry_points_midnight_and_store_restart()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-restart-race-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var beforeMidnight = DateTimeOffset.Parse("2026-06-30T15:59:59Z");
            var afterMidnight = beforeMidnight.AddSeconds(2);
            var ct = CancellationToken.None;
            var first = new SqliteStore(connection);
            await first.InitializeAsync(ct);
            await first.ConfirmAgeForTestAsync(42, beforeMidnight, ct);

            var compose = Task.Run(() => first.TryStartNightComposeAsync(42, Guid.NewGuid(), beforeMidnight, ct));
            var pickup = Task.Run(() => first.TryPickupAsync(42, beforeMidnight, beforeMidnight.AddDays(-30), 10, true, ct));
            await Task.WhenAll(compose, pickup);
            Assert.True((await compose).Started);
            Assert.Equal(1, ((await compose).RewardGranted ? 1 : 0) + ((await pickup).RewardGranted ? 1 : 0));
            Assert.Equal(1, (await first.GetAsync(42, ct)).PickupQuota);

            var restarted = new SqliteStore(connection);
            await restarted.InitializeAsync(ct);
            Assert.False(await restarted.TryGrantParticipationRewardAsync(42, NightSeaPolicy.CycleDate(afterMidnight), afterMidnight, ct));
            var sameNight = await restarted.TryPickupAsync(42, afterMidnight, afterMidnight.AddDays(-30), 10, true, ct);
            Assert.False(sameNight.RewardGranted);
            Assert.Equal(1, (await restarted.GetAsync(42, ct)).PickupQuota);

            var nextOpening = beforeMidnight.AddDays(1);
            Assert.True(await restarted.TryGrantParticipationRewardAsync(42, NightSeaPolicy.CycleDate(nextOpening), nextOpening, ct));
            Assert.Equal(2, (await restarted.GetAsync(42, ct)).PickupQuota);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Resubscribing_restores_unsent_current_reminder_but_never_resends_sent_notice()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-resubscribe-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var open = DateTimeOffset.Parse("2026-06-30T15:00:00Z");
            await store.ConfirmAgeForTestAsync(42, open.AddMinutes(-1), ct);
            await store.SetReminderSubscriptionAsync(42, true, open, ct);
            var cycle = NightSeaPolicy.CycleDate(open);
            await store.EnqueueOpenRemindersAsync(cycle, open, ct);
            var notice = Assert.Single(await store.GetDueNotificationsAsync(open, 10, ct));
            await store.SetReminderSubscriptionAsync(42, false, open.AddSeconds(1), ct);
            Assert.Empty(await store.GetDueNotificationsAsync(open.AddSeconds(2), 10, ct));
            await store.SetReminderSubscriptionAsync(42, true, open.AddSeconds(2), ct);
            Assert.Equal(notice.Id, Assert.Single(await store.GetDueNotificationsAsync(open.AddSeconds(2), 10, ct)).Id);
            Assert.True(await store.TryClaimNotificationAsync(notice.Id, open.AddSeconds(2), ct));
            await store.CompleteNotificationAsync(notice.Id, open.AddSeconds(3), ct);
            await store.SetReminderSubscriptionAsync(42, false, open.AddSeconds(4), ct);
            await store.SetReminderSubscriptionAsync(42, true, open.AddSeconds(5), ct);
            await store.EnqueueOpenRemindersAsync(cycle, open.AddSeconds(5), ct);
            Assert.Empty(await store.GetDueNotificationsAsync(open.AddSeconds(5), 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Pickup_rechecks_window_using_transaction_clock_before_reward_or_selection()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-tx-boundary-");
        try
        {
            var opening = DateTimeOffset.Parse("2026-06-30T15:00:00Z");
            var clock = new MutableClock { UtcNow = opening.AddMinutes(-1) };
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString(), clock);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.ConfirmAgeForTestAsync(10, opening.AddMinutes(-1), ct);
            await store.ConfirmAgeForTestAsync(20, opening.AddMinutes(-1), ct);
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "boundary-night", AuthorUserId = 10,
                Content = "night", CreatedAt = opening.AddMinutes(-1), IsNightSea = true }, ct);

            clock.UtcNow = opening.AddHours(4);
            var stale = await store.TryPickupAsync(20, opening.AddHours(3), opening.AddDays(-30), 10, true, ct);
            Assert.Equal(AtomicPickupFailure.NightAccessDenied, stale.Failure);
            Assert.Equal(0, (await store.GetAsync(20, ct)).PickupQuota);
            Assert.False(await store.TryGrantParticipationRewardAsync(20, NightSeaPolicy.CycleDate(opening), opening, ct));

            clock.UtcNow = opening;
            var open = await store.TryPickupAsync(20, opening.AddSeconds(-1), opening.AddDays(-30), 10, true, ct);
            Assert.Equal(AtomicPickupFailure.None, open.Failure);
            Assert.True(open.RewardGranted);
            Assert.Equal(0, (await store.GetAsync(20, ct)).PickupQuota);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Concurrent_night_composition_rewards_only_the_successful_editor()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-compose-race-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new MutableClock { UtcNow = DateTimeOffset.Parse("2026-06-30T16:00:00Z") };
            await store.ConfirmAgeForTestAsync(42, clock.UtcNow, ct);
            var results = await Task.WhenAll(Enumerable.Range(0, 12)
                .Select(_ => store.TryStartNightComposeAsync(42, Guid.NewGuid(), clock.UtcNow, ct)));
            Assert.Single(results.Where(result => result.Started));
            Assert.Single(results.Where(result => result.RewardGranted));
            var state = await store.GetAsync(42, ct);
            Assert.True(state.IsNightSeaDraft);
            Assert.Equal(1, state.PickupQuota);

            await store.ConfirmAgeForTestAsync(43, clock.UtcNow, ct);
            await store.SaveAsync(new UserState { UserId = 43, IsReplying = true }, ct);
            var rejected = await store.TryStartNightComposeAsync(43, Guid.NewGuid(), clock.UtcNow, ct);
            Assert.False(rejected.Started);
            Assert.False(rejected.RewardGranted);
            Assert.True(await store.TryGrantParticipationRewardAsync(43, NightSeaPolicy.CycleDate(clock.UtcNow), clock.UtcNow, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Own_night_bottle_detail_requires_current_consent_even_from_old_buttons()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-detail-").FullName;
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new MutableClock { UtcNow = DateTimeOffset.UtcNow };
            await store.ConfirmAgeForTestAsync(10, clock.UtcNow, ct);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "night-detail", AuthorUserId = 10,
                Content = "night content", CreatedAt = clock.UtcNow, IsNightSea = true };
            var normal = new Bottle { Id = Guid.NewGuid(), BottleNo = "normal-detail", AuthorUserId = 10,
                Content = "normal content", CreatedAt = clock.UtcNow };
            await store.AddAsync(bottle, ct);
            await store.AddAsync(normal, ct);
            var service = new BottleService(clock, store, store, store, store, store, nightSea: new NightSeaService(store, clock));
            Assert.Equal("night content", (await service.GetMyBottleDetailAsync(10, bottle.Id, ct)).content);
            Assert.Equal(2, (await service.ListMyBottlesAsync(10, 1, 5, ct)).Count);
            await store.RevokeAdultAsync(10, clock.UtcNow, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetMyBottleDetailAsync(10, bottle.Id, ct));
            Assert.Equal(normal.Id, Assert.Single(await service.ListMyBottlesAsync(10, 1, 1, ct)).id);
            Assert.Empty(await service.ListMyBottlesAsync(10, 2, 1, ct));
            Assert.Equal("normal content", (await service.GetMyBottleDetailAsync(10, normal.Id, ct)).content);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetMyBottleDetailAsync(20, normal.Id, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Closed_sea_composition_does_not_claim_the_next_opening_reward()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-compose-boundary-").FullName;
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var opening = DateTimeOffset.Parse("2026-06-30T15:00:00Z");
            var clock = new MutableClock { UtcNow = opening.AddSeconds(-1) };
            await store.ConfirmAgeForTestAsync(42, clock.UtcNow, ct);
            await store.SaveAsync(new UserState { UserId = 42, PickupQuota = 0 }, ct);
            var night = new NightSeaService(store, clock);
            var bottles = new BottleService(clock, store, store, store, store, store, nightSea: night);
            Assert.False(await bottles.StartComposeAsync(42, ct, nightSea: true));
            Assert.Equal(0, (await store.GetAsync(42, ct)).PickupQuota);
            clock.UtcNow = opening;
            Assert.True(await night.BeginParticipationAsync(42, ct));
            Assert.False(await night.BeginParticipationAsync(42, ct));
            Assert.Equal(1, (await store.GetAsync(42, ct)).PickupQuota);
            Assert.True((await store.GetAsync(42, ct)).IsNightSeaDraft);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class MutableClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }

    [Fact]
    public async Task Revoked_author_consent_hides_night_bottles_from_pickup_and_replay()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-author-").FullName;
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = new DateTimeOffset(2026, 6, 30, 15, 30, 0, TimeSpan.Zero);
            await store.ConfirmAgeForTestAsync(10, now, ct);
            await store.ConfirmAgeForTestAsync(20, now, ct);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "night-consent", AuthorUserId = 10, Content = "夜海", CreatedAt = now, IsNightSea = true };
            await store.AddAsync(bottle, ct);
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 3 }, ct);
            Assert.Equal(AtomicPickupFailure.None, (await store.TryPickupAsync(20, now, now.AddDays(-30), 10, true, ct, 123)).Failure);
            Assert.True(await store.CanDeliverPickupAsync(20, bottle.Id, true, now, now.AddDays(-30), ct));
            await store.RevokeAdultAsync(10, now, ct);
            Assert.False(await store.CanDeliverPickupAsync(20, bottle.Id, true, now, now.AddDays(-30), ct));
            Assert.Empty(await store.ListEligibleForPickupAsync(now, now.AddDays(-30), true, ct));
            Assert.Equal(AtomicPickupFailure.ReplayUnavailable, (await store.TryPickupAsync(20, now, now.AddDays(-30), 10, true, ct, 123)).Failure);
            Assert.False(await store.AddLikeAsync(20, bottle.Id, ct));
            await store.ConfirmAgeForTestAsync(10, now, ct);
            Assert.False(await store.CanDeliverPickupAsync(20, bottle.Id, true, now.AddHours(4), now.AddDays(-30), ct));
            Assert.False(await store.CanDeliverPickupAsync(20, bottle.Id, false, now, now.AddDays(-30), ct));
            Assert.Single(await store.ListEligibleForPickupAsync(now, now.AddDays(-30), true, ct));
            Assert.Equal(AtomicPickupFailure.None, (await store.TryPickupAsync(20, now, now.AddDays(-30), 10, true, ct, 123)).Failure);
            Assert.True(await store.AddLikeAsync(20, bottle.Id, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Revoked_consent_blocks_night_reply_and_queued_delivery()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-reply-").FullName;
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.ConfirmAgeForTestAsync(10, now, ct);
            await store.ConfirmAgeForTestAsync(20, now, ct);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "night-reply", AuthorUserId = 10, Content = "夜海", CreatedAt = now, IsNightSea = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var service = new Application.Conversations.ConversationService(new SystemClock(), store, store, store, store, store, store, store, store);
            await service.StartFromBottleAsync(20, bottle.Id, ct);
            await service.AppendDraftAsync(20, "first", ct);
            await service.CommitSendAsync(20, ct);
            var delivery = Assert.Single(await store.GetDueConversationDeliveriesAsync(now.AddMinutes(1), 10, ct));
            await service.StartFromBottleAsync(20, bottle.Id, ct);
            await service.AppendDraftAsync(20, "second", ct);
            await store.RevokeAdultAsync(10, now, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.AppendDraftAsync(20, "after revoke", ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CommitSendAsync(20, ct));
            Assert.False(await store.TryClaimConversationDeliveryAsync(delivery.Id, now.AddMinutes(1), ct));
            await service.CancelAsync(20, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartFromBottleAsync(20, bottle.Id, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartFromThreadAsync(20, delivery.ThreadId, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Age_challenge_is_single_use_user_bound_and_revoked_with_subscription()
    {
        var directory = Directory.CreateTempSubdirectory("drift-age-revoke-").FullName;
        try
        {
            var store = new SqliteStore($"Data Source={Path.Combine(directory, "test.db")};Pooling=False");
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = new DateTimeOffset(2026, 6, 30, 15, 30, 0, TimeSpan.Zero);
            var token = await store.CreateAgeChallengeAsync(10, now, ct);
            Assert.False(await store.ConfirmAgeChallengeAsync(11, token, now, ct));
            Assert.True(await store.ConfirmAgeChallengeAsync(10, token, now, ct));
            Assert.False(await store.ConfirmAgeChallengeAsync(10, token, now, ct));
            await store.SetReminderSubscriptionAsync(10, true, now, ct);
            var date = NightSeaPolicy.CycleDate(now);
            await store.EnqueueOpenRemindersAsync(date, now, ct);
            var notice = Assert.Single(await store.GetDueNotificationsAsync(now, 10, ct));
            Assert.True(await store.TryClaimNotificationAsync(notice.Id, now, ct));
            var stale = await store.CreateAgeChallengeAsync(10, now, ct);
            await store.RevokeAdultAsync(10, now, ct);
            Assert.False(await store.TryClaimNotificationAsync(notice.Id, now.AddMinutes(11), ct));
            await store.EnqueueOpenRemindersAsync(date, now, ct);
            Assert.Empty(await store.GetDueNotificationsAsync(now.AddMinutes(11), 10, ct));
            Assert.False(await store.HasAdultConsentAsync(10, now, ct));
            Assert.False(await store.IsReminderActiveAsync(10, now, ct));
            Assert.False(await store.ConfirmAgeChallengeAsync(10, stale, now, ct));
            Assert.False(await store.TryGrantParticipationRewardAsync(10, date, now, ct));
            Assert.Equal(AtomicPickupFailure.NightAccessDenied, (await store.TryPickupAsync(10, now, now.AddDays(-30), 10, true, ct)).Failure);
            var expired = await store.CreateAgeChallengeAsync(10, now, ct);
            Assert.False(await store.ConfirmAgeChallengeAsync(10, expired, now.AddMinutes(10), ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Age_challenge_lifetime_uses_transaction_clock()
    {
        var directory = Directory.CreateTempSubdirectory("drift-age-clock-").FullName;
        try
        {
            var now = DateTimeOffset.Parse("2026-06-30T15:30:00Z");
            var clock = new MutableClock { UtcNow = now.AddMinutes(20) };
            var store = new SqliteStore($"Data Source={Path.Combine(directory, "test.db")};Pooling=False", clock);
            await store.InitializeAsync();
            var token = await store.CreateAgeChallengeAsync(10, now, CancellationToken.None);
            clock.UtcNow = now.AddMinutes(30).AddTicks(-1);
            Assert.True(await store.ConfirmAgeChallengeAsync(10, token, now, CancellationToken.None));
            token = await store.CreateAgeChallengeAsync(10, now, CancellationToken.None);
            clock.UtcNow = clock.UtcNow.AddMinutes(10);
            Assert.False(await store.ConfirmAgeChallengeAsync(10, token, now, CancellationToken.None));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Reminder_commands_are_idempotent_even_after_an_opposite_command()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-subscription-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var now = new DateTimeOffset(2026, 6, 30, 15, 0, 0, TimeSpan.Zero);
            var ct = CancellationToken.None;
        await store.ConfirmAgeForTestAsync(42, now, ct);
            Assert.True(await store.SetReminderSubscriptionAsync(42, true, now, ct, 100));
            Assert.True(await store.SetReminderSubscriptionAsync(42, true, now, ct, 100));
            await store.EnqueueOpenRemindersAsync(NightSeaPolicy.CycleDate(now), now, ct);
            Assert.False(await store.SetReminderSubscriptionAsync(42, false, now, ct, 101));
            Assert.False(await store.SetReminderSubscriptionAsync(42, true, now, ct, 100));
            Assert.False(await store.IsReminderActiveAsync(42, now, ct));
            Assert.True(await store.SetReminderSubscriptionAsync(42, true, now, ct, 102));
            Assert.True(await store.IsReminderActiveAsync(42, now, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Night_reminders_require_current_open_cycle_and_active_account()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-reminder-gate-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var open = new DateTimeOffset(2026, 6, 30, 15, 0, 0, TimeSpan.Zero);
            var cycle = NightSeaPolicy.CycleDate(open);
        await store.ConfirmAgeForTestAsync(42, open.AddMinutes(-1), ct);
            await store.ToggleReminderSubscriptionAsync(42, open, ct);
            await store.EnqueueOpenRemindersAsync(cycle.AddDays(-1), open, ct);
            await store.EnqueueOpenRemindersAsync(cycle, open.AddHours(4), ct);
            Assert.Empty(await store.GetDueNotificationsAsync(open.AddHours(4), 10, ct));
            await store.BanAsync(42, open.AddHours(1), "test", ct);
            await store.EnqueueOpenRemindersAsync(cycle, open, ct);
            Assert.Empty(await store.GetDueNotificationsAsync(open, 10, ct));
            Assert.False(await store.IsReminderActiveAsync(42, open, ct));
            await store.UnbanAsync(42, ct);
            await store.EnqueueOpenRemindersAsync(cycle, open, ct);
            Assert.Single(await store.GetDueNotificationsAsync(open, 10, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Legacy_story_cancel_does_not_clear_a_new_story_draft()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            await store.SaveAsync(new UserState { UserId = 42, IsContinuingStory = true, StoryBottleId = Guid.NewGuid() }, ct);
            Assert.True(await store.CancelDraftAsync(42, Guid.Empty, ct));
            var next = Guid.NewGuid();
            await store.SaveAsync(new UserState { UserId = 42, IsContinuingStory = true, StoryDraftId = next, StoryDraft = "new" }, ct);
            Assert.False(await store.CancelDraftAsync(42, Guid.Empty, ct));
            Assert.Equal("new", (await store.GetAsync(42, ct)).StoryDraft);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Cancel_feedback_cannot_clear_a_new_session_or_quota()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-feedback-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = new DateTimeOffset(2026, 6, 30, 15, 0, 0, TimeSpan.Zero);
            Assert.True(await store.TryStartFeedbackAsync(42, ct));
            var old = (await store.GetAsync(42, ct)).FeedbackDraftId!.Value;
            Assert.True(await store.CancelFeedbackAsync(42, old, ct));
            Assert.True(await store.TryStartFeedbackAsync(42, ct));
            var current = (await store.GetAsync(42, ct)).FeedbackDraftId!.Value;
        await store.ConfirmAgeForTestAsync(42, now, ct);
            Assert.True(await store.TryGrantParticipationRewardAsync(42, NightSeaPolicy.CycleDate(now), now, ct));
            Assert.False(await store.CancelFeedbackAsync(42, old, ct));
            Assert.True(await store.CancelFeedbackAsync(42, current, ct));
            var state = await store.GetAsync(42, ct);
            Assert.False(state.IsProvidingFeedback);
            Assert.Equal(1, state.PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Cancel_compose_rejects_stale_draft_and_preserves_current_quota()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = new DateTimeOffset(2026, 6, 30, 15, 0, 0, TimeSpan.Zero);
            var bottles = new BottleService(new FixedClock(now), store, store, store, store, store);
            await bottles.StartComposeAsync(42, ct);
            var old = (await store.GetAsync(42, ct)).ComposeDraftId!.Value;
            Assert.True(await store.CancelComposeAsync(42, old, ct));
            await bottles.StartComposeAsync(42, ct);
            await bottles.AppendDraftAsync(42, "new draft", ct);
            var current = (await store.GetAsync(42, ct)).ComposeDraftId!.Value;
            Assert.False(await store.CancelComposeAsync(42, old, ct));
        await store.ConfirmAgeForTestAsync(42, now, ct);
            Assert.True(await store.TryGrantParticipationRewardAsync(42, NightSeaPolicy.CycleDate(now), now, ct));
            var quota = (await store.GetAsync(42, ct)).PickupQuota;
            Assert.True(await store.CancelComposeAsync(42, current, ct));
            var state = await store.GetAsync(42, ct);
            Assert.False(state.IsComposing);
            Assert.Equal(quota, state.PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Photo_submission_rejects_changed_draft_without_losing_text()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-photo-snapshot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottles = new BottleService(new FixedClock(now), store, store, store, store, store);
            await bottles.StartComposeAsync(42, ct);
            await bottles.AppendDraftAsync(42, "first", ct);
            var snapshot = (await bottles.ValidatePhotoSubmissionAsync(42, "caption", ct))!;
            await bottles.AppendDraftAsync(42, "second", ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => bottles.PublishPhotoAsync(42, "caption", "file",
                new string('A', 64), [new string('A', 22)], ct, snapshot.DraftId, 123, snapshot.Text));
            var state = await store.GetAsync(42, ct);
            Assert.True(state.IsComposing);
            Assert.Contains("second", state.Draft);
            var stale = new Bottle { Id = Guid.NewGuid(), BottleNo = "stale", AuthorUserId = 42, Content = "first\ncaption", CreatedAt = now };
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddPhotoBottleAsync(stale, "file",
                new string('A', 64), [new string('A', 22)], ct, snapshot.DraftId, 123, snapshot.Text));
            Assert.False(await store.HasPhotoMessageAsync(42, 123, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Photo_message_replay_does_not_publish_again_or_clear_new_draft()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-photo-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottles = new BottleService(new FixedClock(now), store, store, store, store, store);
            await bottles.StartComposeAsync(42, ct);
            var draft = (await store.GetAsync(42, ct)).ComposeDraftId!.Value;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "photo-replay", AuthorUserId = 42, Content = "first", CreatedAt = now };
            var first = await store.AddPhotoBottleAsync(bottle, "file", new string('A', 64), [new string('A', 22)], ct, draft, 123);
            var state = await store.GetAsync(42, ct);
            state.IsComposing = true;
            state.ComposeDraftId = Guid.NewGuid();
            state.Draft = "new";
            await store.SaveAsync(state, ct);
            var replay = await store.AddPhotoBottleAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "unused", AuthorUserId = 42, Content = "other", CreatedAt = now },
                "file", new string('A', 64), [new string('A', 22)], ct, draft, 123);
            Assert.Equal(first.BottleId, replay.BottleId);
            Assert.True(await bottles.HasPhotoMessageAsync(42, 123, ct));
            Assert.Equal("new", (await store.GetAsync(42, ct)).Draft);
            Assert.Equal(1, (await store.GetAsync(42, ct)).PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Published_draft_retry_returns_original_bottle_without_touching_new_draft()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-publish-retry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var bottles = new BottleService(new FixedClock(DateTimeOffset.UtcNow), store, store, store, store, store);
            await bottles.StartComposeAsync(42, ct);
            var draft = (await store.GetAsync(42, ct)).ComposeDraftId!.Value;
            await bottles.AppendDraftAsync(42, "first", ct);
            var first = await bottles.PublishAsync(42, ct, draft);
            await bottles.StartComposeAsync(42, ct);
            await bottles.AppendDraftAsync(42, "second", ct);
            var retry = await bottles.PublishAsync(42, ct, draft);
            Assert.Equal(first.bottleId, retry.bottleId);
            Assert.Equal(first.pickupQuota, retry.pickupQuota);
            var state = await store.GetAsync(42, ct);
            Assert.True(state.IsComposing);
            Assert.Equal("second", state.Draft);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Photo_commit_rejects_draft_changed_after_validation()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-photo-draft-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var bottles = new BottleService(new FixedClock(now), store, store, store, store, store);
            await bottles.StartComposeAsync(42, CancellationToken.None);
            var draft = (await bottles.ValidatePhotoSubmissionAsync(42, "caption", CancellationToken.None))!.DraftId;
            var state = await store.GetAsync(42, CancellationToken.None);
            state.ComposeDraftId = Guid.NewGuid();
            await store.SaveAsync(state, CancellationToken.None);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "photo-draft-test", AuthorUserId = 42, Content = "caption", CreatedAt = now };
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddPhotoBottleAsync(bottle, "file", new string('A', 64), [new string('A', 22)], CancellationToken.None, draft));
            Assert.Null(await ((IBottleRepository)store).GetByIdAsync(bottle.Id, CancellationToken.None));
            Assert.True((await store.GetAsync(42, CancellationToken.None)).IsComposing);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Old_compose_button_cannot_publish_a_new_draft()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-compose-id-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var bottles = new BottleService(new FixedClock(DateTimeOffset.UtcNow), store, store, store, store, store);
            await bottles.StartComposeAsync(42, CancellationToken.None);
            var oldId = (await store.GetAsync(42, CancellationToken.None)).ComposeDraftId!.Value;
            var state = await store.GetAsync(42, CancellationToken.None);
            state.IsComposing = false;
            state.ComposeDraftId = null;
            await store.SaveAsync(state, CancellationToken.None);
            await bottles.StartComposeAsync(42, CancellationToken.None);
            await bottles.AppendDraftAsync(42, "new draft", CancellationToken.None);
            var newId = (await store.GetAsync(42, CancellationToken.None)).ComposeDraftId!.Value;
            Assert.NotEqual(oldId, newId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => bottles.PublishAsync(42, CancellationToken.None, oldId));
            await bottles.PublishAsync(42, CancellationToken.None, newId);
            Assert.Null((await store.GetAsync(42, CancellationToken.None)).ComposeDraftId);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Starting_night_composition_preserves_the_persisted_reward()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-compose-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var clock = new FixedClock(DateTimeOffset.Parse("2026-12-25T16:30:00Z"));
            var night = new NightSeaService(store, clock);
            var bottles = new BottleService(clock, store, store, store, store, store, nightSea: night);
            await store.SaveAsync(new UserState { UserId = 42, PickupQuota = 3 }, CancellationToken.None);
        await night.ConfirmAgeForTestAsync(42, CancellationToken.None);
            Assert.True(await bottles.StartComposeAsync(42, CancellationToken.None, nightSea: true));
            var state = await store.GetAsync(42, CancellationToken.None);
            Assert.True(state.IsComposing);
            Assert.True(state.IsNightSeaDraft);
            Assert.Equal(4, state.PickupQuota);
            Assert.False(await night.BeginParticipationAsync(42, CancellationToken.None));
            Assert.Equal(4, (await store.GetAsync(42, CancellationToken.None)).PickupQuota);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("2026-01-02T14:59:59+00:00", false, "2026-01-02")]
    [InlineData("2026-01-02T15:00:00+00:00", true, "2026-01-02")]
    [InlineData("2026-01-02T18:59:59+00:00", true, "2026-01-02")]
    [InlineData("2026-01-02T19:00:00+00:00", false, "2026-01-03")]
    [InlineData("2026-03-29T15:00:00+00:00", true, "2026-03-29")]
    [InlineData("2026-11-01T15:00:00+00:00", true, "2026-11-01")]
    public void Beijing_window_and_cycle_are_stable_across_utc_dates_and_dst_dates(string utc, bool open, string cycleDate)
    {
        var instant = DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(open, NightSeaPolicy.IsOpen(instant));
        Assert.Equal(DateOnly.Parse(cycleDate, System.Globalization.CultureInfo.InvariantCulture), NightSeaPolicy.CycleDate(instant));
    }

    [Fact]
    public void A_restarted_process_uses_the_same_cycle_key()
    {
        var instant = new DateTimeOffset(2026, 12, 25, 16, 30, 0, TimeSpan.Zero);
        Assert.Equal(NightSeaPolicy.CycleDate(instant), NightSeaPolicy.CycleDate(instant.AddHours(2)));
        Assert.Equal(instant.Date, NightSeaPolicy.CycleStartUtc(NightSeaPolicy.CycleDate(instant)).Date);
    }

    [Fact]
    public async Task Reminders_require_current_cycle_open_window_and_active_subscription()
    {
        var now = DateTimeOffset.Parse("2026-12-25T16:30:00Z");
        var repository = new NightSeaRepositoryStub { ReminderActive = true };
        var service = new NightSeaService(repository, new FixedClock(now));
        var start = NightSeaPolicy.CycleStartUtc(NightSeaPolicy.CycleDate(now));
        Assert.True(await service.CanDeliverReminderAsync(42, start, CancellationToken.None));
        Assert.False(await service.CanDeliverReminderAsync(42, start.AddDays(-1), CancellationToken.None));
        repository.ReminderActive = false;
        Assert.False(await service.CanDeliverReminderAsync(42, start, CancellationToken.None));
        var closed = new NightSeaService(repository, new FixedClock(now.AddHours(3)));
        repository.ReminderActive = true;
        Assert.False(await closed.CanDeliverReminderAsync(42, start, CancellationToken.None));
    }

    [Fact]
    public async Task Night_sea_service_denies_reward_and_subscription_without_persisted_age_consent()
    {
        var repository = new NightSeaRepositoryStub();
        var service = new NightSeaService(repository, new FixedClock(DateTimeOffset.Parse("2026-12-25T16:30:00Z")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.BeginParticipationAsync(42, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.BeginNightPickupAsync(42, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ToggleReminderSubscriptionAsync(42, CancellationToken.None));

        Assert.Equal(0, repository.RewardAttempts);
        Assert.Equal(0, repository.SubscriptionChanges);
    }

    private sealed class NightSeaRepositoryStub : INightSeaRepository
    {
        public bool ReminderActive { get; set; }
        public int RewardAttempts { get; private set; }
        public int SubscriptionChanges { get; private set; }
        public Task<NightComposeStart> TryStartNightComposeAsync(long userId, Guid draftId, DateTimeOffset nowUtc, CancellationToken ct)
            => Task.FromResult(new NightComposeStart(false, false));
        public Task<bool> HasAdultConsentAsync(long userId, DateTimeOffset nowUtc, CancellationToken ct) => Task.FromResult(false);
        public Task ConfirmAgeForTestAsync(long userId, DateTimeOffset confirmedAtUtc, CancellationToken ct) => Task.CompletedTask;
        public Task RevokeAdultAsync(long userId, DateTimeOffset revokedAtUtc, CancellationToken ct) => Task.CompletedTask;
        public Task<Guid> CreateAgeChallengeAsync(long userId, DateTimeOffset now, CancellationToken ct) => Task.FromResult(Guid.NewGuid());
        public Task<bool> ConfirmAgeChallengeAsync(long userId, Guid token, DateTimeOffset now, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> TryGrantParticipationRewardAsync(long userId, DateOnly cycleDate, DateTimeOffset grantedAtUtc, CancellationToken ct)
        { RewardAttempts++; return Task.FromResult(true); }
        public Task<bool> ToggleReminderSubscriptionAsync(long userId, DateTimeOffset changedAtUtc, CancellationToken ct)
        { SubscriptionChanges++; return Task.FromResult(true); }
        public Task<bool> SetReminderSubscriptionAsync(long userId, bool enabled, DateTimeOffset changedAtUtc, CancellationToken ct, int? messageId = null)
        { SubscriptionChanges++; return Task.FromResult(enabled); }
        public Task EnqueueOpenRemindersAsync(DateOnly cycleDate, DateTimeOffset availableAtUtc, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> IsReminderActiveAsync(long userId, DateTimeOffset nowUtc, CancellationToken ct) => Task.FromResult(ReminderActive);
        public Task<bool> CanSendClaimedReminderAsync(long notificationId, long userId, DateTimeOffset cycleStartUtc, DateTimeOffset nowUtc, CancellationToken ct)
            => Task.FromResult(ReminderActive);
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }
}
