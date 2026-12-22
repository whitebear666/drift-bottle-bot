using Domain.Bottles;

namespace Application.Bottles.Contracts;

public interface IAtomicPublishRepository
{
    Task<int> PublishBottleAsync(Bottle bottle, DateTimeOffset publishedAtUtc, TimeSpan cooldown, CancellationToken ct);
}
