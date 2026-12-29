namespace Application.Risk;

public sealed record AdminReportAlert(long Id, long AdminUserId, Guid BottleId, string Reason, int DistinctReporterCount);
public sealed record ConversationRiskAlert(long Id, long AdminUserId, Guid MessageId, string Reason);

public interface IConversationRiskAlertRepository
{
    Task CancelConversationAlertAsync(long id, IReadOnlyCollection<long> replacements, CancellationToken ct);
    Task<IReadOnlyList<ConversationRiskAlert>> GetDueConversationAlertsAsync(DateTimeOffset now, CancellationToken ct);
    Task<bool> TryClaimConversationAlertAsync(long id, DateTimeOffset now, CancellationToken ct);
    Task<bool> CanDeliverConversationAlertAsync(long id, CancellationToken ct);
    Task CompleteConversationAlertAsync(long id, CancellationToken ct);
    Task RetryConversationAlertAsync(long id, DateTimeOffset now, CancellationToken ct);
    Task FailConversationAlertAsync(long id, CancellationToken ct);
}

public interface IAdminReportAlertRepository
{
    Task CancelAsync(long id, IReadOnlyCollection<long> replacements, CancellationToken ct);
    Task EnqueueAsync(long reporterUserId, Guid bottleId, string reason, int distinctReporterCount, IReadOnlyCollection<long> adminUserIds, DateTimeOffset nowUtc, CancellationToken ct);
    Task<IReadOnlyList<AdminReportAlert>> GetDueAsync(DateTimeOffset nowUtc, int take, CancellationToken ct);
    Task<bool> TryClaimAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> CanDeliverAsync(long id, CancellationToken ct);
    Task CompleteAsync(long id, DateTimeOffset sentAtUtc, CancellationToken ct);
    Task RetryAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task FailAsync(long id, CancellationToken ct);
}
