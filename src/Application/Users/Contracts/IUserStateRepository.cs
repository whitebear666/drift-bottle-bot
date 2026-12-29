using Application.Users;

namespace Application.Users.Contracts;

public interface IUserStateRepository
{
    Task<UserState> GetAsync(long userId, CancellationToken ct);
    Task SaveAsync(UserState state, CancellationToken ct);
    Task<bool> TryStartFeedbackAsync(long userId, CancellationToken ct);
    Task<bool> TryStartEditingAsync(UserState draft, CancellationToken ct);
    Task<bool> CancelComposeAsync(long userId, Guid draftId, CancellationToken ct);
    Task<bool> CancelFeedbackAsync(long userId, Guid draftId, CancellationToken ct);
    Task<bool> HasProcessedTextAsync(long userId, int messageId, CancellationToken ct);
    Task AppendComposeDraftAsync(long userId, Guid draftId, string line, int maxLength, int? messageId, CancellationToken ct);
    Task AddBlockedUserAsync(long userId, long blockedUserId, CancellationToken ct);
    Task AddBlockedThreadAsync(long userId, Guid threadId, CancellationToken ct);
}
