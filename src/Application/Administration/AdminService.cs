using Application.Bottles.Contracts;
using Application.Common;
using Application.Risk.Contracts;

namespace Application.Administration;

public sealed class AdminService
{
    private readonly IAdminRepository _admin;
    private readonly IProductAnalyticsRepository _analytics;
    private readonly IBanRepository _bans;
    private readonly IClock _clock;

    public AdminService(IAdminRepository admin, IProductAnalyticsRepository analytics, IBanRepository bans, IClock clock)
    {
        _admin = admin;
        _analytics = analytics;
        _bans = bans;
        _clock = clock;
    }

    public Task<AdminDashboard> GetDashboardAsync(CancellationToken ct) => _admin.GetDashboardAsync(_clock.UtcNow, ct);
    public Task<ProductAnalytics> GetProductAnalyticsAsync(CancellationToken ct) => _analytics.GetProductAnalyticsAsync(_clock.UtcNow, ct);
    public Task<IReadOnlyList<AdminPhotoBottle>> ListPhotoReviewQueueAsync(int page, int pageSize, CancellationToken ct)
        => _admin.ListPhotoReviewQueueAsync((Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 50), Math.Clamp(pageSize, 1, 50), ct);
    public async Task ResolvePhotoBottleAsync(long adminUserId, Guid bottleId, bool publish, CancellationToken ct)
    {
        if (!await _admin.ResolvePhotoBottleAsync(bottleId, publish, ct)) throw new InvalidOperationException("图片瓶子已处理或不存在。");
        await _admin.AddAuditAsync(adminUserId, publish ? "photo.release" : "photo.delete", bottleId.ToString("D"), publish ? "管理员审核后公开" : "管理员删除隔离图片瓶", _clock.UtcNow, ct);
    }
    public Task<IReadOnlyList<AdminReport>> ListReportsAsync(int page, int pageSize, CancellationToken ct)
        => _admin.ListReportsAsync((Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 50), Math.Clamp(pageSize, 1, 50), ct);

    public async Task ReviewReportAsync(long adminUserId, Guid bottleId, long authorUserId, CancellationToken ct)
    {
        if (!await _admin.ReviewReportAsync(bottleId, authorUserId, adminUserId, _clock.UtcNow, ct))
            throw new InvalidOperationException("举报已处理或找不到对应记录。");
        await _admin.AddAuditAsync(adminUserId, "report.review", bottleId.ToString("D"), "审核完成，保留瓶子", _clock.UtcNow, ct);
    }
    public Task<IReadOnlyList<Domain.Bottles.Bottle>> SearchBottlesAsync(string query, int page, int pageSize, CancellationToken ct)
        => _admin.SearchBottlesAsync(query.Trim(), (Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 50), Math.Clamp(pageSize, 1, 50), ct);
    public Task<AdminUserSummary> GetUserAsync(long userId, CancellationToken ct) => _admin.GetUserSummaryAsync(userId, ct);
    public Task<IReadOnlyList<AdminAuditEntry>> ListAuditAsync(int take, CancellationToken ct) => _admin.ListAuditAsync(Math.Clamp(take, 1, 100), ct);
    public Task<long> SubmitFeedbackAsync(long userId, string category, string content, CancellationToken ct)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(content) || content.Trim().Length > 2000)
            throw new InvalidOperationException("反馈内容不能为空且不能超过 2000 字。");
        return _admin.AddFeedbackAsync(userId, category.Trim(), content.Trim(), _clock.UtcNow, ct);
    }
    public Task<IReadOnlyList<UserFeedback>> ListFeedbackAsync(int page, int pageSize, bool unresolvedOnly, CancellationToken ct)
        => _admin.ListFeedbackAsync((Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 50), Math.Clamp(pageSize, 1, 50), unresolvedOnly, ct);
    public async Task ResolveFeedbackAsync(long adminId, long feedbackId, CancellationToken ct)
    {
        if (!await _admin.ResolveFeedbackAsync(feedbackId, adminId, _clock.UtcNow, ct)) throw new InvalidOperationException("反馈不存在或已处理。");
        await _admin.AddAuditAsync(adminId, "feedback.resolve", feedbackId.ToString(), "标记反馈已处理", _clock.UtcNow, ct);
    }

    public async Task DeleteBottleAsync(long adminUserId, Guid bottleId, CancellationToken ct)
    {
        if (!await _admin.DeleteBottleAsync(bottleId, _clock.UtcNow, ct))
            throw new InvalidOperationException("瓶子不存在或已删除。");
        await _admin.AddAuditAsync(adminUserId, "bottle.delete", bottleId.ToString("D"), "管理员软删除瓶子", _clock.UtcNow, ct);
    }

    public async Task BanUserAsync(long adminUserId, long userId, int days, string reason, CancellationToken ct)
    {
        if (userId <= 0 || days is < 1 or > 3650) throw new ArgumentOutOfRangeException(nameof(days), "用户 ID 或封禁天数无效。");
        var until = _clock.UtcNow.AddDays(days);
        await _bans.BanAsync(userId, until, string.IsNullOrWhiteSpace(reason) ? "管理员操作" : reason.Trim(), ct);
        await _admin.AddAuditAsync(adminUserId, "user.ban", userId.ToString(), $"{days} 天；{reason}", _clock.UtcNow, ct);
    }

    public async Task UnbanUserAsync(long adminUserId, long userId, CancellationToken ct)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        await _bans.UnbanAsync(userId, ct);
        await _admin.AddAuditAsync(adminUserId, "user.unban", userId.ToString(), "管理员解除封禁", _clock.UtcNow, ct);
    }

    public async Task RecordAsync(long adminUserId, string action, string target, string details, CancellationToken ct)
        => await _admin.AddAuditAsync(adminUserId, action, target, details, _clock.UtcNow, ct);
}
