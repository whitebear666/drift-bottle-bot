using Application.Users.Contracts;
using Application.Common;
using Application.Risk.Contracts;
using Application.Bottles.Contracts;

namespace Application.Stories;

public sealed class StoryService
{
    private const int MaxSegmentLength = 500;
    private readonly IStoryRepository _stories;
    private readonly IUserStateRepository _users;
    private readonly IClock _clock;
    private readonly IBanRepository _bans;
    private readonly IPickupRepository _pickups;
    private readonly IUserBlockRepository _blocks;

    public async Task<IReadOnlyList<CompletedStoryEntry>> ListCompletedAsync(long userId, int page, CancellationToken ct)
    {
        await EnsureCanReadAsync(userId, ct);
        return await _stories.ListCompletedAsync(userId, _clock.UtcNow, 6, Paging.Offset(page, 5), ct);
    }

    public StoryService(IStoryRepository stories, IUserStateRepository users, IClock clock, IBanRepository bans, IPickupRepository pickups, IUserBlockRepository blocks)
    {
        _stories = stories;
        _users = users;
        _clock = clock;
        _bans = bans;
        _pickups = pickups;
        _blocks = blocks;
    }

    public async Task StartContinuationAsync(long userId, Guid bottleId, CancellationToken ct)
    {
        if (await _bans.GetBannedUntilAsync(userId, ct) is { } until && until > _clock.UtcNow)
            throw new InvalidOperationException(BeijingTime.BanMessage(until));
        var story = await _stories.GetAsync(bottleId, _clock.UtcNow, ct)
            ?? throw new InvalidOperationException("这不是接龙瓶，或故事不存在。");
        if (!await _pickups.HasPickedAsync(userId, bottleId, ct)) throw new InvalidOperationException("请先捞到这条接龙，再参与续写。");
        if (story.IsClosed) throw new InvalidOperationException("这条接龙已结束，不能继续续写。");
        if (story.OriginalAuthorUserId == userId) throw new InvalidOperationException("接龙瓶作者不能续写自己的故事。");
        foreach (var participant in story.ParticipantIds.Where(id => id != userId))
            await EnsureNotBlockedAsync(userId, participant, ct);
        if (story.ParticipantIds.Contains(userId)) throw new InvalidOperationException("你已经参与过这条接龙，每人只能续写一次。");

        var state = await _users.GetAsync(userId, ct);
        // Retrying the same Telegram action must not replace an existing draft.
        if (state.IsContinuingStory && state.StoryBottleId == bottleId && state.StoryDraftId is { } existing && existing != Guid.Empty)
        {
            await PreviewDraftAsync(userId, existing, ct);
            return;
        }
        if (state.IsReplying || state.IsComposing || state.IsProvidingFeedback || state.IsContinuingStory)
            throw new InvalidOperationException("请先结束当前编辑流程，再续写接龙。");
        state.IsContinuingStory = true;
        state.StoryBottleId = bottleId;
        state.StoryDraftId = Guid.NewGuid();
        state.StoryDraftSegmentCount = story.Segments.Count;
        state.StoryDraft = "";
        if (!await _users.TryStartEditingAsync(state, ct))
            throw new InvalidOperationException("故事状态或参与资格已变化，或已有编辑流程；请重新打开故事后再试。");
    }

    public async Task<bool> ReportSegmentAsync(long userId, Guid bottleId, int sequence, string reason, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null)
    {
        if (sequence is < 1 or > 5 || reason is not ("minor" or "violence" or "harassment" or "other"))
            throw new InvalidOperationException("举报参数无效。");
        if (await _bans.GetBannedUntilAsync(userId, ct) is { } until && until > _clock.UtcNow)
            throw new InvalidOperationException("封禁期间不能举报。");
        return await _stories.ReportSegmentAsync(bottleId, sequence, userId, reason, _clock.UtcNow, ct, adminIds);
    }

    public async Task<int> GetReportableSegmentCountAsync(long userId, Guid bottleId, CancellationToken ct)
    {
        await EnsureCanReadAsync(userId, ct);
        var count = await _stories.GetReportableSegmentCountAsync(bottleId, userId, _clock.UtcNow, ct);
        return count > 0 ? count : throw new InvalidOperationException("无法举报此接龙。");
    }

    public async Task AppendDraftAsync(long userId, string text, CancellationToken ct, int? messageId = null)
    {
        if (await _bans.GetBannedUntilAsync(userId, ct) is { } until && until > _clock.UtcNow)
            throw new InvalidOperationException(BeijingTime.BanMessage(until));
        var state = await _users.GetAsync(userId, ct);
        if (!state.IsContinuingStory || state.StoryBottleId is null || state.StoryDraftId is null)
            throw new InvalidOperationException("当前没有待续写的接龙。");
        var story = await _stories.GetAsync(state.StoryBottleId.Value, _clock.UtcNow, ct)
            ?? throw new InvalidOperationException("接龙已结束或故事不存在。");
        foreach (var participant in story.ParticipantIds.Where(id => id != userId))
            await EnsureNotBlockedAsync(userId, participant, ct);
        await _stories.AppendDraftAsync(state.StoryBottleId.Value, userId, text, _clock.UtcNow, ct, state.StoryDraftId, messageId);
    }

    public async Task<StorySnapshot> SubmitAsync(long userId, CancellationToken ct, Guid expectedDraftId)
    {
        if (await _bans.GetBannedUntilAsync(userId, ct) is { } until && until > _clock.UtcNow)
            throw new InvalidOperationException(BeijingTime.BanMessage(until));
        if (expectedDraftId != Guid.Empty && await _stories.FindSubmittedDraftAsync(userId, expectedDraftId, ct) is { } submitted)
            return await GetPickedAsync(userId, submitted, ct);
        var state = await _users.GetAsync(userId, ct);
        if (!state.IsContinuingStory || state.StoryBottleId is null)
        {
            if (expectedDraftId != Guid.Empty && await _stories.FindSubmittedDraftAsync(userId, expectedDraftId, ct) is { } replay)
                return await GetPickedAsync(userId, replay, ct);
            throw new InvalidOperationException("当前没有待续写的接龙。");
        }
        if (expectedDraftId == Guid.Empty || state.StoryDraftId != expectedDraftId)
        {
            if (expectedDraftId != Guid.Empty && await _stories.FindSubmittedDraftAsync(userId, expectedDraftId, ct) is { } replay)
                return await GetPickedAsync(userId, replay, ct);
            throw new InvalidOperationException("此按钮属于之前的接龙草稿。");
        }
        var story = await _stories.GetAsync(state.StoryBottleId.Value, _clock.UtcNow, ct)
            ?? throw new InvalidOperationException("接龙已结束或故事不存在。");
        foreach (var participant in story.ParticipantIds.Where(id => id != userId))
            await EnsureNotBlockedAsync(userId, participant, ct);
        var content = state.StoryDraft.Trim();
        if (content.Length == 0) throw new InvalidOperationException("接龙内容不能为空。");
        if (content.Length > MaxSegmentLength) throw new InvalidOperationException($"每段接龙最多 {MaxSegmentLength} 字。");

        try
        {
            return await _stories.SubmitDraftAsync(state.StoryBottleId.Value, userId, expectedDraftId, content, _clock.UtcNow, ct);
        }
        catch (InvalidOperationException)
        {
            if (await _stories.FindSubmittedDraftAsync(userId, expectedDraftId, ct) is { } replay)
                return await GetPickedAsync(userId, replay, ct);
            throw;
        }
    }

    public async Task<StorySnapshot> GetCompletedAsync(long userId, Guid bottleId, CancellationToken ct)
    {
        await EnsureCanReadAsync(userId, ct);
        return await _stories.GetAuthorizedAsync(bottleId, userId, true, _clock.UtcNow, ct)
            ?? throw new InvalidOperationException("故事尚未完结、正在审核，或你没有查看权限。");
    }

    public async Task<StorySnapshot> GetPickedAsync(long userId, Guid bottleId, CancellationToken ct)
    {
        await EnsureCanReadAsync(userId, ct);
        return await _stories.GetAuthorizedAsync(bottleId, userId, false, _clock.UtcNow, ct)
            ?? throw new InvalidOperationException("故事不存在、正在审核，或你没有查看权限。");
    }

    public async Task CancelAsync(long userId, CancellationToken ct)
    {
        var state = await _users.GetAsync(userId, ct);
        if (!state.IsContinuingStory) return;
        await CancelDraftAsync(userId, state.StoryDraftId ?? Guid.Empty, ct);
    }

    public async Task CancelDraftAsync(long userId, Guid draftId, CancellationToken ct)
    {
        if (!await _stories.CancelDraftAsync(userId, draftId, ct))
            throw new InvalidOperationException("此接龙草稿已失效。");
    }

    public async Task<StorySnapshot> PreviewDraftAsync(long userId, Guid draftId, CancellationToken ct)
    {
        var state = await _users.GetAsync(userId, ct);
        if (!state.IsContinuingStory || state.StoryDraftId != draftId || state.StoryBottleId is not { } bottleId)
            throw new InvalidOperationException("此接龙草稿已失效。");
        return await GetPickedAsync(userId, bottleId, ct);
    }

    public async Task ConfirmDraftVersionAsync(long userId, Guid draftId, int segmentCount, CancellationToken ct)
    {
        await PreviewDraftAsync(userId, draftId, ct);
        if (segmentCount is < 1 or >= 5 || !await _stories.RebaseDraftAsync(userId, draftId, segmentCount, _clock.UtcNow, ct))
            throw new InvalidOperationException("故事或草稿已变化，或故事已结束，请重新查看。");
    }

    private async Task EnsureNotBlockedAsync(long userId, long authorUserId, CancellationToken ct)
    {
        if (await _bans.GetBannedUntilAsync(authorUserId, ct) is { } until && until > _clock.UtcNow)
            throw new InvalidOperationException("接龙暂不可用。");
        if (await _blocks.IsBlockedAsync(userId, authorUserId, ct) || await _blocks.IsBlockedAsync(authorUserId, userId, ct))
            throw new InvalidOperationException("你与接龙参与者之间存在拉黑关系，不能继续操作。");
    }

    private async Task EnsureCanReadAsync(long userId, CancellationToken ct)
    {
        if (userId <= 0) throw new InvalidOperationException("用户状态无效。");
        if (await _bans.GetBannedUntilAsync(userId, ct) is { } until && until > _clock.UtcNow)
            throw new InvalidOperationException("封禁期间不能查看接龙记录。");
    }
}
