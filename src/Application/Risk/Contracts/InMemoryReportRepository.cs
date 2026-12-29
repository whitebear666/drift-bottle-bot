using Application.Risk.Contracts;
using System.Collections.Concurrent;

namespace Infrastructure.Risk;

public sealed class InMemoryReportRepository : IReportRepository
{
    private readonly ConcurrentDictionary<(long ReporterId, long AuthorId, Guid BottleId), string> _events = new();

    public Task<bool> AddReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId, DateTimeOffset reportedAtUtc, CancellationToken ct, string reason = "other", IReadOnlyCollection<long>? adminUserIds = null)
    {
        var key = (reporterUserId, targetAuthorUserId, bottleId);
        if (_events.TryAdd(key, reason)) return Task.FromResult(true);
        if (reason is not ("minor" or "violence")) return Task.FromResult(false);
        while (_events.TryGetValue(key, out var previous))
        {
            if (previous is "minor" or "violence") return Task.FromResult(false);
            if (_events.TryUpdate(key, reason, previous)) return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public Task<int> CountDistinctReportersAsync(long targetAuthorUserId, CancellationToken ct)
    {
        return Task.FromResult(_events.Keys.Where(x => x.AuthorId == targetAuthorUserId).Select(x => x.ReporterId).Distinct().Count());
    }

    public Task<int> CountDistinctReportersAsync(long targetAuthorUserId, Guid bottleId, CancellationToken ct)
        => Task.FromResult(_events.Keys.Where(x => x.AuthorId == targetAuthorUserId && x.BottleId == bottleId).Select(x => x.ReporterId).Distinct().Count());
}
