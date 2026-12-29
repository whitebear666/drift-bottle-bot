using Domain.Bottles;

namespace Application.Bottles.Contracts;

public enum PhotoBottleStatus { Published, Duplicate, Quarantined }

public sealed record PhotoBottleResult(PhotoBottleStatus Status, int PickupQuota, Guid? BottleId = null, string? BottleNo = null);
public sealed record PhotoDraftSnapshot(Guid DraftId, string Text);
public sealed record PendingPhotoFile(string FileId, string Sha256);
public sealed record AdminPhotoBottle(Guid BottleId, string BottleNo, long AuthorUserId, string ImageFileId, string Status, DateTimeOffset CreatedAtUtc);

public interface IPhotoBottleRepository
{
    Task<bool> HasPhotoMessageAsync(long userId, int messageId, CancellationToken ct);
    Task<PhotoBottleResult> AddPhotoBottleAsync(Bottle bottle, string imageFileId, string sha256, IReadOnlyList<string> fingerprints, CancellationToken ct, Guid? expectedDraftId = null, int? messageId = null, string? expectedDraftText = null);
    Task<IReadOnlyList<AdminPhotoBottle>> ListPhotoReviewQueueAsync(int skip, int take, CancellationToken ct);
    Task<string?> GetPendingPhotoFileIdAsync(Guid bottleId, CancellationToken ct);
    Task<PendingPhotoFile?> GetPendingPhotoFileAsync(Guid bottleId, CancellationToken ct);
    Task<bool> ResolvePhotoBottleAsync(Guid bottleId, bool publish, CancellationToken ct);
}
