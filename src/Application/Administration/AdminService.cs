using Application.Bottles.Contracts;
using Application.Common;
using Application.Risk.Contracts;

namespace Application.Administration;

public sealed class AdminService
{
    private readonly IAdminRepository _admin;
    private readonly IProductAnalyticsRepository _analytics;
    private readonly IClock _clock;

    public AdminService(IAdminRepository admin, IProductAnalyticsRepository analytics, IBanRepository bans, IClock clock)
    {
        _admin = admin;
        _analytics = analytics;
        _clock = clock;
    }

    public Task<AdminDashboard> GetDashboardAsync(CancellationToken ct) => _admin.GetDashboardAsync(_clock.UtcNow, ct);
    public Task<ProductAnalytics> GetProductAnalyticsAsync(CancellationToken ct) => _analytics.GetProductAnalyticsAsync(_clock.UtcNow, ct);
    public Task<IReadOnlyList<AdminPhotoBottle>> ListPhotoReviewQueueAsync(int page, int pageSize, CancellationToken ct)
        => _admin.ListPhotoReviewQueueAsync(Paging.Offset(page, Math.Clamp(pageSize, 1, 50)), Math.Clamp(pageSize, 1, 50), ct);
    public async Task ResolvePhotoBottleAsync(long adminUserId, Guid bottleId, bool publish, CancellationToken ct)
    {
        if (!await _admin.ResolvePhotoWithAuditAsync(bottleId, publish, adminUserId, _clock.UtcNow, ct)) throw new InvalidOperationException("图片瓶子已处理或不存在。");
    }
    public Task<IReadOnlyList<AdminReport>> ListReportsAsync(int page, int pageSize, CancellationToken ct)
        => _admin.ListReportsAsync(Paging.Offset(page, Math.Clamp(pageSize, 1, 50)), Math.Clamp(pageSize, 1, 50), ct);

    public async Task ReviewReportAsync(long adminUserId, Guid bottleId, long authorUserId, CancellationToken ct, int expectedRevision)
    {
        if (!await _admin.ReviewReportAsync(bottleId, authorUserId, adminUserId, _clock.UtcNow, ct, expectedRevision))
            throw new InvalidOperationException("举报已变化或已处理，请刷新审核队列。");
    }
    public Task<IReadOnlyList<Domain.Bottles.Bottle>> SearchBottlesAsync(string query, int page, int pageSize, CancellationToken ct)
        => _admin.SearchBottlesAsync(query.Trim(), Paging.Offset(page, Math.Clamp(pageSize, 1, 50)), Math.Clamp(pageSize, 1, 50), ct);
    public Task<AdminUserSummary> GetUserAsync(long userId, CancellationToken ct) => _admin.GetUserSummaryAsync(userId, ct);
    public Task<IReadOnlyList<AdminAuditEntry>> ListAuditAsync(int take, CancellationToken ct) => _admin.ListAuditAsync(Math.Clamp(take, 1, 100), ct);
    public Task<long> SubmitFeedbackAsync(long userId, string category, string content, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(content) || content.Trim().Length > 2000)
            throw new InvalidOperationException("反馈内容不能为空且不能超过 2000 字。");
        return _admin.AddFeedbackAsync(userId, category.Trim(), content.Trim(), _clock.UtcNow, ct, adminIds);
    }

    public Task<long> SubmitFeedbackDraftAsync(long userId, string content, int messageId, CancellationToken ct, IReadOnlyCollection<long>? adminIds)
    {
        if (userId <= 0 || messageId <= 0 || string.IsNullOrWhiteSpace(content) || content.Trim().Length > 2000)
            throw new InvalidOperationException("反馈内容不能为空且不能超过 2000 字。");
        return _admin.SubmitFeedbackDraftAsync(userId, content.Trim(), messageId, _clock.UtcNow, ct, adminIds);
    }
    public Task<IReadOnlyList<UserFeedback>> ListFeedbackAsync(int page, int pageSize, bool unresolvedOnly, CancellationToken ct)
        => _admin.ListFeedbackAsync(Paging.Offset(page, Math.Clamp(pageSize, 1, 50)), Math.Clamp(pageSize, 1, 50), unresolvedOnly, ct);
    public async Task ReportConversationMessageAsync(long reporterUserId, Guid messageId, string reason, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null)
    {
        if (reporterUserId <= 0 || messageId == Guid.Empty || reason is not ("harassment" or "minor" or "violence" or "other"))
            throw new InvalidOperationException("举报信息无效。请重新选择举报原因。");
        if (!await _admin.AddConversationReportAsync(reporterUserId, messageId, reason, _clock.UtcNow, ct, adminIds))
            throw new InvalidOperationException("无法举报此消息，或你已举报过。");
    }
    public Task<IReadOnlyList<AdminConversationReport>> ListConversationReportsAsync(int page, int pageSize, CancellationToken ct)
        => _admin.ListConversationReportsAsync(Paging.Offset(page, Math.Clamp(pageSize, 1, 50)), Math.Clamp(pageSize, 1, 50), ct);
    public async Task ResolveConversationReportAsync(long adminId, long reportId, bool deleteMessage, CancellationToken ct)
    {
        if (!await _admin.ResolveConversationReportAsync(reportId, adminId, deleteMessage, _clock.UtcNow, ct))
            throw new InvalidOperationException("举报已处理或不存在。");
    }
    public async Task ResolveFeedbackAsync(long adminId, long feedbackId, CancellationToken ct)
    {
        if (!await _admin.ResolveFeedbackWithAuditAsync(feedbackId, adminId, _clock.UtcNow, ct)) throw new InvalidOperationException("反馈不存在或已处理。");
    }

    public async Task DeleteBottleAsync(long adminUserId, Guid bottleId, CancellationToken ct)
    {
        if (!await _admin.DeleteBottleWithAuditAsync(bottleId, adminUserId, _clock.UtcNow, ct))
            throw new InvalidOperationException("瓶子不存在或已删除。");
    }

    public async Task BanUserAsync(long adminUserId, long userId, int days, string reason, CancellationToken ct)
    {
        if (userId <= 0 || days is < 1 or > 3650) throw new ArgumentOutOfRangeException(nameof(days), "用户 ID 或封禁天数无效。");
        var now = _clock.UtcNow;
        var until = now.AddDays(days);
        await _admin.SetBanWithAuditAsync(userId, until, string.IsNullOrWhiteSpace(reason) ? "管理员操作" : reason.Trim(), adminUserId, now, ct);
    }

    public async Task UnbanUserAsync(long adminUserId, long userId, CancellationToken ct)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        await _admin.SetBanWithAuditAsync(userId, null, "管理员解除封禁", adminUserId, _clock.UtcNow, ct);
    }

    public async Task RecordAsync(long adminUserId, string action, string target, string details, CancellationToken ct)
        => await _admin.AddAuditAsync(adminUserId, action, target, details, _clock.UtcNow, ct);
}
