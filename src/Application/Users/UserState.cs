namespace Application.Users;

public sealed class UserState
{
    public required long UserId { get; init; }

    // compose draft
    public bool IsComposing { get; set; }
    public Guid? ComposeDraftId { get; set; }
    public string Draft { get; set; } = "";
    public bool IsNightSeaDraft { get; set; }
    public bool IsStoryDraft { get; set; }

    // cooldowns
    public DateTimeOffset? LastPublishAtUtc { get; set; }
    public DateTimeOffset? LastPickupAtUtc { get; set; }

    // quota (Rule B)
    public int PickupQuota { get; set; }
    //约定：ReplyDraft 也限制 500 字，拼接规则和瓶子 Draft 类似。
    public bool IsReplying { get; set; }
    public bool IsProvidingFeedback { get; set; }
    public Guid? FeedbackDraftId { get; set; }
    public Guid? ReplyThreadId { get; set; }
    public Guid? ReplyDraftId { get; set; }
    public string ReplyDraft { get; set; } = "";
    public bool IsContinuingStory { get; set; }
    public Guid? StoryBottleId { get; set; }
    public Guid? StoryDraftId { get; set; }
    public int? StoryDraftSegmentCount { get; set; }
    public string StoryDraft { get; set; } = "";

    //这个是拉黑后的操作，严格来说是将只拉黑“这一条会话 thread”（同一个人换新 thread 还能发）
    public HashSet<Guid> BlockedThreadIds { get; set; } = new();

    //说明：这是真正“当前用户拉黑了哪些作者”的列表；用于捞瓶过滤、也可以用于以后做“管理员解封/用户列表展示”。
    public HashSet<long> BlockedUserIds { get; set; } = new();

    public UserState Copy()
    {
        var copy = (UserState)MemberwiseClone();
        copy.BlockedUserIds = new HashSet<long>(BlockedUserIds);
        copy.BlockedThreadIds = new HashSet<Guid>(BlockedThreadIds);
        return copy;
    }

    public bool TryBeginEditing(UserState draft)
    {
        if (UserId != draft.UserId || IsComposing || IsReplying || IsContinuingStory || IsProvidingFeedback) return false;
        if ((draft.IsComposing ? 1 : 0) + (draft.IsReplying ? 1 : 0) + (draft.IsContinuingStory ? 1 : 0) != 1) return false;
        IsComposing = draft.IsComposing;
        ComposeDraftId = draft.ComposeDraftId;
        Draft = draft.Draft;
        IsNightSeaDraft = draft.IsNightSeaDraft;
        IsStoryDraft = draft.IsStoryDraft;
        IsReplying = draft.IsReplying;
        ReplyThreadId = draft.ReplyThreadId;
        ReplyDraftId = draft.ReplyDraftId;
        ReplyDraft = draft.ReplyDraft;
        IsContinuingStory = draft.IsContinuingStory;
        StoryBottleId = draft.StoryBottleId;
        StoryDraftId = draft.StoryDraftId;
        StoryDraftSegmentCount = draft.StoryDraftSegmentCount;
        StoryDraft = draft.StoryDraft;
        return true;
    }
}
