using Domain.Bottles;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Application.BlindExchange;
using Application.Common;
using Application.NightSea;
using Bot;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using System.Reflection;

namespace Test;

public sealed class BottleExpiryTests
{
    [Fact]
    public async Task Bot_dispatch_cycle_uses_configured_expiry_without_sending_messages()
    {
        var directory = Directory.CreateTempSubdirectory("drift-expiry-dispatch-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var old = new Bottle { Id = Guid.NewGuid(), BottleNo = "old", AuthorUserId = 1, Content = "test", CreatedAt = now.AddDays(-8) };
            var fresh = new Bottle { Id = Guid.NewGuid(), BottleNo = "fresh", AuthorUserId = 2, Content = "test", CreatedAt = now.AddDays(-6) };
            await store.AddAsync(old, ct);
            await store.AddAsync(fresh, ct);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Bottles:ExpireDays"] = "7" }).Build();
            var bot = DispatchProxy.Create<ITelegramBotClient, NoTelegram>();
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, new SystemClock()), store, store, store,
                Options.Create(new BlindExchangeOptions()), configuration, NullLogger<NotificationDispatcher>.Instance, bot);
            await dispatcher.DispatchCycleAsync(ct);
            var bottles = (Application.Bottles.Contracts.IBottleRepository)store;
            Assert.True((await bottles.GetByIdAsync(old.Id, ct))!.IsDeleted);
            Assert.False((await bottles.GetByIdAsync(fresh.Id, ct))!.IsDeleted);
        }
        finally { directory.Delete(recursive: true); }
    }

    public class NoTelegram : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => throw new InvalidOperationException("Unexpected Telegram call: " + method?.Name);
    }

    [Fact]
    public async Task Expiry_waits_for_pending_message_and_photo_reviews()
    {
        var directory = Directory.CreateTempSubdirectory("drift-expiry-review-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var messageBottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "message", AuthorUserId = 1, Content = "test", CreatedAt = now.AddDays(-91) };
            var photoBottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "photo", AuthorUserId = 2, Content = "test", CreatedAt = now.AddDays(-91) };
            await store.AddAsync(messageBottle, ct);
            await store.AddAsync(photoBottle, ct);
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Threads(Id,BottleId,AuthorUserId,PickerUserId,CreatedAtUtc,LastMessageAtUtc)
                  VALUES($thread,$b,1,3,$at,$at);
                INSERT INTO MessageReports(MessageId,ThreadId,ReporterUserId,Reason,ReportedAtUtc)
                  VALUES($message,$thread,3,'minor',$at);
                INSERT INTO PhotoBottleRecords(BottleId,ImageFileId,Sha256,FingerprintsJson,Status,CreatedAtUtc)
                  VALUES($photo,'file','hash','[]','Quarantined',$at);
                """;
            cmd.Parameters.AddWithValue("$thread", Guid.NewGuid().ToString("D"));
            cmd.Parameters.AddWithValue("$message", Guid.NewGuid().ToString("D"));
            cmd.Parameters.AddWithValue("$b", messageBottle.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$photo", photoBottle.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$at", now.ToUniversalTime().ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.Equal(0, await store.DeleteExpiredAsync(now.AddDays(-90), now, ct));
            cmd.CommandText = "UPDATE MessageReports SET Status='Retained'; UPDATE PhotoBottleRecords SET Status='Published';";
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.Equal(2, await store.DeleteExpiredAsync(now.AddDays(-90), now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Expiry_preserves_held_and_story_bottles_and_is_idempotent()
    {
        var directory = Directory.CreateTempSubdirectory("drift-bottle-expiry-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var old = new Bottle { Id = Guid.NewGuid(), BottleNo = "old", AuthorUserId = 1, Content = "old", CreatedAt = now.AddDays(-91) };
            var held = new Bottle { Id = Guid.NewGuid(), BottleNo = "held", AuthorUserId = 2, Content = "held", CreatedAt = now.AddDays(-91) };
            var story = new Bottle { Id = Guid.NewGuid(), BottleNo = "story", AuthorUserId = 3, Content = "story", CreatedAt = now.AddDays(-91), IsStoryBottle = true };
            var fresh = new Bottle { Id = Guid.NewGuid(), BottleNo = "fresh", AuthorUserId = 4, Content = "fresh", CreatedAt = now };
            foreach (var bottle in new[] { old, held, story, fresh }) await store.AddAsync(bottle, ct);
            await store.SetModerationHoldAsync(held.Id, true, now, ct);
            Assert.Equal(1, await store.DeleteExpiredAsync(now.AddDays(-90), now, ct));
            Assert.Equal(0, await store.DeleteExpiredAsync(now.AddDays(-90), now, ct));
            Assert.True((await ((Application.Bottles.Contracts.IBottleRepository)store).GetByIdAsync(old.Id, ct))!.IsDeleted);
            foreach (var bottle in new[] { held, story, fresh })
                Assert.False((await ((Application.Bottles.Contracts.IBottleRepository)store).GetByIdAsync(bottle.Id, ct))!.IsDeleted);
            await store.SetModerationHoldAsync(held.Id, false, now, ct);
            Assert.Equal(1, await store.DeleteExpiredAsync(now.AddDays(-90), now, ct));
        }
        finally { directory.Delete(recursive: true); }
    }
}
