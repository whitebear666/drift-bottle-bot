using Application.Bottles.Contracts;
using Application.Common;
using Application.Risk.Contracts;
using Application.Users.Contracts;

namespace Application.Risk;

public sealed class ModerationService
{
    private const int ReportEscalationThreshold = 6;

    private readonly IClock _clock;
    private readonly IBottleRepository _bottles;
    private readonly IUserStateRepository _users;
    private readonly IReportRepository _reports;
    private readonly IUserBlockRepository _blocks;
    private readonly IBanRepository _bans;
    private readonly IPickupRepository _pickups;

    public ModerationService(
        IClock clock,
        IBottleRepository bottles,
        IUserStateRepository users,
        IReportRepository reports,
        IUserBlockRepository blocks,
        IBanRepository bans,
        IPickupRepository? pickups = null)
    {
        _clock = clock;
        _bottles = bottles;
        _users = users;
        _reports = reports;
        _blocks = blocks;
        _bans = bans;
        _pickups = pickups ?? bottles as IPickupRepository
            ?? throw new ArgumentException("A pickup repository is required.", nameof(pickups));
    }

    public async Task EnsureNotBannedAsync(long userId, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var until = await _bans.GetBannedUntilAsync(userId, ct);
        if (until is { } u && u > now)
            throw new InvalidOperationException(Application.Common.BeijingTime.BanMessage(u));
    }

    public async Task<(bool Added, int DistinctReporters, bool Escalated)> ReportBottleAsync(long reporterUserId, Guid bottleId, CancellationToken ct, string reason = "other", IReadOnlyCollection<long>? adminUserIds = null)
    {
        await EnsureNotBannedAsync(reporterUserId, ct);

        var bottle = await _bottles.GetByIdAsync(bottleId, ct);
        if (bottle is null || bottle.IsDeleted)
            throw new InvalidOperationException("瓶子不存在或已删除。");

        if (bottle.AuthorUserId == reporterUserId)
            throw new InvalidOperationException("不能举报自己的瓶子。");
        if (!await _pickups.HasPickedAsync(reporterUserId, bottleId, ct))
            throw new InvalidOperationException("请先捞到这个瓶子，再提交举报。");

        var now = _clock.UtcNow;

        if (reason is not ("minor" or "violence" or "harassment" or "other"))
            throw new InvalidOperationException("无效的举报理由。");
        var added = _reports is IAtomicReportHoldRepository atomic
            ? await atomic.AddAuthorizedReportAsync(reporterUserId, bottle.AuthorUserId, bottleId, now, ct, reason, adminUserIds)
            : await _reports.AddReportAsync(reporterUserId, bottle.AuthorUserId, bottleId, now, ct, reason, adminUserIds);
        if (added && _reports is not IAtomicReportHoldRepository)
            await _bottles.SetModerationHoldAsync(bottleId, true, now, ct);
        var cnt = await _reports.CountDistinctReportersAsync(bottle.AuthorUserId, bottleId, ct);
        return (added, cnt, cnt >= ReportEscalationThreshold);
    }

    public async Task<(bool Added, int DistinctBlockers, bool Purged, bool Banned)> BlockBottleAuthorAsync(long blockerUserId, Guid bottleId, CancellationToken ct)
    {
        var bottle = await _bottles.GetByIdAsync(bottleId, ct);
        if (bottle is null || bottle.IsDeleted)
            throw new InvalidOperationException("瓶子不存在或已删除。");

        if (bottle.AuthorUserId == blockerUserId)
            throw new InvalidOperationException("不能拉黑自己。");
        if (!await _pickups.HasPickedAsync(blockerUserId, bottleId, ct))
            throw new InvalidOperationException("请先捞到这个瓶子，再拉黑作者。");

        return await BlockUserAsync(blockerUserId, bottle.AuthorUserId, ct);
    }

    public async Task<(bool Added, int DistinctBlockers, bool Purged, bool Banned)> BlockUserAsync(long blockerUserId, long blockedUserId, CancellationToken ct)
    {
        // Personal safety controls remain available during a ban.
        if (blockerUserId <= 0 || blockedUserId <= 0 || blockerUserId == blockedUserId)
            throw new InvalidOperationException("不能拉黑无效用户或自己。");

        var now = _clock.UtcNow;

        // The relational block is authoritative for both pickup and conversation checks.
        var addedToRepo = await _blocks.AddBlockAsync(blockerUserId, blockedUserId, now, ct);

        // Keep the user-state copy for the pickup query's existing fast path.
        await _users.AddBlockedUserAsync(blockerUserId, blockedUserId, ct);
        var added = addedToRepo;

        var cnt = await _blocks.CountDistinctBlockersAsync(blockedUserId, ct);

        // A personal block is not evidence for a global penalty. Only admins may impose one.
        return (added, cnt, false, false);
    }
}
