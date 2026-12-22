namespace Application.Administration;

public sealed record ProductAnalytics(
    int DailyActiveUsers,
    int RegisteredUsers,
    int DayOneCohortUsers,
    int DayOneRetainedUsers,
    int DaySevenCohortUsers,
    int DaySevenRetainedUsers,
    double AveragePickupsPerActiveUser,
    double AveragePublishesPerActiveUser,
    double ReplyRatePercent,
    double ReportRatePercent,
    int EngagementNotificationRecipients,
    int EngagementTimelineOpeners,
    double EngagementTimelineOpenRatePercent);

public interface IProductAnalyticsRepository
{
    Task<bool> RegisterUserAsync(long userId, DateTimeOffset registeredAtUtc, int starterPickupQuota, CancellationToken ct);
    Task RecordEventAsync(long userId, string eventName, Guid? bottleId, DateTimeOffset occurredAtUtc, CancellationToken ct);
    Task<ProductAnalytics> GetProductAnalyticsAsync(DateTimeOffset nowUtc, CancellationToken ct);
}
