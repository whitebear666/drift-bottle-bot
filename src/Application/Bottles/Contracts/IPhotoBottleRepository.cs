using Domain.Bottles;

namespace Application.Bottles.Contracts;

public enum PhotoBottleStatus { Published, Duplicate, Quarantined }

public sealed record PhotoBottleResult(PhotoBottleStatus Status, int PickupQuota);
public sealed record AdminPhotoBottle(Guid BottleId, string BottleNo, long AuthorUserId, string ImageFileId, string Status, DateTimeOffset CreatedAtUtc);

public interface IPhotoBottleRepository
{
    Task<PhotoBottleResult> AddPhotoBottleAsync(Bottle bottle, string imageFileId, string sha256, IReadOnlyList<string> fingerprints, CancellationToken ct);
    Task<IReadOnlyList<AdminPhotoBottle>> ListPhotoReviewQueueAsync(int skip, int take, CancellationToken ct);
    Task<string?> GetPendingPhotoFileIdAsync(Guid bottleId, CancellationToken ct);
    Task<bool> ResolvePhotoBottleAsync(Guid bottleId, bool publish, CancellationToken ct);
}
