using Domain.Conversations;

namespace Application.Conversations.Contracts;

public interface IConversationMessageRepository
{
    Task<ConversationMessage?> FindCommittedReplyAsync(long userId, Guid draftId, CancellationToken ct);
    Task AddAsync(ConversationMessage message, CancellationToken ct);
    Task CommitReplyAsync(ConversationMessage message, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> CancelReplyAsync(long userId, Guid draftId, CancellationToken ct);
    Task AppendReplyDraftAsync(long userId, Guid draftId, string line, CancellationToken ct, int? messageId = null);
}
