namespace Application.Risk.Contracts;

public interface IReportRepository
{
    // Reporter counts are distinct per author or bottle; a later event after review can start a new review cycle.
    Task<bool> AddReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId, DateTimeOffset reportedAtUtc, CancellationToken ct);

    Task<int> CountDistinctReportersAsync(long targetAuthorUserId, CancellationToken ct);
    Task<int> CountDistinctReportersAsync(long targetAuthorUserId, Guid bottleId, CancellationToken ct);
}
