using Application.Common;

namespace Application.BlindExchange;

public sealed class BlindExchangeService
{
    private readonly IBlindExchangeRepository _repository;
    private readonly IClock _clock;
    private readonly BlindExchangeOptions _options;
    private readonly IReadOnlyCollection<long> _adminIds;

    public BlindExchangeService(IBlindExchangeRepository repository, IClock clock, BlindExchangeOptions options, IReadOnlyCollection<long>? adminIds = null)
    {
        _repository = repository;
        _clock = clock;
        _options = options;
        _adminIds = adminIds ?? [];
    }

    public bool Enabled => _options.Enabled;
    public bool IsModerator(long userId) => _adminIds.Contains(userId);

    public string? ParticipantPortalUrl(Guid exchangeId)
        => _options.Enabled && !string.IsNullOrWhiteSpace(_options.ParticipantPortalUrl)
            ? $"{_options.ParticipantPortalUrl}?exchangeId={exchangeId:D}" : null;

    public Task<long?> BeginReviewUploadAsync(Guid exchangeId, long userId, long reviewerId, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureAdmin(reviewerId);
        return _repository.BeginReviewUploadAsync(exchangeId, userId, reviewerId, _clock.UtcNow, ct);
    }

    public Task FinishReviewUploadAsync(long attemptId, int messageId, CancellationToken ct)
        => _repository.FinishReviewUploadAsync(attemptId, messageId, _clock.UtcNow, ct);

    public Task<long?> BeginReviewPreviewAsync(Guid exchangeId, long userId, long reviewerId, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureAdmin(reviewerId);
        return _repository.BeginReviewPreviewAsync(exchangeId, userId, reviewerId, _clock.UtcNow, ct);
    }

    public Task FinishReviewPreviewAsync(long attemptId, int messageId, CancellationToken ct)
        => _repository.FinishReviewPreviewAsync(attemptId, messageId, _clock.UtcNow, ct);

    public Task<bool> CancelForbiddenReviewPreviewAsync(long attemptId, CancellationToken ct)
        => _repository.CancelForbiddenReviewPreviewAsync(attemptId, ct);

    public Task<bool> CancelForbiddenReviewUploadAsync(long attemptId, CancellationToken ct)
        => _repository.CancelForbiddenReviewUploadAsync(attemptId, ct);

    public Task CompleteReviewUploadCleanupAsync(long attemptId, int messageId, CancellationToken ct)
        => _repository.CompleteReviewUploadCleanupAsync(attemptId, messageId, ct);

    public Task RecordReviewCopyAsync(Guid exchangeId, long userId, long chatId, int messageId, CancellationToken ct)
        => _repository.RecordReviewCopyAsync(exchangeId, userId, chatId, messageId, _clock.UtcNow, ct);

    public Task<IReadOnlyList<BlindExchangeReport>> ListReportsAsync(CancellationToken ct, int page = 1)
        => _repository.ListReportsAsync(50, ct, Paging.Offset(page, 50));

    public async Task ResolveReportAsync(long reportId, long adminId, string expectedReason, CancellationToken ct)
    {
        EnsureAdmin(adminId);
        if (!await _repository.ResolveReportAsync(reportId, adminId, _clock.UtcNow, ct, expectedReason))
            throw new InvalidOperationException("举报已变化或已审核，请重新查看。");
    }

    public async Task ReportAsync(Guid exchangeId, long userId, string reason, CancellationToken ct)
    {
        if (reason is not ("consent" or "minor" or "other"))
            throw new InvalidOperationException("举报理由无效。");
        if (!await _repository.ReportAsync(exchangeId, userId, reason, _clock.UtcNow, ct, _adminIds))
            throw new InvalidOperationException("无法举报此交换，或你已提交过举报。");
    }

    public Task<int> CountInvitesAsync(CancellationToken ct) => _repository.CountInvitesAsync(ct);
    public Task<IReadOnlyList<BlindInviteInfo>> ListInvitesAsync(CancellationToken ct) => _repository.ListInvitesAsync(ct);

    public async Task RevokeInviteAsync(long adminId, long userId, CancellationToken ct)
    {
        EnsureAdmin(adminId);
        if (!await _repository.RevokeInviteAsync(adminId, userId, _clock.UtcNow, ct))
            throw new InvalidOperationException("邀请不存在或已撤销。");
    }

    public async Task ResetClosedExchangeAsync(Guid exchangeId, long adminId, bool deliveryChecked, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureAdmin(adminId);
        if (!deliveryChecked) throw new InvalidOperationException("请先核查双方实际收取情况，再确认释放配对。");
        if (!await _repository.ResetClosedExchangeAsync(exchangeId, adminId, _clock.UtcNow, ct))
            throw new InvalidOperationException("仅可重置已关闭且无待审风险举报的交换。");
    }

    public Task<bool> HasUnacceptedInviteAsync(long userId, CancellationToken ct)
    {
        if (!_options.Enabled || _adminIds.Contains(userId)) return Task.FromResult(false);
        return _repository.HasUnacceptedInviteAsync(userId, ct);
    }

    public Task<bool> HasWaitingInviteAsync(long userId, CancellationToken ct)
    {
        if (userId <= 0) return Task.FromResult(false);
        return _repository.HasWaitingInviteAsync(userId, ct);
    }

    public async Task InviteAsync(long adminUserId, long userId, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureAdmin(adminUserId);
        if (userId <= 0 || userId == adminUserId) throw new InvalidOperationException("邀请用户 ID 无效。");
        if (_adminIds.Contains(userId)) throw new InvalidOperationException("审核管理员不能参加盲盒交换。");
        await _repository.InviteAsync(adminUserId, userId, _clock.UtcNow, ct);
    }

    public Task<string?> GetInviteTokenAsync(long userId, CancellationToken ct)
        => userId <= 0 ? Task.FromResult<string?>(null) : _repository.GetInviteTokenAsync(userId, ct);

    public async Task<Guid?> AcceptInviteAsync(long userId, bool adultAndOwnImageConfirmed, string inviteToken, CancellationToken ct)
    {
        EnsureEnabled();
        if (_adminIds.Contains(userId)) throw new InvalidOperationException("审核管理员不能参加盲盒交换。");
        if (!adultAndOwnImageConfirmed) throw new InvalidOperationException("请先确认已满 18 周岁，且仅提交本人照片。");
        if (string.IsNullOrEmpty(inviteToken) || inviteToken.Length != 32 || !inviteToken.All(Uri.IsHexDigit)) throw new InvalidOperationException("邀请确认已失效，请重新发送 /start。");
        return await _repository.AcceptInviteAsync(userId, "blind-own-photo-consent-v2", _clock.UtcNow, ct, inviteToken, _adminIds);
    }

    public async Task CancelWaitingConsentAsync(long userId, string inviteToken, CancellationToken ct)
    {
        if (userId <= 0) throw new InvalidOperationException("用户状态无效。");
        if (string.IsNullOrEmpty(inviteToken) || inviteToken.Length != 32 || !inviteToken.All(Uri.IsHexDigit) ||
            !await _repository.CancelWaitingConsentAsync(userId, inviteToken, _clock.UtcNow, ct))
            throw new InvalidOperationException("等待状态已变化，请通过 /start 查看当前交换并撤回。");
    }

    public Task<BlindExchangeSession?> GetCurrentAsync(long userId, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureParticipant(userId);
        return _repository.GetCurrentAsync(userId, _clock.UtcNow, ct);
    }

    public Task<BlindExchangeSession?> GetSafetySessionAsync(long userId, CancellationToken ct)
        => userId <= 0
            ? Task.FromResult<BlindExchangeSession?>(null)
            : _repository.GetCurrentAsync(userId, _clock.UtcNow, ct);

    public async Task EnsureCanSubmitPhotoAsync(Guid exchangeId, long userId, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureParticipant(userId);
        await EnsurePairEligibleAsync(exchangeId, userId, ct);
        if (!await _repository.CanSubmitPhotoAsync(exchangeId, userId, _clock.UtcNow, ct))
            throw new InvalidOperationException("交换已结束、照片已提交，或当前无法参与。");
    }

    public async Task SubmitPhotoAsync(Guid exchangeId, long userId, string sanitizedFileId, string sha256, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureParticipant(userId);
        await EnsurePairEligibleAsync(exchangeId, userId, ct);
        if (string.IsNullOrWhiteSpace(sanitizedFileId) || sanitizedFileId.Length > 512 || string.IsNullOrWhiteSpace(sha256) || sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
            throw new InvalidOperationException("图片信息无效，请重新提交。");
        await _repository.SubmitPhotoAsync(exchangeId, userId, sanitizedFileId, sha256, _clock.UtcNow, ct);
    }

    public async Task EnsureUniquePhotoAsync(Guid exchangeId, string sha256, CancellationToken ct)
    {
        EnsureEnabled();
        if (await _repository.IsDuplicatePhotoAsync(exchangeId, sha256, ct))
            throw new InvalidOperationException("本次交换不能使用重复照片。");
    }

    public async Task<IReadOnlyList<BlindExchangeReviewItem>> ListReviewQueueAsync(long adminUserId, CancellationToken ct, int page = 1)
    {
        EnsureEnabled();
        EnsureAdmin(adminUserId);
        return await _repository.ListReviewQueueAsync(50, ct, adminUserId, Paging.Offset(page, 50));
    }

    public async Task<bool> CanReviewPhotoAsync(long adminUserId, Guid exchangeId, long userId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!_adminIds.Contains(adminUserId)) return false;
        return await _repository.GetReviewPhotoFileIdAsync(exchangeId, userId, ct, adminUserId) is not null;
    }

    public Task<BlindAuthorizedPhoto?> GetReviewPhotoAsync(long adminUserId, Guid exchangeId, long userId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!_adminIds.Contains(adminUserId)) return Task.FromResult<BlindAuthorizedPhoto?>(null);
        return _repository.GetReviewPhotoAsync(exchangeId, userId, ct, adminUserId);
    }

    public Task<string?> IssueReviewApprovalAsync(long adminId, Guid exchangeId, long userId, string reviewedSha256, CancellationToken ct)
    {
        EnsureEnabled();
        if (!_adminIds.Contains(adminId)) return Task.FromResult<string?>(null);
        return _repository.IssueReviewApprovalAsync(adminId, exchangeId, userId, _clock.UtcNow, ct, reviewedSha256);
    }

    public Task<string?> GetReviewApprovalAsync(long adminId, Guid exchangeId, long userId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!_adminIds.Contains(adminId)) return Task.FromResult<string?>(null);
        return _repository.GetReviewApprovalAsync(adminId, exchangeId, userId, _clock.UtcNow, ct);
    }

    public Task<bool> ApproveWithTokenAsync(long adminId, string token, CancellationToken ct, BlindReviewChecks checks = BlindReviewChecks.None)
    {
        EnsureEnabled();
        EnsureAdmin(adminId);
        return _repository.ApproveWithTokenAsync(adminId, token, _clock.UtcNow, ct, checks);
    }

    public Task<BlindReviewChecks?> RecordReviewCheckAsync(long adminId, string token, BlindReviewChecks check, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureAdmin(adminId);
        if (adminId <= 0) return Task.FromResult<BlindReviewChecks?>(null);
        return _repository.RecordReviewCheckAsync(adminId, token, check, _clock.UtcNow, ct);
    }

    public async Task ReviewPhotoAsync(long adminUserId, Guid exchangeId, long userId, bool approve, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureAdmin(adminUserId);
        if (approve) throw new InvalidOperationException("批准照片需要有效的审核凭据。");
        if (!await _repository.ReviewPhotoAsync(adminUserId, exchangeId, userId, approve, _clock.UtcNow, ct))
            throw new InvalidOperationException("图片已审核、交换已结束或记录不存在。");
    }

    public async Task ConfirmRevealAsync(long userId, Guid exchangeId, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureParticipant(userId);
        await EnsurePairEligibleAsync(exchangeId, userId, ct);
        if (!await _repository.ConfirmRevealAsync(userId, exchangeId, _clock.UtcNow, ct))
            throw new InvalidOperationException("交换尚未就绪、已过期或你不在此交换中。");
    }

    public async Task WithdrawAsync(long userId, Guid exchangeId, CancellationToken ct)
    {
        if (userId <= 0) throw new InvalidOperationException("用户状态无效。");
        if (!await _repository.WithdrawAsync(userId, exchangeId, _clock.UtcNow, ct))
            throw new InvalidOperationException("照片已开始投递，或交换已结束、不存在，无法撤回。");
    }

    private void EnsureEnabled()
    {
        if (!_options.Enabled) throw new InvalidOperationException("盲盒交换尚未开放。");
    }

    private async Task EnsurePairEligibleAsync(Guid exchangeId, long userId, CancellationToken ct)
    {
        var session = await _repository.GetCurrentAsync(userId, _clock.UtcNow, ct);
        if (session is null || session.Id != exchangeId || _adminIds.Contains(session.PartnerUserId))
            throw new InvalidOperationException("交换已结束或当前无法参与，请撤回或举报。");
    }

    private void EnsureParticipant(long userId)
    {
        if (userId <= 0 || _adminIds.Contains(userId))
            throw new InvalidOperationException("审核管理员不能参加盲盒交换。");
    }

    private void EnsureAdmin(long adminId)
    {
        // Negative IDs are reserved for authenticated web-admin audit identities.
        if (adminId == 0 || (adminId > 0 && !_adminIds.Contains(adminId)))
            throw new InvalidOperationException("无权管理盲盒交换。");
    }
}
