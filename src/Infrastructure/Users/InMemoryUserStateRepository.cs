using Application.Users;
using Application.Users.Contracts;
using System.Collections.Concurrent;

namespace Infrastructure.Users;

public sealed class InMemoryUserStateRepository : IUserStateRepository
{
    private readonly ConcurrentDictionary<long, UserState> _states = new();
    private readonly HashSet<(long UserId, int MessageId)> _receipts = [];
    public Task<bool> HasProcessedTextAsync(long userId, int messageId, CancellationToken ct)
    {
        lock (_receipts) return Task.FromResult(_receipts.Contains((userId, messageId)));
    }

    public Task AppendComposeDraftAsync(long userId, Guid draftId, string line, int maxLength, int? messageId, CancellationToken ct)
    {
        lock (_receipts)
        {
            if (!_states.TryGetValue(userId, out var state) || !state.IsComposing || state.ComposeDraftId != draftId ||
                state.IsReplying || state.IsContinuingStory || state.IsProvidingFeedback)
                throw new InvalidOperationException("瓶子草稿已失效，请重新开始。");
            if (messageId is { } id && _receipts.Contains((userId, id))) return Task.CompletedTask;
            var next = string.IsNullOrEmpty(state.Draft) ? line : state.Draft + "\n" + line;
            if (next.Length > maxLength) throw new InvalidOperationException($"瓶子内容最多 {maxLength} 字。当前已超出。");
            if (messageId is { } key) _receipts.Add((userId, key));
            state.Draft = next;
            return Task.CompletedTask;
        }
    }

    public Task<bool> CancelComposeAsync(long userId, Guid draftId, CancellationToken ct)
    {
        lock (_receipts)
        {
            if (!_states.TryGetValue(userId, out var state) || !state.IsComposing || (state.ComposeDraftId ?? Guid.Empty) != draftId)
                return Task.FromResult(false);
            state.IsComposing = false;
            state.ComposeDraftId = null;
            state.IsNightSeaDraft = false;
            state.IsStoryDraft = false;
            state.Draft = "";
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryStartEditingAsync(UserState draft, CancellationToken ct)
    {
        lock (_receipts)
        {
            var current = _states.GetOrAdd(draft.UserId, id => new UserState { UserId = id });
            return Task.FromResult(current.TryBeginEditing(draft));
        }
    }

    public Task<bool> TryStartFeedbackAsync(long userId, CancellationToken ct)
    {
        lock (_receipts)
        {
            var state = _states.GetOrAdd(userId, id => new UserState { UserId = id });
            if (state.IsComposing || state.IsReplying || state.IsContinuingStory || state.IsProvidingFeedback)
                return Task.FromResult(false);
            state.IsProvidingFeedback = true;
            state.FeedbackDraftId = Guid.NewGuid();
            return Task.FromResult(true);
        }
    }

    public Task<bool> CancelFeedbackAsync(long userId, Guid draftId, CancellationToken ct)
    {
        lock (_receipts)
        {
            if (!_states.TryGetValue(userId, out var state) || !state.IsProvidingFeedback || (state.FeedbackDraftId ?? Guid.Empty) != draftId)
                return Task.FromResult(false);
            state.IsProvidingFeedback = false;
            state.FeedbackDraftId = null;
            return Task.FromResult(true);
        }
    }

    public Task<UserState> GetAsync(long userId, CancellationToken ct)
    {
        lock (_receipts)
        {
            var s = _states.GetOrAdd(userId, id => new UserState { UserId = id });
            return Task.FromResult(s.Copy());
        }
    }

    public Task SaveAsync(UserState state, CancellationToken ct)
    {
        lock (_receipts) _states.AddOrUpdate(state.UserId, state.Copy(), (_, current) =>
        {
            state.BlockedUserIds.UnionWith(current.BlockedUserIds);
            state.BlockedThreadIds.UnionWith(current.BlockedThreadIds);
            return state.Copy();
        });
        return Task.CompletedTask;
    }

    public Task AddBlockedUserAsync(long userId, long blockedUserId, CancellationToken ct)
    {
        lock (_receipts) _states.GetOrAdd(userId, id => new UserState { UserId = id }).BlockedUserIds.Add(blockedUserId);
        return Task.CompletedTask;
    }

    public Task AddBlockedThreadAsync(long userId, Guid threadId, CancellationToken ct)
    {
        lock (_receipts) _states.GetOrAdd(userId, id => new UserState { UserId = id }).BlockedThreadIds.Add(threadId);
        return Task.CompletedTask;
    }
}
