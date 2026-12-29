using Domain.Bottles;

namespace Application.Bottles.Contracts;

public interface IAtomicPublishRepository
{
    Task<Bottle?> FindPublishedDraftAsync(long userId, Guid draftId, CancellationToken ct);
    Task<int> PublishBottleAsync(Bottle bottle, DateTimeOffset publishedAtUtc, TimeSpan cooldown, CancellationToken ct, Guid? expectedDraftId = null);
}
