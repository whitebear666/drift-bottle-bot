using Application.Conversations.Contracts;
using Domain.Conversations;

namespace Infrastructure.Conversations;

public sealed class InMemoryConversationMessageRepository : IConversationMessageRepository
{
    private readonly List<ConversationMessage> _messages = new();

    public Task<ConversationMessage?> FindCommittedReplyAsync(long userId, Guid draftId, CancellationToken ct)
        => Task.FromResult(_messages.FirstOrDefault(m => m.FromUserId == userId && m.ReplyDraftId == draftId));

    public Task<bool> CancelReplyAsync(long userId, Guid draftId, CancellationToken ct)
        => throw new NotSupportedException("Atomic reply cancellation requires a user-state store.");

    public Task AppendReplyDraftAsync(long userId, Guid draftId, string line, CancellationToken ct, int? messageId = null)
        => throw new NotSupportedException("Atomic reply editing requires a user-state store.");

    public Task AddAsync(ConversationMessage message, CancellationToken ct)
    {
        _messages.Add(message);
        return Task.CompletedTask;
    }

    public Task CommitReplyAsync(ConversationMessage message, DateTimeOffset nowUtc, CancellationToken ct)
    {
        _messages.Add(message);
        return Task.CompletedTask;
    }
}
