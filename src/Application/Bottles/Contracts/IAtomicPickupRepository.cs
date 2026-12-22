using Domain.Bottles;

namespace Application.Bottles.Contracts;

public enum AtomicPickupFailure
{
    None,
    NoQuota,
    Cooldown,
    NoEligibleBottle
}

public sealed record AtomicPickupOutcome(
    AtomicPickupFailure Failure,
    Bottle? Bottle,
    int PickupCount,
    int PickupQuota,
    int LikeCount,
    TimeSpan CooldownRemaining);

public interface IAtomicPickupRepository
{
    Task<AtomicPickupOutcome> TryPickupAsync(long userId, DateTimeOffset nowUtc, DateTimeOffset expireBeforeUtc, int maxPickupCount, CancellationToken ct);
}
