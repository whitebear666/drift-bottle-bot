namespace Application.Stories;

public sealed record StorySegment(int Sequence, long AuthorUserId, string Content, DateTimeOffset CreatedAtUtc);

public sealed record StorySnapshot(
    Guid BottleId,
    long OriginalAuthorUserId,
    bool IsClosed,
    DateTimeOffset LastSegmentAtUtc,
    IReadOnlyList<StorySegment> Segments)
{
    public IReadOnlyList<long> ParticipantIds => Segments.Select(segment => segment.AuthorUserId).Distinct().ToArray();
}

public sealed record StoryCompletionNotification(long Id, Guid StoryId, long RecipientUserId);
public sealed record CompletedStoryEntry(Guid BottleId, string BottleNo, int SegmentCount, DateTimeOffset LastSegmentAtUtc);
public sealed record StorySegmentReport(long Id, Guid BottleId, int Sequence, long AuthorUserId, long ReporterUserId, string Reason, string Content, string Revision, string FullStory);

public interface IStoryRepository
{
    Task<int> GetReportableSegmentCountAsync(Guid bottleId, long userId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<Guid?> FindSubmittedDraftAsync(long userId, Guid draftId, CancellationToken ct);
    Task<IReadOnlyList<CompletedStoryEntry>> ListCompletedAsync(long userId, DateTimeOffset nowUtc, int take, int skip, CancellationToken ct);
    Task<bool> ReportSegmentAsync(Guid bottleId, int sequence, long reporterId, string reason, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null);
    Task<IReadOnlyList<StorySegmentReport>> ListSegmentReportsAsync(int take, CancellationToken ct, int skip = 0);
    Task<bool> ResolveSegmentReportAsync(long reportId, long adminId, bool deleteStory, DateTimeOffset nowUtc, CancellationToken ct, string? revision = null);
    Task<StorySnapshot?> GetAsync(Guid bottleId, DateTimeOffset nowUtc, CancellationToken ct);
    Task<StorySnapshot?> GetAuthorizedAsync(Guid bottleId, long userId, bool completedOnly, DateTimeOffset nowUtc, CancellationToken ct);
    Task AppendDraftAsync(Guid bottleId, long userId, string line, DateTimeOffset nowUtc, CancellationToken ct, Guid? draftId = null, int? messageId = null);
    Task<StorySnapshot> SubmitDraftAsync(Guid bottleId, long userId, Guid draftId, string content, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> CancelDraftAsync(long userId, Guid draftId, CancellationToken ct);
    Task<bool> RebaseDraftAsync(long userId, Guid draftId, int expectedSegmentCount, DateTimeOffset nowUtc, CancellationToken ct);
    Task CloseExpiredAsync(DateTimeOffset nowUtc, CancellationToken ct);
    Task<IReadOnlyList<StoryCompletionNotification>> GetDueCompletionNotificationsAsync(DateTimeOffset nowUtc, int take, CancellationToken ct);
    Task<bool> TryClaimStoryNotificationAsync(long notificationId, DateTimeOffset claimedAtUtc, CancellationToken ct);
    Task<bool> CanDeliverStoryNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct);
    Task CompleteStoryNotificationAsync(long notificationId, DateTimeOffset sentAtUtc, CancellationToken ct);
    Task RetryStoryNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct);
    Task FailStoryNotificationAsync(long notificationId, CancellationToken ct);
}
