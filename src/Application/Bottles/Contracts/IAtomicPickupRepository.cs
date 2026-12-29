using Domain.Bottles;

namespace Application.Bottles.Contracts;

public enum AtomicPickupFailure
{
    None,
    Banned,
    NightAccessDenied,
    NoQuota,
    Cooldown,
    NoEligibleBottle,
    ReplayUnavailable
}

public sealed record AtomicPickupOutcome(
    AtomicPickupFailure Failure,
    Bottle? Bottle,
    int PickupCount,
    int PickupQuota,
    int LikeCount,
    TimeSpan CooldownRemaining,
    bool RewardGranted = false);

public interface IAtomicPickupRepository
{
    Task<AtomicPickupOutcome> TryPickupAsync(long userId, DateTimeOffset nowUtc, DateTimeOffset expireBeforeUtc, int maxPickupCount, bool nightSea, CancellationToken ct, int? messageId = null);
    Task<bool> CanDeliverPickupAsync(long userId, Guid bottleId, bool nightSea, DateTimeOffset nowUtc, DateTimeOffset expireBeforeUtc, CancellationToken ct);
}
