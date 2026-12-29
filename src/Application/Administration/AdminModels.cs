using Domain.Bottles;
using Application.Bottles.Contracts;

namespace Application.Administration;

public sealed record AdminReport(Guid BottleId, string BottleNo, long AuthorUserId, long ReporterUserId, string Content, DateTimeOffset ReportedAtUtc, int DistinctReporterCount, string Reasons, int Revision);
public sealed record AdminUserSummary(long UserId, int ActiveBottleCount, int ReportCount, int BlockCount, DateTimeOffset? BannedUntilUtc);
public sealed record AdminAuditEntry(long Id, long AdminUserId, string Action, string Target, string Details, DateTimeOffset CreatedAtUtc);
public sealed record AdminDashboard(int ActiveBottles, int PendingReports, int ActiveBans, int UsersWithState,
    int PendingSevereReportAlerts, DateTimeOffset? OldestSevereReportAlertUtc, int PendingOutboxDeliveries,
    int FailedConversationDeliveries = 0, int UncertainBlindExchanges = 0, int FailedStoryDeliveries = 0,
    int FailedFeedbackNotifications = 0, int FailedBlindNotifications = 0);
public sealed record UserFeedback(long Id, long UserId, string Category, string Content, DateTimeOffset CreatedAtUtc, bool IsResolved);
public sealed record AdminConversationReport(long Id, Guid MessageId, Guid ThreadId, string BottleNo, long SenderUserId, long ReporterUserId, string Reason, string Content, DateTimeOffset ReportedAtUtc);

public interface IAdminRepository
{
    Task<IReadOnlyList<AdminReport>> ListReportsAsync(int skip, int take, CancellationToken ct);
    Task<bool> ReviewReportAsync(Guid bottleId, long authorUserId, long reviewerUserId, DateTimeOffset reviewedAtUtc, CancellationToken ct, int? expectedRevision = null);
    Task<IReadOnlyList<Bottle>> SearchBottlesAsync(string query, int skip, int take, CancellationToken ct);
    Task<AdminUserSummary> GetUserSummaryAsync(long userId, CancellationToken ct);
    Task<AdminDashboard> GetDashboardAsync(DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> DeleteBottleAsync(Guid bottleId, DateTimeOffset deletedAtUtc, CancellationToken ct);
    Task<bool> DeleteBottleWithAuditAsync(Guid bottleId, long adminId, DateTimeOffset at, CancellationToken ct);
    Task SetBanWithAuditAsync(long userId, DateTimeOffset? until, string reason, long adminId, DateTimeOffset at, CancellationToken ct);
    Task AddAuditAsync(long adminUserId, string action, string target, string details, DateTimeOffset createdAtUtc, CancellationToken ct);
    Task<IReadOnlyList<AdminAuditEntry>> ListAuditAsync(int take, CancellationToken ct);
    Task<long> AddFeedbackAsync(long userId, string category, string content, DateTimeOffset createdAtUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null);
    Task<long> SubmitFeedbackDraftAsync(long userId, string content, int messageId, DateTimeOffset createdAtUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds);
    Task<IReadOnlyList<UserFeedback>> ListFeedbackAsync(int skip, int take, bool unresolvedOnly, CancellationToken ct);
    Task<bool> ResolveFeedbackAsync(long feedbackId, long adminUserId, DateTimeOffset resolvedAtUtc, CancellationToken ct);
    Task<bool> ResolveFeedbackWithAuditAsync(long feedbackId, long adminId, DateTimeOffset at, CancellationToken ct);
    Task<IReadOnlyList<AdminPhotoBottle>> ListPhotoReviewQueueAsync(int skip, int take, CancellationToken ct);
    Task<bool> ResolvePhotoBottleAsync(Guid bottleId, bool publish, CancellationToken ct);
    Task<bool> ResolvePhotoWithAuditAsync(Guid bottleId, bool publish, long adminId, DateTimeOffset at, CancellationToken ct);
    Task<bool> AddConversationReportAsync(long reporterUserId, Guid messageId, string reason, DateTimeOffset reportedAtUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null);
    Task<IReadOnlyList<AdminConversationReport>> ListConversationReportsAsync(int skip, int take, CancellationToken ct);
    Task<bool> ResolveConversationReportAsync(long reportId, long reviewerUserId, bool deleteMessage, DateTimeOffset reviewedAtUtc, CancellationToken ct);
}
