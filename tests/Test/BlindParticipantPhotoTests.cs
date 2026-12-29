using Api;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

namespace Test;

public sealed class BlindParticipantPhotoTests
{
    [Fact]
    public async Task Invalid_member_role_prevents_reveal_and_photo_access()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-role-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InitializeAsync();
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "b", new string('B', 64), now, ct);
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct));
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct));
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE BlindExchangeMembers SET Role='invalid' WHERE UserId=101";
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.Null(await store.GetCurrentAsync(101, now, ct));
            Assert.Null(await store.GetCurrentAsync(102, now, ct));
            Assert.False(await store.ConfirmRevealAsync(101, id, now, ct));
            Assert.False(await store.ConfirmRevealAsync(102, id, now, ct));
            Assert.Null(await store.GetMutuallyAuthorizedPhotoAsync(id, 102, now, [900], false, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Duplicate_photo_preflight_and_transaction_reject_same_hash()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-duplicate-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            var hash = new string('A', 64);
            Assert.False(await store.IsDuplicatePhotoAsync(id, hash, ct));
            await store.SubmitPhotoAsync(id, 101, "first", hash, now, ct);
            Assert.True(await store.IsDuplicatePhotoAsync(id, hash.ToLowerInvariant(), ct));
            Assert.False(await store.IsDuplicatePhotoAsync(Guid.NewGuid(), hash, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SubmitPhotoAsync(id, 102, "second", hash.ToLowerInvariant(), now, ct));
            Assert.Null((await store.GetCurrentAsync(102, now, ct))!.OwnPhotoStatus);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Stalled_cleanup_excludes_pending_reviews_and_grace_period()
    {
        var directory = Directory.CreateTempSubdirectory("drift-stalled-copy-");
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
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            await store.RecordReviewCopyAsync(id, 101, 900, 123, now, ct);
            Assert.Equal(0, await store.GetStalledBlindReviewCopiesAsync(now.AddMinutes(11), ct));
            Assert.True(await store.WithdrawAsync(101, id, now, ct));
            Assert.Equal(0, await store.GetStalledBlindReviewCopiesAsync(now.AddMinutes(9), ct));
            Assert.Equal(1, await store.GetStalledBlindReviewCopiesAsync(now.AddMinutes(10), ct));
            Assert.Equal(0, await store.GetStalledBlindReviewCopiesAsync(now.AddHours(46), ct));
            Assert.Equal(1, await store.GetExpiredBlindReviewCopiesAsync(now.AddHours(46), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Explicitly_forbidden_preview_releases_attempt_for_retry()
    {
        var directory = Directory.CreateTempSubdirectory("drift-preview-forbidden-");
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
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            var attempt = (await store.BeginReviewPreviewAsync(id, 101, 900, now, ct))!.Value;
            Assert.Null(await store.BeginReviewPreviewAsync(id, 101, 900, now, ct));
            Assert.True(await store.CancelForbiddenReviewPreviewAsync(attempt, ct));
            Assert.False(await store.CancelForbiddenReviewPreviewAsync(attempt, ct));
            Assert.NotNull(await store.BeginReviewPreviewAsync(id, 101, 900, now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Failed_preview_registration_can_be_reconciled_after_confirmed_deletion()
    {
        var directory = Directory.CreateTempSubdirectory("drift-preview-cleanup-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            var attempt = (await store.BeginReviewPreviewAsync(id, 101, 900, now, ct))!.Value;
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER fail_copy BEFORE INSERT ON BlindReviewCopies BEGIN SELECT RAISE(ABORT,'test'); END";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await Assert.ThrowsAsync<SqliteException>(() => store.FinishReviewPreviewAsync(attempt, 123, now, ct));
            Assert.Single(await store.ListReviewUploadAttemptsAsync(ct));
            await store.CompleteReviewUploadCleanupAsync(attempt, 123, ct);
            Assert.Empty(await store.ListReviewUploadAttemptsAsync(ct));
            Assert.Empty(await store.GetDueReviewCopiesAsync(now.AddMinutes(3), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Review_preview_is_registered_before_send_and_tracked_for_cleanup()
    {
        var directory = Directory.CreateTempSubdirectory("drift-preview-attempt-");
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
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            Assert.Null(await store.BeginReviewPreviewAsync(id, 101, 102, now, ct));
            var attempt = (await store.BeginReviewPreviewAsync(id, 101, 900, now, ct))!.Value;
            Assert.Null(await store.BeginReviewPreviewAsync(id, 101, 901, now, ct));
            Assert.Equal(attempt, Assert.Single(await store.ListReviewUploadAttemptsAsync(ct)).Id);
            await store.FinishReviewPreviewAsync(attempt, 123, now, ct);
            Assert.Empty(await store.ListReviewUploadAttemptsAsync(ct));
            Assert.True(await store.WithdrawAsync(102, id, now, ct));
            var copy = Assert.Single(await store.GetDueReviewCopiesAsync(now.AddMinutes(3), ct));
            Assert.Equal(900, copy.ChatId);
            Assert.Equal(123, copy.MessageId);
            Assert.Null(await store.BeginReviewPreviewAsync(id, 101, 900, now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Reset_removes_old_review_credentials_but_preserves_copy_cleanup()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-reset-review-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InitializeAsync();
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            var token = await store.IssueReviewApprovalAsync(900, id, 101, now, ct, new string('A', 64));
            Assert.NotNull(token);
            await store.RecordReviewCopyAsync(id, 101, 900, 123, now, ct);
            Assert.True(await store.WithdrawAsync(101, id, now, ct));
            Assert.True(await store.ResetClosedExchangeAsync(id, 900, now, ct));
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM BlindReviewChallenges WHERE ExchangeId=$e";
            cmd.Parameters.AddWithValue("$e", id.ToString("D"));
            Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync(ct))!);
            cmd.CommandText = "SELECT COUNT(*) FROM BlindReviewCopies WHERE ExchangeId=$e";
            Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync(ct))!);
            Assert.False(await store.ApproveWithTokenAsync(900, token!, now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Legacy_block_suppresses_queued_pair_and_review_notices()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-block-notice-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InitializeAsync();
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), now, ct);
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct));
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct));
            var pairs = await store.GetDuePairNoticesAsync(now, 10, ct);
            var reviews = await store.GetDueReviewNoticesAsync(now, 10, ct);
            Assert.NotEmpty(pairs);
            Assert.NotEmpty(reviews);
            Assert.True(await store.GetDueOutboxDeliveriesAsync(now, ct) > 0);
            await store.AddBlockedUserAsync(102, 101, ct);
            Assert.Empty(await store.GetDuePairNoticesAsync(now, 10, ct));
            Assert.Empty(await store.GetDueReviewNoticesAsync(now, 10, ct));
            Assert.Equal(0, await store.GetDueOutboxDeliveriesAsync(now, ct));
            foreach (var notice in pairs) Assert.False(await store.TryClaimPairNoticeAsync(notice.Id, now, ct));
            foreach (var notice in reviews) Assert.False(await store.TryClaimReviewNoticeAsync(notice.Id, now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_block_after_pairing_prevents_photo_submission_and_review(bool submitFirst)
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-block-review-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InitializeAsync();
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            if (submitFirst)
            {
                await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
                await store.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), now, ct);
            }
            await store.AddBlockedUserAsync(102, 101, ct);
            Assert.False(await store.CanSubmitPhotoAsync(id, 101, now, ct));
            Assert.Null(await store.BeginReviewUploadAsync(id, 101, 900, now, ct));
            if (submitFirst)
            {
                Assert.Empty(await store.ListReviewQueueAsync(10, ct));
                Assert.Null(await store.GetReviewPhotoAsync(id, 101, ct, 900, now));
                Assert.False(await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Legacy_block_prevents_pairing()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-legacy-block-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InitializeAsync();
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AddBlockedUserAsync(101, 102, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            Assert.Null(await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Session_details_are_relative_to_each_participant()
    {
        var directory = Directory.CreateTempSubdirectory("drift-session-details-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            var first = (await store.GetCurrentAsync(101, now, ct))!;
            var second = (await store.GetCurrentAsync(102, now, ct))!;
            Assert.NotNull(first.OwnPhotoStatus);
            Assert.Null(first.PartnerPhotoStatus);
            Assert.Null(second.OwnPhotoStatus);
            Assert.Equal(first.OwnPhotoStatus, second.PartnerPhotoStatus);
            Assert.Equal(102, first.PartnerUserId);
            Assert.Equal(101, second.PartnerUserId);
            Assert.True(first.CanWithdraw);
            Assert.True(second.CanWithdraw);

            await store.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), now, ct);
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct));
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct));
            Assert.True(await store.ConfirmRevealAsync(101, id, now, ct));
            first = (await store.GetCurrentAsync(101, now, ct))!;
            second = (await store.GetCurrentAsync(102, now, ct))!;
            Assert.True(first.OwnRevealConfirmed);
            Assert.False(first.PartnerRevealConfirmed);
            Assert.False(second.OwnRevealConfirmed);
            Assert.True(second.PartnerRevealConfirmed);
            Assert.False(first.PhotoDelivered);
            Assert.True(await store.WithdrawAsync(102, id, now, ct));
            Assert.Null(await store.GetCurrentAsync(101, now, ct));
            Assert.Null(await store.GetCurrentAsync(102, now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("withdraw")]
    [InlineData("block")]
    [InlineData("legacy-block")]
    [InlineData("legacy-reverse-block")]
    [InlineData("expire")]
    [InlineData("changed")]
    public async Task Download_rechecks_authorization_and_integrity(string action)
    {
        var directory = Directory.CreateTempSubdirectory("drift-participant-photo-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            byte[] jpeg = [0xff, 0xd8, 0xff, 0xd9];
            var hash = Convert.ToHexString(SHA256.HashData(jpeg));
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            await store.SubmitPhotoAsync(id, 102, "safe-b", hash, now, ct);
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct));
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct));
            Assert.True(await store.ConfirmRevealAsync(101, id, now, ct));
            Assert.True(await store.ConfirmRevealAsync(102, id, now, ct));
            var notices = await store.GetDueDeliveriesAsync(now, 10, ct);

            var result = await BlindParticipantPhoto.ReadAsync(store, id, 101, [900], async (file, token) =>
            {
                Assert.Equal("safe-b", file);
                if (action == "withdraw") Assert.True(await store.WithdrawAsync(101, id, now, token));
                if (action == "block") Assert.True(await store.AddBlockAsync(101, 102, now, token));
                if (action == "legacy-block") await store.AddBlockedUserAsync(101, 102, token);
                if (action == "legacy-reverse-block") await store.AddBlockedUserAsync(102, 101, token);
                if (action == "expire") now = now.AddDays(3);
                return action == "changed" ? [0xff, 0xd8, 0x00, 0xd9] : jpeg;
            }, () => now, ct);
            Assert.Equal(action == "none", result is not null);
            if (action.StartsWith("legacy-", StringComparison.Ordinal))
            {
                Assert.Empty(await store.GetDueDeliveriesAsync(now, 10, ct));
                Assert.All(await Task.WhenAll(notices.Select(n => store.TryClaimPortalNoticeAsync(n.Id, now, ct, [900]))),
                    claimed => Assert.False(claimed));
                Assert.False(await store.ConfirmRevealAsync(101, id, now, ct));
            }
            if (result is not null) Assert.Equal(jpeg, result);
        }
        finally { directory.Delete(recursive: true); }
    }
}
