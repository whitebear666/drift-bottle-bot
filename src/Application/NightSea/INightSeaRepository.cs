namespace Application.NightSea;

public readonly record struct NightComposeStart(bool Started, bool RewardGranted);

public interface INightSeaRepository
{
    Task<bool> HasAdultConsentAsync(long userId, DateTimeOffset nowUtc, CancellationToken ct);
    Task RevokeAdultAsync(long userId, DateTimeOffset revokedAtUtc, CancellationToken ct);
    Task<Guid> CreateAgeChallengeAsync(long userId, DateTimeOffset now, CancellationToken ct);
    Task<bool> ConfirmAgeChallengeAsync(long userId, Guid token, DateTimeOffset now, CancellationToken ct);
    Task<bool> TryGrantParticipationRewardAsync(long userId, DateOnly cycleDate, DateTimeOffset grantedAtUtc, CancellationToken ct);
    Task<NightComposeStart> TryStartNightComposeAsync(long userId, Guid draftId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> ToggleReminderSubscriptionAsync(long userId, DateTimeOffset changedAtUtc, CancellationToken ct);
    Task<bool> SetReminderSubscriptionAsync(long userId, bool enabled, DateTimeOffset changedAtUtc, CancellationToken ct, int? messageId = null);
    Task EnqueueOpenRemindersAsync(DateOnly cycleDate, DateTimeOffset availableAtUtc, CancellationToken ct);
    Task<bool> IsReminderActiveAsync(long userId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> CanSendClaimedReminderAsync(long notificationId, long userId, DateTimeOffset cycleStartUtc, DateTimeOffset nowUtc, CancellationToken ct);
}
