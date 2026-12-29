using Application.Stories;
using Application.Users;
using Infrastructure.Sqlite;

namespace Test;

internal static class StoryTestExtensions
{
    // Exercise the same draft and version checks as the bot rather than writing segments directly.
    public static async Task<StorySnapshot> AppendAsync(this SqliteStore store, Guid bottleId, long userId,
        string content, DateTimeOffset now, CancellationToken ct)
    {
        var story = await store.GetAsync(bottleId, now, ct)
            ?? throw new InvalidOperationException("Story not found.");
        var draftId = Guid.NewGuid();
        var draft = new UserState
        {
            UserId = userId, IsContinuingStory = true, StoryBottleId = bottleId,
            StoryDraftId = draftId, StoryDraftSegmentCount = story.Segments.Count, StoryDraft = content
        };
        // Historical fixtures may predate the wall-clock eligibility window.
        if (story.LastSegmentAtUtc <= DateTimeOffset.UtcNow.AddDays(-7))
            await store.SaveAsync(draft, ct);
        else if (!await store.TryStartEditingAsync(draft, ct))
            throw new InvalidOperationException("Cannot start story draft.");
        try
        {
            return await store.SubmitDraftAsync(bottleId, userId, draftId, content, now, ct);
        }
        finally
        {
            await store.CancelDraftAsync(userId, draftId, ct);
        }
    }
}
