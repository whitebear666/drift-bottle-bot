namespace Application.Administration;

public sealed record BottleTimelineEvent(Guid BottleId, string BottleNo, string EventType, string ActorAlias, DateTimeOffset OccurredAtUtc);
public sealed record EngagementNotification(long Id, long RecipientUserId, string NotificationType, DateTimeOffset BucketStartUtc);
public sealed record EngagementSummary(int PickupCount, int LikeCount, bool HasHeld = false);

public interface IBottleActivityRepository
{
    Task RecordBottleEventAsync(long actorUserId, Guid bottleId, string eventType, DateTimeOffset occurredAtUtc, CancellationToken ct);
    Task<IReadOnlyList<BottleTimelineEvent>> ListAuthorTimelineAsync(long authorUserId, int skip, int take, CancellationToken ct);
    Task<IReadOnlyList<EngagementNotification>> GetDueNotificationsAsync(DateTimeOffset nowUtc, int take, CancellationToken ct);
    Task<bool> TryClaimNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<EngagementSummary> GetEngagementSummaryAsync(long authorUserId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct);
    Task CompleteNotificationAsync(long notificationId, DateTimeOffset sentAtUtc, CancellationToken ct);
    Task CancelNotificationAsync(long notificationId, CancellationToken ct);
    Task DeferNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct);
    Task RetryNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct);
}
