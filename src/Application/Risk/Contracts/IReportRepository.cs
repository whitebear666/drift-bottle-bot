namespace Application.Risk.Contracts;

// Persists the report and bottle hold atomically.
public interface IAtomicReportHoldRepository : IReportRepository
{
    Task<bool> AddAuthorizedReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId,
        DateTimeOffset reportedAtUtc, CancellationToken ct, string reason, IReadOnlyCollection<long>? adminUserIds);
}

public interface IReportRepository
{
    // One report per reporter and bottle. A pending report may be upgraded to a
    // serious reason; a reviewed report cannot reopen an unchanged bottle.
    Task<bool> AddReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId, DateTimeOffset reportedAtUtc, CancellationToken ct, string reason = "other", IReadOnlyCollection<long>? adminUserIds = null);

    Task<int> CountDistinctReportersAsync(long targetAuthorUserId, CancellationToken ct);
    Task<int> CountDistinctReportersAsync(long targetAuthorUserId, Guid bottleId, CancellationToken ct);
}
