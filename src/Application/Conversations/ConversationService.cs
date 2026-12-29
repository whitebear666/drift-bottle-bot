using Application.Bottles.Contracts;
using Application.Common;
using Application.Conversations.Contracts;
using Application.Users.Contracts;
using Domain.Conversations;
using Application.Risk.Contracts;
using Application.NightSea;

namespace Application.Conversations;

public sealed class ConversationService
{
    private readonly IClock _clock;
    private readonly IBottleRepository _bottles;
    private readonly IPickupRepository _pickups;
    private readonly IUserStateRepository _userStates;
    private readonly IConversationThreadRepository _threads;
    private readonly IConversationMessageRepository _messages;
    private readonly IBanRepository _bans;
    private readonly IUserBlockRepository _blocks;
    private readonly INightSeaRepository? _nightSea;

    public ConversationService(
        IClock clock,
        IBottleRepository bottles,
        IPickupRepository pickups,
        IUserStateRepository userStates,
        IConversationThreadRepository threads,
        IConversationMessageRepository messages,
        IBanRepository bans,
        IUserBlockRepository blocks,
        INightSeaRepository? nightSea = null)
    {
        _clock = clock;
        _bottles = bottles;
        _pickups = pickups;
        _userStates = userStates;
        _threads = threads;
        _messages = messages;
        _bans = bans;
        _blocks = blocks;
        _nightSea = nightSea;
    }

    //封禁检查
    private async Task EnsureNotBannedAsync(long userId, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var until = await _bans.GetBannedUntilAsync(userId, ct);
        if (until is { } u && u > now)
            throw new InvalidOperationException(Application.Common.BeijingTime.BanMessage(u));
    }

    public async Task StartFromBottleAsync(long userId, Guid bottleId, CancellationToken ct)
    {
        //关键入口加拦截
        await EnsureNotBannedAsync(userId, ct);
        var state = await _userStates.GetAsync(userId, ct);
        if (state.IsComposing || state.IsProvidingFeedback || state.IsContinuingStory || state.IsReplying)
            throw new InvalidOperationException("请先完成或取消当前操作。");
        var bottle = await _bottles.GetByIdAsync(bottleId, ct);
        if (bottle is null || bottle.IsDeleted)
            throw new InvalidOperationException("瓶子不存在或已删除。");

        if (bottle.AuthorUserId == userId)
            throw new InvalidOperationException("不能回复自己写的瓶子。");
        await EnsureBottleAvailableAsync(bottleId, userId, bottle.AuthorUserId, ct);
        await EnsureParticipantsNotBlockedAsync(userId, bottle.AuthorUserId, null, ct);

        var hasPicked = await _pickups.HasPickedAsync(userId, bottleId, ct);
        if (!hasPicked)
            throw new InvalidOperationException("你没有捞到过这个瓶子，无法回复。");

        var now = _clock.UtcNow;
        var thread = await _threads.GetOrCreateAsync(bottleId, bottle.AuthorUserId, userId, now, ct);

        state.IsReplying = true;
        state.ReplyThreadId = thread.Id;
        state.ReplyDraftId = Guid.NewGuid();
        state.ReplyDraft = "";
        if (!await _userStates.TryStartEditingAsync(state, ct))
            throw new InvalidOperationException("请先完成或取消当前操作。");
    }

    public async Task StartFromThreadAsync(long userId, Guid threadId, CancellationToken ct)
    {
        //关键入口加拦截
        await EnsureNotBannedAsync(userId, ct);
        var thread = await _threads.GetByIdAsync(threadId, ct);
        if (thread is null)
            throw new InvalidOperationException("会话不存在或已失效。");

        if (thread.AuthorUserId != userId && thread.PickerUserId != userId)
            throw new InvalidOperationException("你无权参与这个会话。");
        await EnsureBottleAvailableAsync(thread.BottleId, userId, OtherParticipant(thread, userId), ct);
        await EnsureParticipantsNotBlockedAsync(userId, OtherParticipant(thread, userId), thread.Id, ct);

        var state = await _userStates.GetAsync(userId, ct);
        if (state.IsComposing || state.IsProvidingFeedback || state.IsContinuingStory || state.IsReplying)
            throw new InvalidOperationException("请先完成或取消当前操作。");
        state.IsReplying = true;
        state.ReplyThreadId = thread.Id;
        state.ReplyDraftId = Guid.NewGuid();
        state.ReplyDraft = "";
        if (!await _userStates.TryStartEditingAsync(state, ct))
            throw new InvalidOperationException("请先完成或取消当前操作。");
    }

    public async Task<long> GetOtherParticipantAsync(long userId, Guid threadId, CancellationToken ct)
    {
        var thread = await _threads.GetByIdAsync(threadId, ct)
            ?? throw new InvalidOperationException("会话不存在或已失效。");
        if (thread.AuthorUserId != userId && thread.PickerUserId != userId)
            throw new InvalidOperationException("你无权参与这个会话。");
        return OtherParticipant(thread, userId);
    }

    private async Task EnsureParticipantsNotBlockedAsync(long userId, long otherUserId, Guid? threadId, CancellationToken ct)
    {
        if (await _bans.GetBannedUntilAsync(otherUserId, ct) is { } until && until > _clock.UtcNow)
            throw new InvalidOperationException("该会话暂不可回复。");
        if (await _blocks.IsBlockedAsync(userId, otherUserId, ct) || await _blocks.IsBlockedAsync(otherUserId, userId, ct))
            throw new InvalidOperationException("该会话已被一方拉黑，不能继续回复。");
        var current = await _userStates.GetAsync(userId, ct);
        var other = await _userStates.GetAsync(otherUserId, ct);
        if (current.BlockedUserIds.Contains(otherUserId) || other.BlockedUserIds.Contains(userId))
            throw new InvalidOperationException("该会话已被一方拉黑，不能继续回复。");
        if (threadId is { } id && (current.BlockedThreadIds.Contains(id) || other.BlockedThreadIds.Contains(id)))
            throw new InvalidOperationException("该会话已被屏蔽，不能继续回复。");
    }

    private async Task EnsureBottleAvailableAsync(Guid bottleId, long userId, long otherId, CancellationToken ct)
    {
        if (!await _bottles.IsAvailableForConversationAsync(bottleId, ct))
            throw new InvalidOperationException("瓶子已删除或正在审核，暂不能回复。");
        var bottle = await _bottles.GetByIdAsync(bottleId, ct);
        if (bottle is null || (bottle.IsNightSea && (_nightSea is null ||
            !await _nightSea.HasAdultConsentAsync(userId, _clock.UtcNow, ct) ||
            !await _nightSea.HasAdultConsentAsync(otherId, _clock.UtcNow, ct))))
            throw new InvalidOperationException("该会话暂不可回复。");
    }

    private static long OtherParticipant(ConversationThread thread, long userId)
        => thread.AuthorUserId == userId ? thread.PickerUserId : thread.AuthorUserId;

    public async Task AppendDraftAsync(long userId, string line, CancellationToken ct, int? messageId = null)
    {
        line = (line ?? "").Trim();
        if (string.IsNullOrWhiteSpace(line))
            throw new InvalidOperationException("回复内容不能为空。");

        var state = await _userStates.GetAsync(userId, ct);
        if (!state.IsReplying || state.ReplyThreadId is null || state.ReplyDraftId is null)
            throw new InvalidOperationException("你当前不在回复模式。");

        await _messages.AppendReplyDraftAsync(userId, state.ReplyDraftId.Value, line, ct, messageId);
    }

    public async Task CancelAsync(long userId, CancellationToken ct)
    {
        var state = await _userStates.GetAsync(userId, ct);
        if (state.IsReplying && !await _messages.CancelReplyAsync(userId, state.ReplyDraftId ?? Guid.Empty, ct))
            throw new InvalidOperationException("回复草稿已变化，请重新打开后再取消。");
    }

    // ===== M3.3：发送匿名回复（两阶段：Peek + Commit）=====
    // 背景：
    // - 之前的 SendAsync 是“一步到位”：会写入消息、touch thread、并清空草稿退出回复模式。
    // - 但现在我们需要在 bot 层做“对方是否屏蔽本会话”的检查。
    // - 如果先 SendAsync 再检查，可能出现：消息没发出去但草稿被清空（体验差）。
    //
    // 解决：
    // 1) PeekSendAsync：只读取当前将要发送的数据（不写库、不清草稿）
    // 2) CommitSendAsync：真正写入消息并清空草稿退出回复模式
    // 3) SendAsync：为了兼容旧调用点，保留为“直接 Commit”（或以后可改成 Peek+Commit）
    public async Task<(long ToUserId, string BottleNo, string Content, Guid ThreadId, Guid BottleId)> PeekSendAsync(long userId, CancellationToken ct)
    {
        await EnsureNotBannedAsync(userId, ct);
        var state = await _userStates.GetAsync(userId, ct);
        if (!state.IsReplying || state.ReplyThreadId is null)
            throw new InvalidOperationException("你当前不在回复模式。");

        var content = (state.ReplyDraft ?? "").Trim();
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException("回复内容不能为空。");

        var thread = await _threads.GetByIdAsync(state.ReplyThreadId.Value, ct);
        if (thread is null)
            throw new InvalidOperationException("会话不存在或已失效。");

        if (thread.AuthorUserId != userId && thread.PickerUserId != userId)
            throw new InvalidOperationException("你无权参与这个会话。");
        await EnsureBottleAvailableAsync(thread.BottleId, userId, OtherParticipant(thread, userId), ct);
        await EnsureParticipantsNotBlockedAsync(userId, OtherParticipant(thread, userId), thread.Id, ct);

        var toUserId = thread.AuthorUserId == userId ? thread.PickerUserId : thread.AuthorUserId;

        var bottle = await _bottles.GetByIdAsync(thread.BottleId, ct);
        var bottleNo = bottle?.BottleNo ?? "未知编号";

        // 注意：这里不做任何写入，不 touch thread，不清空草稿。
        return (toUserId, bottleNo, content, thread.Id, thread.BottleId);
    }

    public async Task<(long ToUserId, string BottleNo, string Content, Guid ThreadId, Guid BottleId, Guid MessageId)> CommitSendAsync(long userId, CancellationToken ct, Guid? expectedDraftId = null)
    {
        //关键入口加拦截
        await EnsureNotBannedAsync(userId, ct);
        if (expectedDraftId is { } retryId && retryId != Guid.Empty &&
            await _messages.FindCommittedReplyAsync(userId, retryId, ct) is { } committed)
        {
            var originalThread = await _threads.GetByIdAsync(committed.ThreadId, ct)
                ?? throw new InvalidOperationException("会话已失效。");
            if (originalThread.AuthorUserId != userId && originalThread.PickerUserId != userId)
                throw new InvalidOperationException("你无权参与这个会话。");
            await EnsureBottleAvailableAsync(originalThread.BottleId, userId, OtherParticipant(originalThread, userId), ct);
            await EnsureParticipantsNotBlockedAsync(userId, OtherParticipant(originalThread, userId), originalThread.Id, ct);
            return (committed.ToUserId, "", "", committed.ThreadId, originalThread.BottleId, committed.Id);
        }
        // Commit 阶段再次读取一遍 state/thread/content，确保使用“提交时刻”的草稿内容。
        // （避免 Peek 后用户又追加了内容，造成发送内容不一致；同时也标准化接口，不传 expectedContent。）
        var state = await _userStates.GetAsync(userId, ct);
        if (!state.IsReplying || state.ReplyThreadId is null)
            throw new InvalidOperationException("你当前不在回复模式。");

        if (expectedDraftId is { } expected && state.ReplyDraftId != expected)
            throw new InvalidOperationException("此按钮属于之前的会话，请使用当前草稿的按钮。");

        var content = (state.ReplyDraft ?? "").Trim();
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException("回复内容不能为空。");

        var thread = await _threads.GetByIdAsync(state.ReplyThreadId.Value, ct);
        if (thread is null)
            throw new InvalidOperationException("会话不存在或已失效。");

        if (thread.AuthorUserId != userId && thread.PickerUserId != userId)
            throw new InvalidOperationException("你无权参与这个会话。");
        await EnsureBottleAvailableAsync(thread.BottleId, userId, OtherParticipant(thread, userId), ct);
        await EnsureParticipantsNotBlockedAsync(userId, OtherParticipant(thread, userId), thread.Id, ct);

        var toUserId = thread.AuthorUserId == userId ? thread.PickerUserId : thread.AuthorUserId;

        var bottle = await _bottles.GetByIdAsync(thread.BottleId, ct);
        var bottleNo = bottle?.BottleNo ?? "未知编号";

        var now = _clock.UtcNow;
        var msg = new ConversationMessage
        {
            Id = Guid.NewGuid(),
            ThreadId = thread.Id,
            ReplyDraftId = state.ReplyDraftId,
            FromUserId = userId,
            ToUserId = toUserId,
            Content = content,
            CreatedAtUtc = now
        };

        // 1) 落库消息 + touch thread
        await _messages.CommitReplyAsync(msg, now, ct);
        if (state.ReplyDraftId is { } draftId && await _messages.FindCommittedReplyAsync(userId, draftId, ct) is { } actual)
            msg = actual;

        return (toUserId, bottleNo, content, thread.Id, thread.BottleId, msg.Id);
    }

    public async Task CancelReplyAsync(long userId, Guid draftId, CancellationToken ct)
    {
        if (!await _messages.CancelReplyAsync(userId, draftId, ct))
            throw new InvalidOperationException("此按钮对应的回复草稿已失效。");
    }

    // 兼容旧调用点：保留 SendAsync，但现在语义是“直接提交发送”
    public async Task<(long ToUserId, string BottleNo, string Content, Guid ThreadId, Guid BottleId, Guid MessageId)> SendAsync(long userId, CancellationToken ct)
        => await CommitSendAsync(userId, ct);
}
