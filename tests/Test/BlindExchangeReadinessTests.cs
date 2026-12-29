using Application.BlindExchange;

namespace Test;

public sealed class BlindExchangeReadinessTests
{
    [Fact]
    public async Task Corrupt_participant_state_prevents_pairing_and_photo_submission()
    {
        var dir = Directory.CreateTempSubdirectory("drift-blind-state-");
        try
        {
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString();
            var store = new Infrastructure.Sqlite.SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            foreach (var user in new long[] { 101, 102, 103 })
                await store.InviteAsync(900, user, now, ct);
            await using var db = new Microsoft.Data.Sqlite.SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($id,$json)";
            cmd.Parameters.AddWithValue("$id", 101);
            cmd.Parameters.AddWithValue("$json", "{\"userId\":101,\"blockedUserIds\":null}");
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.Null(await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct));
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
            Assert.Null(id);
            id = await store.AcceptInviteAsync(103, "blind-own-photo-consent-v2", now, ct);
            Assert.NotNull(id);
            Assert.Null(await store.GetCurrentAsync(101, now, ct));
            cmd.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($id,$json) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
            cmd.Parameters["$id"].Value = 103;
            cmd.Parameters["$json"].Value = "{\"userId\":999}";
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.False(await store.CanSubmitPhotoAsync(id.Value, 103, now, ct));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Invite_limit_counts_distinct_people_even_after_revocation()
    {
        var dir = Directory.CreateTempSubdirectory("drift-blind-invite-cap-");
        try
        {
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            for (var id = 101; id < 151; id++) await store.InviteAsync(900, id, now, ct);
            var oldToken = await store.GetInviteTokenAsync(101, ct);
            Assert.True(await store.RevokeInviteAsync(900, 101, now, ct));
            Assert.Equal(50, await store.CountInvitesAsync(ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.InviteAsync(900, 151, now, ct));
            await store.InviteAsync(900, 101, now, ct);
            Assert.NotEqual(oldToken, await store.GetInviteTokenAsync(101, ct));
            Assert.Equal(50, await store.CountInvitesAsync(ct));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Disabling_revokes_waiting_and_unused_invites_until_fresh_consent()
    {
        var dir = Directory.CreateTempSubdirectory("drift-blind-disable-invites-");
        try
        {
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            var waitingToken = (await store.GetInviteTokenAsync(101, ct))!;
            var unusedToken = (await store.GetInviteTokenAsync(102, ct))!;
            Assert.Null(await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct, waitingToken));
            await store.CloseDisabledExchangesAsync(now, ct);
            await store.CloseDisabledExchangesAsync(now, ct);
            Assert.False(await store.HasWaitingInviteAsync(101, ct));
            Assert.False(await store.HasUnacceptedInviteAsync(102, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct, waitingToken));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct, unusedToken));
            await store.InviteAsync(900, 101, now, ct);
            var fresh = (await store.GetInviteTokenAsync(101, ct))!;
            Assert.NotEqual(waitingToken, fresh);
            Assert.False(await store.HasWaitingInviteAsync(101, ct));
            Assert.Null(await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct, fresh));
            Assert.True(await store.HasWaitingInviteAsync(101, ct));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Partner_cannot_submit_or_reveal_after_other_participant_becomes_moderator()
    {
        var dir = Directory.CreateTempSubdirectory("drift-blind-role-change-");
        try
        {
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var clock = new Application.Common.SystemClock();
            var ct = CancellationToken.None;
            var original = new BlindExchangeService(store, clock, new BlindExchangeOptions { Enabled = true }, [900]);
            await original.InviteAsync(900, 101, ct);
            await original.InviteAsync(900, 102, ct);
            await original.AcceptInviteAsync(101, true, (await original.GetInviteTokenAsync(101, ct))!, ct);
            var id = (await original.AcceptInviteAsync(102, true, (await original.GetInviteTokenAsync(102, ct))!, ct))!.Value;
            var promoted = new BlindExchangeService(store, clock, new BlindExchangeOptions { Enabled = true }, [900, 101]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => promoted.EnsureCanSubmitPhotoAsync(id, 102, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => promoted.SubmitPhotoAsync(id, 102, "safe", new string('A', 64), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => promoted.ConfirmRevealAsync(102, id, ct));
            await promoted.WithdrawAsync(102, id, ct);
            Assert.Null(await promoted.GetSafetySessionAsync(101, ct));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Promoted_moderator_can_withdraw_existing_consent_without_participating()
    {
        var dir = Directory.CreateTempSubdirectory("drift-promoted-moderator-");
        try
        {
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var clock = new Application.Common.SystemClock();
            var ct = CancellationToken.None;
            var original = new BlindExchangeService(store, clock, new BlindExchangeOptions { Enabled = true }, [900]);
            await original.InviteAsync(900, 101, ct);
            await original.InviteAsync(900, 102, ct);
            await original.AcceptInviteAsync(101, true, (await original.GetInviteTokenAsync(101, ct))!, ct);
            var promoted = new BlindExchangeService(store, clock, new BlindExchangeOptions { Enabled = false }, [900, 101]);
            Assert.True(await promoted.HasWaitingInviteAsync(101, ct));
            await promoted.CancelWaitingConsentAsync(101, (await promoted.GetInviteTokenAsync(101, ct))!, ct);
            await original.InviteAsync(900, 101, ct);
            await original.AcceptInviteAsync(101, true, (await original.GetInviteTokenAsync(101, ct))!, ct);
            var id = (await original.AcceptInviteAsync(102, true, (await original.GetInviteTokenAsync(102, ct))!, ct))!.Value;
            Assert.NotNull(await promoted.GetSafetySessionAsync(101, ct));
            await promoted.WithdrawAsync(101, id, ct);
            Assert.Null(await promoted.GetSafetySessionAsync(101, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => promoted.GetCurrentAsync(101, ct));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(123, null)]
    [InlineData(0, "reviewer")]
    [InlineData(-1, "reviewer")]
    [InlineData(456, "reviewer")]
    [InlineData(123, "ab")]
    [InlineData(123, "bad name")]
    public void Web_reviewer_binding_rejects_partial_or_invalid_configuration(long id, string? name)
    {
        var options = new BlindExchangeOptions { WebReviewerTelegramUserId = id, WebReviewerUsername = name };
        Assert.Throws<InvalidOperationException>(() => options.ValidateWebReviewer([123]));
    }

    [Fact]
    public void Web_reviewer_binding_accepts_unconfigured_or_valid_moderator()
    {
        new BlindExchangeOptions().ValidateWebReviewer([123]);
        new BlindExchangeOptions { WebReviewerTelegramUserId = 123, WebReviewerUsername = "reviewer.1" }
            .ValidateWebReviewer([123]);
    }

    [Fact]
    public async Task Concurrent_pairing_and_waiting_withdrawal_are_mutually_exclusive()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-race-");
        try
        {
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false, DefaultTimeout = 15
            };
            var store = new Infrastructure.Sqlite.SqliteStore(connection.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            var first = (await store.GetInviteTokenAsync(101, ct))!;
            var second = (await store.GetInviteTokenAsync(102, ct))!;
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct, first);
            using var gate = new Barrier(2);
            var withdraw = Task.Run(async () =>
            {
                gate.SignalAndWait();
                return await store.CancelWaitingConsentAsync(101, first, now, ct);
            });
            var pair = Task.Run(async () =>
            {
                gate.SignalAndWait();
                return await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct, second);
            });
            await Task.WhenAll(withdraw, pair);
            Assert.Equal(await withdraw, (await pair) is null);
            Assert.Equal((await pair).HasValue, (await store.GetCurrentAsync(101, now, ct)) is not null);
            Assert.False(await store.HasWaitingInviteAsync(101, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Reinviting_withdrawn_user_reuses_slot_and_requires_new_consent()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-reinvite-");
        try
        {
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false
            };
            var store = new Infrastructure.Sqlite.SqliteStore(connection.ToString());
            await store.InitializeAsync();
            var service = new BlindExchangeService(store, new Application.Common.SystemClock(),
                new BlindExchangeOptions { Enabled = true }, [900]);
            var ct = CancellationToken.None;
            await service.InviteAsync(900, 101, ct);
            var oldToken = Assert.IsType<string>(await service.GetInviteTokenAsync(101, ct));
            await service.AcceptInviteAsync(101, true, ct);
            await service.CancelWaitingConsentAsync(101, ct);
            await service.InviteAsync(900, 101, ct);
            Assert.Equal(1, await service.CountInvitesAsync(ct));
            Assert.False(await service.HasWaitingInviteAsync(101, ct));
            Assert.True(await service.HasUnacceptedInviteAsync(101, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.AcceptInviteAsync(101, true, oldToken, ct));
            Assert.Null(await service.AcceptInviteAsync(101, true, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CancelWaitingConsentAsync(101, oldToken, ct));
            Assert.True(await service.HasWaitingInviteAsync(101, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.InviteAsync(900, 101, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Waiting_consent_withdrawal_prevents_stale_accept_and_pairing()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-withdraw-wait-");
        try
        {
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false
            };
            var store = new Infrastructure.Sqlite.SqliteStore(connection.ToString());
            await store.InitializeAsync();
            var service = new BlindExchangeService(store, new Application.Common.SystemClock(),
                new BlindExchangeOptions { Enabled = true }, [900]);
            var ct = CancellationToken.None;
            await service.InviteAsync(900, 101, ct);
            await service.InviteAsync(900, 102, ct);
            Assert.Null(await service.AcceptInviteAsync(101, true, ct));
            await service.CancelWaitingConsentAsync(101, ct);
            Assert.False(await service.HasWaitingInviteAsync(101, ct));
            Assert.Null(await service.AcceptInviteAsync(102, true, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.AcceptInviteAsync(101, true, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CancelWaitingConsentAsync(101, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Waiting_withdrawal_cannot_bypass_paired_exchange_withdrawal()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-paired-withdraw-");
        try
        {
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false
            };
            var store = new Infrastructure.Sqlite.SqliteStore(connection.ToString());
            await store.InitializeAsync();
            var service = new BlindExchangeService(store, new Application.Common.SystemClock(),
                new BlindExchangeOptions { Enabled = true }, [900]);
            var ct = CancellationToken.None;
            await service.InviteAsync(900, 101, ct);
            await service.InviteAsync(900, 102, ct);
            await service.AcceptInviteAsync(101, true, ct);
            Assert.NotNull(await service.AcceptInviteAsync(102, true, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CancelWaitingConsentAsync(101, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(123)]
    public async Task Photo_submission_rejects_nonparticipants_before_repository_access(long userId)
    {
        var service = new BlindExchangeService(null!, new Application.Common.SystemClock(),
            new BlindExchangeOptions { Enabled = true }, [123]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SubmitPhotoAsync(
            Guid.NewGuid(), userId, "file", new string('a', 64), CancellationToken.None));
    }

    [Theory]
    [InlineData("https://localhost/exchange")]
    [InlineData("https://127.0.0.1/exchange")]
    [InlineData("https://[::1]/exchange")]
    [InlineData("https://exchange.example.org/exchange")]
    [InlineData("https://exchange.invalid/exchange")]
    [InlineData("https://exchange.test/exchange")]
    [InlineData("https://exchange.local/exchange")]
    public void Blind_portal_rejects_nonpublic_hostnames(string url)
    {
        var options = new BlindExchangeOptions { Enabled = true, ParticipantPortalUrl = url };
        Assert.Throws<InvalidOperationException>(() => options.ValidateProductionDelivery(false));
    }

    [Fact]
    public void Legacy_photo_delivery_cannot_be_enabled_in_production()
    {
        var options = new BlindExchangeOptions();
        options.ValidateProductionDelivery(false);
        options.Enabled = true;
        Assert.Throws<InvalidOperationException>(() => options.ValidateProductionDelivery(true));
        Assert.Throws<InvalidOperationException>(() => options.ValidateProductionDelivery(false));
        options.ParticipantPortalUrl = "http://example.com/exchange";
        Assert.Throws<InvalidOperationException>(() => options.ValidateProductionDelivery(false));
        options.ParticipantPortalUrl = "https://exchange.example.com/exchange";
        Assert.Throws<InvalidOperationException>(() => options.ValidateProductionDelivery(false));
        options.ParticipantPortalUrl = "https://exchange.driftbottle.org/exchange";
        options.ValidateProductionDelivery(false);
    }

    [Fact]
    public async Task Reset_requires_explicit_delivery_check()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-reset-check-");
        try
        {
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false
            };
            var store = new Infrastructure.Sqlite.SqliteStore(connection.ToString());
            await store.InitializeAsync();
            var service = new BlindExchangeService(store, new Application.Common.SystemClock(),
                new BlindExchangeOptions { Enabled = true }, [900]);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ResetClosedExchangeAsync(Guid.NewGuid(), 900, false, CancellationToken.None));
            Assert.Contains("核查", error.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ResetClosedExchangeAsync(Guid.NewGuid(), 900, true, CancellationToken.None));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Invite_rejects_reviewers_before_persisting_a_slot()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-invite-");
        try
        {
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false
            };
            var store = new Infrastructure.Sqlite.SqliteStore(connection.ToString());
            await store.InitializeAsync();
            var service = new BlindExchangeService(store, new Application.Common.SystemClock(),
                new BlindExchangeOptions { Enabled = true }, [123, 456]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.InviteAsync(-1, 456, CancellationToken.None));
            Assert.Equal(0, await service.CountInvitesAsync(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.InviteAsync(789, 789, CancellationToken.None));
            await service.InviteAsync(123, 789, CancellationToken.None);
            Assert.Equal(1, await service.CountInvitesAsync(CancellationToken.None));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Management_operations_reject_unlisted_telegram_users()
    {
        var service = new BlindExchangeService(null!, new Application.Common.SystemClock(),
            new BlindExchangeOptions { Enabled = true }, [900]);
        var ct = CancellationToken.None;
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InviteAsync(101, 102, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RevokeInviteAsync(101, 102, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReviewPhotoAsync(101, id, 102, false, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ListReviewQueueAsync(101, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveReportAsync(1, 101, "other", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApproveWithTokenAsync(101, "token", ct));
        Assert.False(await service.CanReviewPhotoAsync(101, id, 102, ct));
        Assert.Null(await service.GetReviewPhotoAsync(101, id, 102, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.BeginReviewUploadAsync(id, 102, 101, ct));
    }

    [Fact]
    public void Web_review_requires_the_bound_authenticated_account()
    {
        var options = new BlindExchangeOptions { Enabled = true, WebReviewerTelegramUserId = 123 };
        Assert.False(options.CanUseWebReview("reviewer"));
        options.WebReviewerUsername = "reviewer";
        Assert.False(options.CanUseWebReview(null));
        Assert.False(options.CanUseWebReview("admin"));
        Assert.False(options.CanUseWebReview("Reviewer"));
        Assert.True(options.CanUseWebReview("reviewer"));
        options.Enabled = false;
        Assert.False(options.CanUseWebReview("reviewer"));
    }

    [Fact]
    public void Enabled_exchange_requires_confirmed_operations_and_moderators()
    {
        var options = new BlindExchangeOptions();
        options.ValidateReviewReadiness([]);
        options.Enabled = true;
        Assert.Throws<InvalidOperationException>(() => options.ValidateReviewReadiness([123]));
        options.ManualReviewOperationsConfirmed = true;
        Assert.Throws<InvalidOperationException>(() => options.ValidateReviewReadiness([0, -1]));
        options.ValidateReviewReadiness([123]);
    }
}
