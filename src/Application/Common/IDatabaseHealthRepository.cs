namespace Application.Common;

public interface IDatabaseHealthRepository
{
    Task<bool> IsDatabaseReadyAsync(CancellationToken ct);
    Task<int> GetPendingOutboxDeliveriesAsync(CancellationToken ct);
    Task<int> GetDueOutboxDeliveriesAsync(DateTimeOffset nowUtc, CancellationToken ct);
    Task<int> GetUncertainBlindExchangesAsync(CancellationToken ct);
    Task<int> GetFailedBlindPortalNoticesAsync(DateTimeOffset nowUtc, CancellationToken ct);
    Task<int> GetExpiredBlindReviewCopiesAsync(DateTimeOffset nowUtc, CancellationToken ct);
    Task<int> GetStalledBlindReviewCopiesAsync(DateTimeOffset nowUtc, CancellationToken ct);
    Task<int> GetOverdueBlindUploadAttemptsAsync(DateTimeOffset cutoffUtc, CancellationToken ct);
    Task<int> GetModeratorBlindExchangesAsync(IReadOnlyCollection<long> moderatorIds, CancellationToken ct);
    Task<int> GetOverdueSevereReportAlertsAsync(DateTimeOffset cutoffUtc, CancellationToken ct);
    Task<int> GetFailedNotificationDeliveriesAsync(CancellationToken ct);
}
