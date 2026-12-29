namespace Application.BlindExchange;

[Flags]
public enum BlindReviewChecks
{
    None = 0,
    Ordinary = 1,
    OwnPhoto = 2,
    Adult = 4,
    VoluntaryConsent = 8,
    Required = Ordinary | OwnPhoto | Adult | VoluntaryConsent
}

public sealed record BlindExchangeSession(Guid Id, long UserId, long PartnerUserId, string Status, DateTimeOffset ExpiresAtUtc,
    string? OwnPhotoStatus, string? PartnerPhotoStatus, bool OwnRevealConfirmed, bool PartnerRevealConfirmed, bool PhotoDelivered,
    bool CanWithdraw);

public sealed record BlindExchangeReviewItem(Guid ExchangeId, long UserId, long PartnerUserId, string ImageFileId, DateTimeOffset SubmittedAtUtc);
public sealed record BlindExchangeDelivery(long Id, Guid ExchangeId, long RecipientUserId);
public sealed record BlindAuthorizedPhoto(string FileId, string Sha256);
public sealed record BlindExchangeReport(long Id, Guid ExchangeId, long ReporterUserId, string Reason, string Status, DateTimeOffset CreatedAtUtc);
public sealed record BlindReviewNotice(long Id, Guid ExchangeId, long RecipientUserId, bool Ready);
public sealed record BlindRiskAlert(long Id, Guid ExchangeId, long AdminUserId, string Reason);
public sealed record BlindPairNotice(long Id, Guid ExchangeId, long RecipientUserId);
public sealed record BlindClosedExchange(Guid Id, string Status, DateTimeOffset ExpiresAtUtc);
public sealed record BlindInviteInfo(long UserId, DateTimeOffset? RevokedAtUtc);
public sealed record BlindReviewCopy(long Id, long ChatId, int MessageId);
public sealed record ExpiredBlindReviewCopy(long Id, long ChatId, int MessageId, DateTimeOffset DeleteAfterUtc);
public sealed record BlindUploadAttempt(long Id, Guid ExchangeId, long UserId, long ReviewerId, DateTimeOffset StartedAtUtc);

public interface IBlindExchangeRepository
{
    Task<long?> BeginReviewUploadAsync(Guid exchangeId, long userId, long reviewerId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<long?> BeginReviewPreviewAsync(Guid exchangeId, long userId, long reviewerId, DateTimeOffset nowUtc, CancellationToken ct);
    Task FinishReviewPreviewAsync(long attemptId, int messageId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> CancelForbiddenReviewPreviewAsync(long attemptId, CancellationToken ct);
    Task FinishReviewUploadAsync(long attemptId, int messageId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> CancelForbiddenReviewUploadAsync(long attemptId, CancellationToken ct);
    Task CompleteReviewUploadCleanupAsync(long attemptId, int messageId, CancellationToken ct);
    Task<IReadOnlyList<BlindUploadAttempt>> ListReviewUploadAttemptsAsync(CancellationToken ct, int skip = 0);
    Task<bool> ResolveReviewUploadAttemptAsync(long id, long adminId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<string?> IssueReviewApprovalAsync(long adminId, Guid exchangeId, long userId, DateTimeOffset nowUtc, CancellationToken ct, string reviewedSha256);
    Task<string?> GetReviewApprovalAsync(long adminId, Guid exchangeId, long userId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<BlindReviewChecks?> RecordReviewCheckAsync(long adminId, string token, BlindReviewChecks check, DateTimeOffset nowUtc, CancellationToken ct);
    Task RecordReviewCopyAsync(Guid exchangeId, long userId, long chatId, int messageId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<IReadOnlyList<BlindReviewCopy>> GetDueReviewCopiesAsync(DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> TryClaimReviewCopyAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task FinishReviewCopyAsync(long id, bool deleted, DateTimeOffset nowUtc, CancellationToken ct);
    Task<IReadOnlyList<ExpiredBlindReviewCopy>> ListExpiredReviewCopiesAsync(DateTimeOffset nowUtc, CancellationToken ct, int skip = 0);
    Task<bool> AcknowledgeReviewCopyCleanupAsync(long id, long adminId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<IReadOnlyList<BlindPairNotice>> GetDuePairNoticesAsync(DateTimeOffset nowUtc, int take, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null);
    Task<bool> TryClaimPairNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null);
    Task CompletePairNoticeAsync(long id, CancellationToken ct);
    Task FailPairNoticeAsync(long id, CancellationToken ct);
    Task RetryPairNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task<IReadOnlyList<BlindReviewNotice>> GetDueReviewNoticesAsync(DateTimeOffset nowUtc, int take, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null);
    Task<bool> TryClaimReviewNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null);
    Task CompleteReviewNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task FailReviewNoticeAsync(long id, CancellationToken ct);
    Task RetryReviewNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> ReportAsync(Guid exchangeId, long reporterUserId, string reason, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null);
    Task<IReadOnlyList<BlindRiskAlert>> GetDueRiskAlertsAsync(DateTimeOffset nowUtc, int take, CancellationToken ct);
    Task CancelRiskAlertAsync(long id, IReadOnlyCollection<long> replacements, CancellationToken ct);
    Task<bool> TryClaimRiskAlertAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> CanDeliverRiskAlertAsync(long id, CancellationToken ct);
    Task CompleteRiskAlertAsync(long id, CancellationToken ct);
    Task RetryRiskAlertAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task FailRiskAlertAsync(long id, CancellationToken ct);
    Task<IReadOnlyList<BlindExchangeReport>> ListReportsAsync(int take, CancellationToken ct, int skip = 0);
    Task<bool> ResolveReportAsync(long reportId, long adminUserId, DateTimeOffset nowUtc, CancellationToken ct, string expectedReason);
    Task<int> CountInvitesAsync(CancellationToken ct);
    Task<IReadOnlyList<BlindInviteInfo>> ListInvitesAsync(CancellationToken ct);
    Task<bool> RevokeInviteAsync(long adminId, long userId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> ResetClosedExchangeAsync(Guid exchangeId, long adminId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<IReadOnlyList<BlindClosedExchange>> ListResettableExchangesAsync(CancellationToken ct);
    Task<bool> HasUnacceptedInviteAsync(long userId, CancellationToken ct);
    Task<bool> HasWaitingInviteAsync(long userId, CancellationToken ct);
    Task<bool> CancelWaitingConsentAsync(long userId, string inviteToken, DateTimeOffset nowUtc, CancellationToken ct);
    Task InviteAsync(long adminUserId, long invitedUserId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<string?> GetInviteTokenAsync(long userId, CancellationToken ct);
    Task<Guid?> AcceptInviteAsync(long userId, string consentVersion, DateTimeOffset nowUtc, CancellationToken ct, string inviteToken, IReadOnlyCollection<long>? moderatorIds = null);
    Task<BlindExchangeSession?> GetCurrentAsync(long userId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> CanSubmitPhotoAsync(Guid exchangeId, long userId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> IsDuplicatePhotoAsync(Guid exchangeId, string sha256, CancellationToken ct);
    Task SubmitPhotoAsync(Guid exchangeId, long userId, string sanitizedFileId, string sha256, DateTimeOffset nowUtc, CancellationToken ct);
    Task<IReadOnlyList<BlindExchangeReviewItem>> ListReviewQueueAsync(int take, CancellationToken ct, long? excludeParticipantId = null, int skip = 0);
    Task<string?> GetReviewPhotoFileIdAsync(Guid exchangeId, long userId, CancellationToken ct, long? excludeParticipantId = null);
    Task<BlindAuthorizedPhoto?> GetReviewPhotoAsync(Guid exchangeId, long userId, CancellationToken ct, long reviewerId, DateTimeOffset? nowUtc = null);
    Task<bool> ReviewPhotoAsync(long adminUserId, Guid exchangeId, long userId, bool approve, DateTimeOffset nowUtc, CancellationToken ct, long? reviewerTelegramId = null, string? approvalToken = null, BlindReviewChecks checks = BlindReviewChecks.None);
    Task<bool> ApproveWithTokenAsync(long adminId, string token, DateTimeOffset nowUtc, CancellationToken ct, BlindReviewChecks checks = BlindReviewChecks.None);
    Task<bool> ConfirmRevealAsync(long userId, Guid exchangeId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> WithdrawAsync(long userId, Guid exchangeId, DateTimeOffset nowUtc, CancellationToken ct);
    Task CloseExpiredExchangesAsync(DateTimeOffset nowUtc, CancellationToken ct);
    Task CloseDisabledExchangesAsync(DateTimeOffset nowUtc, CancellationToken ct);
    Task<IReadOnlyList<BlindExchangeDelivery>> GetDueDeliveriesAsync(DateTimeOffset nowUtc, int take, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null);
    Task<bool> TryClaimPortalNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long> moderatorIds);
    Task<BlindAuthorizedPhoto?> GetMutuallyAuthorizedPhotoAsync(Guid exchangeId, long viewerId, DateTimeOffset nowUtc, IReadOnlyCollection<long> moderatorIds, bool audit, CancellationToken ct);
    Task CompletePortalNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task RetryPortalNoticeAsync(long id, DateTimeOffset nowUtc, bool forbidden, CancellationToken ct);
}

public sealed class BlindExchangeOptions
{
    public bool Enabled { get; set; }
    public bool ManualReviewOperationsConfirmed { get; set; }
    public string? ParticipantPortalUrl { get; set; }
    public long WebReviewerTelegramUserId { get; set; }
    public string? WebReviewerUsername { get; set; }

    public bool CanUseWebReview(string? authenticatedUsername)
        => Enabled && WebReviewerTelegramUserId > 0 && !string.IsNullOrWhiteSpace(WebReviewerUsername) &&
           string.Equals(WebReviewerUsername, authenticatedUsername, StringComparison.Ordinal);

    public void ValidateWebReviewer(IEnumerable<long> moderatorIds)
    {
        var hasId = WebReviewerTelegramUserId != 0;
        var hasName = !string.IsNullOrWhiteSpace(WebReviewerUsername);
        if (!hasId && !hasName) return;
        if (WebReviewerTelegramUserId <= 0 || !hasName || WebReviewerUsername!.Length is < 3 or > 48 ||
            WebReviewerUsername.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-')) ||
            !moderatorIds.Contains(WebReviewerTelegramUserId))
            throw new InvalidOperationException("Web blind reviewer requires a valid bound username and configured Telegram moderator ID.");
    }

    public void ValidateReviewReadiness(IEnumerable<long> moderatorIds)
    {
        if (Enabled && (!ManualReviewOperationsConfirmed || !moderatorIds.Any(id => id > 0)))
            throw new InvalidOperationException("Blind exchange requires confirmed manual review operations and at least one moderator.");
    }

    public void ValidateProductionDelivery(bool isDevelopment)
    {
        if (!Enabled) return;
        if (!Uri.TryCreate(ParticipantPortalUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath != "/exchange" ||
            !IsPublicPortalHost(uri.Host))
        {
            throw new InvalidOperationException("Blind exchange requires an HTTPS participant portal URL ending in /exchange.");
        }
    }

    private static bool IsPublicPortalHost(string host)
    {
        var normalized = host.TrimEnd('.').ToLowerInvariant();
        if (Uri.CheckHostName(normalized) != UriHostNameType.Dns || !normalized.Contains('.')) return false;
        return !new[] { "localhost", "local", "test", "invalid", "example", "example.com", "example.org", "example.net" }
            .Any(reserved => normalized == reserved || normalized.EndsWith("." + reserved, StringComparison.Ordinal));
    }
}
