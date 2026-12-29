using Application.Common;
using Application.Conversations;
using Domain.Bottles;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class ConversationAvailabilityTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    public async Task Revoked_night_consent_blocks_old_reply_buttons_and_preview(long revokedUser)
    {
        var dir = Directory.CreateTempSubdirectory("drift-night-reply-consent-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var clock = new SystemClock();
            var ct = CancellationToken.None;
            await store.ConfirmAgeForTestAsync(10, clock.UtcNow.AddMinutes(-1), ct);
            await store.ConfirmAgeForTestAsync(20, clock.UtcNow.AddMinutes(-1), ct);
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "night-reply", AuthorUserId = 10,
                Content = "test", CreatedAt = clock.UtcNow, IsNightSea = true };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, clock.UtcNow, ct);
            var service = new ConversationService(clock, store, store, store, store, store, store, store, store);
            await service.StartFromBottleAsync(20, bottle.Id, ct);
            var thread = (await store.GetAsync(20, ct)).ReplyThreadId!.Value;
            await service.AppendDraftAsync(20, "draft", ct);
            await store.RevokeAdultAsync(revokedUser, clock.UtcNow, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PeekSendAsync(20, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CommitSendAsync(20, ct));
            await service.CancelAsync(20, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartFromThreadAsync(10, thread, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartFromBottleAsync(20, bottle.Id, ct));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_or_deleted_bottle_cannot_start_or_commit_reply(bool delete)
    {
        var dir = Directory.CreateTempSubdirectory("drift-conversation-availability-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var clock = new SystemClock();
            var ct = CancellationToken.None;
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "availability", AuthorUserId = 10,
                Content = "test", CreatedAt = clock.UtcNow };
            await store.AddAsync(bottle, ct);
            await store.RecordPickupAsync(20, bottle.Id, clock.UtcNow, ct);
            var service = new ConversationService(clock, store, store, store, store, store, store, store);
            await service.StartFromBottleAsync(20, bottle.Id, ct);
            await service.AppendDraftAsync(20, "draft", ct);
            if (delete) await store.DeleteByIdAsync(bottle.Id, 10, clock.UtcNow, ct);
            else await store.SetModerationHoldAsync(bottle.Id, true, clock.UtcNow, ct);
            Assert.False(await store.IsAvailableForConversationAsync(bottle.Id, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PeekSendAsync(20, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CommitSendAsync(20, ct));
            Assert.Equal("draft", (await store.GetAsync(20, ct)).ReplyDraft);
            await service.CancelAsync(20, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartFromBottleAsync(20, bottle.Id, ct));
        }
        finally { dir.Delete(recursive: true); }
    }
}
