namespace Application.Administration;

public sealed record FeedbackNotification(long Id, long AdminUserId, long FeedbackId);

public interface IFeedbackNotificationRepository
{
    Task CancelFeedbackNotificationAsync(long id, IReadOnlyCollection<long> replacements, CancellationToken ct);
    Task<IReadOnlyList<FeedbackNotification>> GetDueFeedbackNotificationsAsync(DateTimeOffset now, int take, CancellationToken ct);
    Task<bool> TryClaimFeedbackNotificationAsync(long id, DateTimeOffset now, CancellationToken ct);
    Task CompleteFeedbackNotificationAsync(long id, CancellationToken ct);
    Task FailFeedbackNotificationAsync(long id, CancellationToken ct);
    Task RetryFeedbackNotificationAsync(long id, DateTimeOffset now, CancellationToken ct);
}
