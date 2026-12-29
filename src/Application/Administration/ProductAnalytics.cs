namespace Application.Administration;

public sealed record AuthorReturnCohort(int Authors, int Returned)
{
    public double? Percent => Authors == 0 ? null : 100d * Returned / Authors;
}

public sealed record AuthorReturnComparison(DateOnly RolloutDateUtc, AuthorReturnCohort Before, AuthorReturnCohort After)
{
    public double? ChangePercentagePoints => Before.Percent is { } before && After.Percent is { } after ? after - before : null;
}

public sealed record ProductAnalytics(
    int DailyActiveUsers,
    int RegisteredUsers,
    int DayOneCohortUsers,
    int DayOneRetainedUsers,
    int DaySevenCohortUsers,
    int DaySevenRetainedUsers,
    double AveragePickupsPerActiveUser,
    double AveragePublishesPerActiveUser,
    int MatureReplyPickups,
    int MatureReplyConverters,
    double ReplyRatePercent,
    double ReportRatePercent,
    int EngagementNotificationRecipients,
    int EngagementTimelineOpeners,
    double EngagementTimelineOpenRatePercent,
    int SevenDayBottleActivityEvents,
    int SevenDayNightSeaEvents,
    int SevenDayNightSeaPickupAttempts,
    int SevenDayNightSeaEmptyPickups,
    double NightSeaActivityPercent,
    double NightSeaPoolEmptyRatePercent,
    int MatureStoryPickups,
    int MatureStoryContinuers,
    double StoryContinuationRatePercent,
    int SevenDayInteractionActions,
    int SevenDayNightWindowActions,
    double NightWindowActionPercent,
    int FirstPublishMatureAuthors,
    int FirstPublishNextDayAuthors,
    double FirstPublishNextDayReturnPercent,
    int PublishedBottlesInReportWindow,
    int ReportedBottlesInReportWindow);

public interface IProductAnalyticsRepository
{
    Task<bool> RegisterUserAsync(long userId, DateTimeOffset registeredAtUtc, int starterPickupQuota, CancellationToken ct);
    Task RecordEventAsync(long userId, string eventName, Guid? bottleId, DateTimeOffset occurredAtUtc, CancellationToken ct);
    Task<bool> RecordNotificationTimelineOpenAsync(long userId, string eventName, DateTimeOffset occurredAtUtc, CancellationToken ct);
    Task<ProductAnalytics> GetProductAnalyticsAsync(DateTimeOffset nowUtc, CancellationToken ct);
}
