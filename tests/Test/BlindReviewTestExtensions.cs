using Infrastructure.Sqlite;
using Application.BlindExchange;

namespace Test;

internal static class BlindReviewTestExtensions
{
    internal static async Task ConfirmTelegramChecksAsync(this SqliteStore store, long adminId, string token, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var check in new[] { BlindReviewChecks.Ordinary, BlindReviewChecks.OwnPhoto, BlindReviewChecks.Adult, BlindReviewChecks.VoluntaryConsent })
            Assert.NotNull(await store.RecordReviewCheckAsync(adminId, token, check, now, ct));
    }

    internal static async Task<string?> IssueReviewApprovalAsync(this SqliteStore store, long adminId,
        Guid exchangeId, long userId, DateTimeOffset now, CancellationToken ct)
    {
        var photo = await store.GetReviewPhotoAsync(exchangeId, userId, ct, adminId, now);
        return photo is null ? null : await store.IssueReviewApprovalAsync(adminId, exchangeId, userId, now, ct, photo.Sha256);
    }

    internal static async Task<bool> ApproveTestPhotoAsync(this SqliteStore store, long adminId, Guid exchangeId,
        long userId, bool approve, DateTimeOffset now, CancellationToken ct, long? reviewerTelegramId = null)
    {
        if (!approve) return await store.ReviewPhotoAsync(adminId, exchangeId, userId, false, now, ct, reviewerTelegramId);
        var token = await store.IssueReviewApprovalAsync(adminId, exchangeId, userId, now, ct);
        if (token is null) return false;
        if (adminId > 0) await store.ConfirmTelegramChecksAsync(adminId, token, now, ct);
        return await store.ReviewPhotoAsync(adminId, exchangeId, userId, true, now, ct, reviewerTelegramId, token, BlindReviewChecks.Required);
    }
}
