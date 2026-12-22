using Application.Risk.Contracts;
using System.Collections.Concurrent;

namespace Infrastructure.Risk;

public sealed class InMemoryReportRepository : IReportRepository
{
    private readonly ConcurrentDictionary<(long ReporterId, long AuthorId, Guid BottleId, DateTimeOffset ReportedAt), byte> _events = new();

    public Task<bool> AddReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId, DateTimeOffset reportedAtUtc, CancellationToken ct)
    {
        return Task.FromResult(_events.TryAdd((reporterUserId, targetAuthorUserId, bottleId, reportedAtUtc), 0));
    }

    public Task<int> CountDistinctReportersAsync(long targetAuthorUserId, CancellationToken ct)
    {
        return Task.FromResult(_events.Keys.Where(x => x.AuthorId == targetAuthorUserId).Select(x => x.ReporterId).Distinct().Count());
    }

    public Task<int> CountDistinctReportersAsync(long targetAuthorUserId, Guid bottleId, CancellationToken ct)
        => Task.FromResult(_events.Keys.Where(x => x.AuthorId == targetAuthorUserId && x.BottleId == bottleId).Select(x => x.ReporterId).Distinct().Count());
}
