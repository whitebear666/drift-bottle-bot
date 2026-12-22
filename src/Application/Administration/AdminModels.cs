using Domain.Bottles;
using Application.Bottles.Contracts;

namespace Application.Administration;

public sealed record AdminReport(Guid BottleId, string BottleNo, long AuthorUserId, long ReporterUserId, string Content, DateTimeOffset ReportedAtUtc, int DistinctReporterCount);
public sealed record AdminUserSummary(long UserId, int ActiveBottleCount, int ReportCount, int BlockCount, DateTimeOffset? BannedUntilUtc);
public sealed record AdminAuditEntry(long Id, long AdminUserId, string Action, string Target, string Details, DateTimeOffset CreatedAtUtc);
public sealed record AdminDashboard(int ActiveBottles, int PendingReports, int ActiveBans, int UsersWithState);
public sealed record UserFeedback(long Id, long UserId, string Category, string Content, DateTimeOffset CreatedAtUtc, bool IsResolved);

public interface IAdminRepository
{
    Task<IReadOnlyList<AdminReport>> ListReportsAsync(int skip, int take, CancellationToken ct);
    Task<bool> ReviewReportAsync(Guid bottleId, long authorUserId, long reviewerUserId, DateTimeOffset reviewedAtUtc, CancellationToken ct);
    Task<IReadOnlyList<Bottle>> SearchBottlesAsync(string query, int skip, int take, CancellationToken ct);
    Task<AdminUserSummary> GetUserSummaryAsync(long userId, CancellationToken ct);
    Task<AdminDashboard> GetDashboardAsync(DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> DeleteBottleAsync(Guid bottleId, DateTimeOffset deletedAtUtc, CancellationToken ct);
    Task AddAuditAsync(long adminUserId, string action, string target, string details, DateTimeOffset createdAtUtc, CancellationToken ct);
    Task<IReadOnlyList<AdminAuditEntry>> ListAuditAsync(int take, CancellationToken ct);
    Task<long> AddFeedbackAsync(long userId, string category, string content, DateTimeOffset createdAtUtc, CancellationToken ct);
    Task<IReadOnlyList<UserFeedback>> ListFeedbackAsync(int skip, int take, bool unresolvedOnly, CancellationToken ct);
    Task<bool> ResolveFeedbackAsync(long feedbackId, long adminUserId, DateTimeOffset resolvedAtUtc, CancellationToken ct);
    Task<IReadOnlyList<AdminPhotoBottle>> ListPhotoReviewQueueAsync(int skip, int take, CancellationToken ct);
    Task<bool> ResolvePhotoBottleAsync(Guid bottleId, bool publish, CancellationToken ct);
}
