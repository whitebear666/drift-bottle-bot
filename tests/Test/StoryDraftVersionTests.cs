using Application.Stories;
using Application.Users;
using Domain.Bottles;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class StoryDraftVersionTests
{
    [Fact]
    public async Task Story_owner_can_read_progress_but_unrelated_users_cannot()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-owner-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "owner-progress", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AppendAsync(bottle.Id, 20, "continuation", now, ct);
            var owner = await store.GetAuthorizedAsync(bottle.Id, 10, false, now, ct);
            Assert.Equal(2, owner!.Segments.Count);
            Assert.Equal("continuation", owner.Segments[1].Content);
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 30, false, now, ct));
            await store.AddBlockAsync(10, 20, now, ct);
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 10, false, now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Pending_report_blocks_existing_draft_until_review()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-held-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "held-draft", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            var draft = new UserState { UserId = 20, IsContinuingStory = true, StoryBottleId = bottle.Id,
                StoryDraftId = Guid.NewGuid(), StoryDraftSegmentCount = 1 };
            Assert.True(await store.TryStartEditingAsync(draft, ct));
            await store.AppendDraftAsync(bottle.Id, 20, "draft", now, ct, draft.StoryDraftId);
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 30, "minor", now, ct, [900]));
            Assert.Equal(1, await store.GetReportableSegmentCountAsync(bottle.Id, 20, now, ct));
            Assert.Equal(0, await store.GetReportableSegmentCountAsync(bottle.Id, 40, now, ct));
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 20, false, now, ct));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "other", now, ct, [900]));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "violence", now, ct, [900]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitDraftAsync(bottle.Id, 20, draft.StoryDraftId!.Value, "draft", now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendDraftAsync(bottle.Id, 20, "more", now, ct, draft.StoryDraftId));
            Assert.Equal("draft", (await store.GetAsync(20, ct)).StoryDraft);
            foreach (var report in await store.ListSegmentReportsAsync(10, ct))
                Assert.True(await store.ResolveSegmentReportAsync(report.Id, 900, false, now, ct));
            Assert.Single((await store.GetAsync(bottle.Id, now, ct))!.Segments);
            Assert.Equal(2, (await store.SubmitDraftAsync(bottle.Id, 20, draft.StoryDraftId.Value, "draft", now, ct)).Segments.Count);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pickers_can_report_and_escalate_story_after_blocking(bool authorBlocks)
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-report-safety-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "report-safety", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AddBlockAsync(authorBlocks ? 10 : 20, authorBlocks ? 20 : 10, now, ct);
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 20, false, now, ct));
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 30, "minor", now, ct, [900]));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "other", now, ct, [900]));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct, [900]));
            Assert.False(await store.ReportSegmentAsync(bottle.Id, 1, 20, "minor", now, ct, [900]));
            Assert.Equal("minor", Assert.Single(await store.ListSegmentReportsAsync(10, ct)).Reason);
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 20, false, now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Likes_recheck_legacy_blocks_including_story_contributors(bool story, bool reverse)
    {
        var directory = Directory.CreateTempSubdirectory("drift-like-block-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "like-block", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = story };
            await store.AddAsync(bottle, ct);
            if (story)
            {
                await store.RecordPickupAsync(30, bottle.Id, now, ct);
                await store.AppendAsync(bottle.Id, 30, "next", now, ct);
            }
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var target = story ? 30L : 10L;
            var state = await store.GetAsync(reverse ? target : 20, ct);
            state.BlockedUserIds.Add(reverse ? 20 : target);
            await store.SaveAsync(state, ct);
            Assert.False(await store.AddLikeAsync(20, bottle.Id, ct));
            Assert.Equal(0, await store.CountLikesAsync(bottle.Id, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Story_completion_notifications_respect_legacy_blocks_after_claim(bool authorBlocks)
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-notice-block-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "notice-block", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AppendAsync(bottle.Id, 20, "next", now, ct);
            var closed = now.AddDays(7);
            await store.CloseExpiredAsync(closed, ct);
            var notice = Assert.Single((await store.GetDueCompletionNotificationsAsync(closed, 10, ct))
                .Where(n => n.RecipientUserId == 20));
            Assert.True(await store.TryClaimStoryNotificationAsync(notice.Id, closed, ct));
            var state = await store.GetAsync(authorBlocks ? 10 : 20, ct);
            state.BlockedUserIds.Add(authorBlocks ? 20 : 10);
            await store.SaveAsync(state, ct);
            Assert.False(await store.CanDeliverStoryNotificationAsync(notice.Id, closed, ct));
            Assert.DoesNotContain(await store.GetDueCompletionNotificationsAsync(closed.AddMinutes(3), 10, ct),
                n => n.RecipientUserId == 20);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy_blocks_prevent_story_draft_start_append_rebase_and_submit(bool authorBlocks)
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-write-block-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "write-block", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            var draft = new UserState { UserId = 20, IsContinuingStory = true, StoryBottleId = bottle.Id,
                StoryDraftId = Guid.NewGuid(), StoryDraftSegmentCount = 1 };
            Assert.True(await store.TryStartEditingAsync(draft, ct));
            await store.AppendDraftAsync(bottle.Id, 20, "draft", now, ct, draft.StoryDraftId);
            var blocker = authorBlocks ? 10L : 20L;
            var state = await store.GetAsync(blocker, ct);
            state.BlockedUserIds.Add(authorBlocks ? 20 : 10);
            await store.SaveAsync(state, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendDraftAsync(bottle.Id, 20, "more", now, ct, draft.StoryDraftId));
            Assert.False(await store.RebaseDraftAsync(20, draft.StoryDraftId!.Value, 1, now, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SubmitDraftAsync(bottle.Id, 20, draft.StoryDraftId.Value, "draft", now, ct));
            Assert.Equal("draft", (await store.GetAsync(20, ct)).StoryDraft);
            Assert.Single((await store.GetAsync(bottle.Id, now, ct))!.Segments);
            Assert.True(await store.CancelDraftAsync(20, draft.StoryDraftId.Value, ct));
            Assert.False(await store.TryStartEditingAsync(draft, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_reads_and_completed_list_respect_legacy_blocks_in_both_directions()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-legacy-block-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "legacy-block", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AppendAsync(bottle.Id, 20, "continuation", now, ct);
            await store.CloseExpiredAsync(now.AddDays(7), ct);
            Assert.NotNull(await store.GetAuthorizedAsync(bottle.Id, 20, true, now.AddDays(7), ct));
            Assert.Single(await store.ListCompletedAsync(20, now.AddDays(7), 5, 0, ct));

            await store.SaveAsync(new UserState { UserId = 10, BlockedUserIds = [20] }, ct);
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 20, true, now.AddDays(7), ct));
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 10, true, now.AddDays(7), ct));
            Assert.Empty(await store.ListCompletedAsync(20, now.AddDays(7), 5, 0, ct));
            Assert.Empty(await store.ListCompletedAsync(10, now.AddDays(7), 5, 0, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Starting_story_draft_rechecks_eligibility_in_storage()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-start-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-start", AuthorUserId = 10,
                Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            UserState Draft(long user, int count = 1) => new()
            {
                UserId = user, IsContinuingStory = true, StoryBottleId = bottle.Id,
                StoryDraftId = Guid.NewGuid(), StoryDraftSegmentCount = count
            };
            Assert.False(await store.TryStartEditingAsync(Draft(20), ct));
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            Assert.False(await store.TryStartEditingAsync(Draft(20, 2), ct));
            Assert.True(await store.AddBlockAsync(10, 20, now, ct));
            Assert.False(await store.TryStartEditingAsync(Draft(20), ct));
            Assert.False((await store.GetAsync(20, ct)).IsContinuingStory);
            await store.RecordPickupAsync(30, bottle.Id, now, ct);
            Assert.True(await store.TryStartEditingAsync(Draft(30), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Story_read_rechecks_membership_blocks_bans_and_expiry()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-read-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "read-auth", AuthorUserId = 10,
                Content = "opening", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            Assert.NotNull(await store.GetAuthorizedAsync(bottle.Id, 20, false, now, ct));
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 20, true, now, ct));
            await store.AppendAsync(bottle.Id, 20, "continuation", now, ct);
            await store.CloseExpiredAsync(now.AddDays(7), ct);
            Assert.Equal(2, (await store.GetAuthorizedAsync(bottle.Id, 20, true, now.AddDays(7), ct))!.Segments.Count);
            Assert.NotNull(await store.GetAuthorizedAsync(bottle.Id, 10, true, now.AddDays(7), ct));
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 30, true, now.AddDays(7), ct));
            await store.AddBlockAsync(20, 10, now.AddDays(7), ct);
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 20, true, now.AddDays(7), ct));
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 10, true, now.AddDays(7), ct));
            await store.BanAsync(20, now.AddDays(8), "test", ct);
            Assert.Null(await store.GetAuthorizedAsync(bottle.Id, 10, true, now.AddDays(7), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Draft_append_rechecks_pickup_eligibility_in_storage()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-draft-eligibility-");
        try
        {
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Domain.Bottles.Bottle
            { Id = Guid.NewGuid(), BottleNo = "story-eligibility", AuthorUserId = 10, Content = "start", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            var draft = Guid.NewGuid();
            await store.SaveAsync(new Application.Users.UserState
            { UserId = 20, IsContinuingStory = true, StoryBottleId = bottle.Id, StoryDraftId = draft, StoryDraftSegmentCount = 1 }, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendDraftAsync(bottle.Id, 20, "text", now, ct, draft));
            Assert.Equal("", (await store.GetAsync(20, ct)).StoryDraft);
            await store.RecordPickupAsync(20, bottle.Id, now, ct);
            await store.AppendDraftAsync(bottle.Id, 20, "text", now, ct, draft);
            Assert.Equal("text", (await store.GetAsync(20, ct)).StoryDraft);
            await store.SubmitDraftAsync(bottle.Id, 20, draft, "text", now, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendDraftAsync(bottle.Id, 20, "again", now, ct, draft));
        }
        finally { directory.Delete(recursive: true); }
    }
    [Fact]
    public async Task Stale_story_draft_is_preserved_when_another_participant_submits()
    {
        var directory = Directory.CreateTempSubdirectory("drift-story-version-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new Application.Common.SystemClock();
            var now = clock.UtcNow;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "story-version", AuthorUserId = 10,
                Content = "开头", CreatedAt = now, IsStoryBottle = true };
            await store.AddAsync(bottle, ct);
            foreach (var user in new long[] { 20, 30 })
            {
                await store.SaveAsync(new UserState { UserId = user, PickupQuota = 1 }, ct);
                var pickup = await store.TryPickupAsync(user, now, now.AddDays(-90), 1, false, ct);
                Assert.Equal(bottle.Id, pickup.Bottle!.Id);
            }
            var service = new StoryService(store, store, clock, store, store, store);
            await service.StartContinuationAsync(20, bottle.Id, ct);
            await service.StartContinuationAsync(30, bottle.Id, ct);
            await service.AppendDraftAsync(20, "先续", ct);
            await service.AppendDraftAsync(30, "另一段", ct);
            var first = await store.GetAsync(20, ct);
            await service.StartContinuationAsync(20, bottle.Id, ct);
            var resumed = await store.GetAsync(20, ct);
            Assert.Equal(first.StoryDraftId, resumed.StoryDraftId);
            Assert.Equal("先续", resumed.StoryDraft);
            var second = await store.GetAsync(30, ct);
            await service.SubmitAsync(20, ct, first.StoryDraftId!.Value);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SubmitAsync(30, ct, second.StoryDraftId!.Value));
            Assert.Contains("故事版本已变化", error.Message);
            Assert.Equal("另一段", (await store.GetAsync(30, ct)).StoryDraft);
            Assert.Equal(2, (await store.GetAsync(bottle.Id, now, ct))!.Segments.Count);
            var draftId = second.StoryDraftId!.Value;
            var preview = await service.PreviewDraftAsync(30, draftId, ct);
            Assert.Equal(2, preview.Segments.Count);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmDraftVersionAsync(30, draftId, 1, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmDraftVersionAsync(20, draftId, 2, ct));
            Assert.True(await store.ReportSegmentAsync(bottle.Id, 2, 30, "violence", now, ct));
            Assert.False(await store.RebaseDraftAsync(30, draftId, 2, now, ct));
            Assert.Equal(1, (await store.GetAsync(30, ct)).StoryDraftSegmentCount);
            var report = Assert.Single(await store.ListSegmentReportsAsync(10, ct));
            Assert.True(await store.ResolveSegmentReportAsync(report.Id, 99, false, now, ct));
            await service.ConfirmDraftVersionAsync(30, draftId, preview.Segments.Count, ct);
            var completed = await service.SubmitAsync(30, ct, draftId);
            Assert.Equal(3, completed.Segments.Count);
            Assert.Equal("另一段", completed.Segments[2].Content);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmDraftVersionAsync(30, draftId, 2, ct));
        }
        finally { directory.Delete(recursive: true); }
    }
}
