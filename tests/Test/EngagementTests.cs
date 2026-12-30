using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Domain.Bottles;

namespace Test;

public sealed class EngagementTests
{
    [Fact]
    public async Task Regional_pickup_prefers_region_then_falls_back()
    {
        var dir = Directory.CreateTempSubdirectory("drift-region-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            foreach (var user in new long[] { 10, 20, 30 }) await store.RegisterUserAsync(user, now, 3, ct);
            await store.SetRegionAsync(10, "华东", ct);
            await store.SetRegionAsync(20, "华南", ct);
            await store.SetRegionAsync(30, "华东", ct);
            var east = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = east, BottleNo = "east", AuthorUserId = 10, Content = "east", CreatedAt = now }, ct);
            await store.AddAsync(new Bottle { Id = Guid.NewGuid(), BottleNo = "south", AuthorUserId = 20, Content = "south", CreatedAt = now }, ct);
            var first = await store.TryPickupAsync(30, now, now.AddDays(-90), 100, false, ct);
            Assert.Equal(east, first.Bottle?.Id);
            var later = now.AddMinutes(2);
            var second = await store.TryPickupAsync(30, later, later.AddDays(-90), 100, false, ct);
            Assert.Equal(20L, second.Bottle?.AuthorUserId);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Daily_seed_is_published_once_per_beijing_date()
    {
        var dir = Directory.CreateTempSubdirectory("drift-seed-");
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var now = DateTimeOffset.Parse("2027-02-26T16:00:00Z");
            var date = Application.Administration.DailyTopics.BeijingDate(now);
            Assert.Equal(new DateOnly(2027, 2, 27), date);
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
                store.PublishDailySeedAsync(10, date, now, CancellationToken.None))));
            Assert.Single(results.Where(x => x));
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM Bottles WHERE Content LIKE '【运营话题】%'";
            Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Identity_unlock_requires_both_participants_and_mutual_consent()
    {
        var dir = Directory.CreateTempSubdirectory("drift-unlock-");
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.RegisterUserAsync(10, now, 3, ct);
            await store.RegisterUserAsync(20, now, 3, ct);
            var bottle = Guid.NewGuid();
            var thread = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = bottle, BottleNo = "unlock", AuthorUserId = 10, Content = "hello", CreatedAt = now }, ct);
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO Threads VALUES($t,$b,10,20,$at,$at);
                    INSERT INTO Messages(Id,ThreadId,FromUserId,ToUserId,Content,CreatedAtUtc) VALUES
                    ($m1,$t,10,20,'a',$at),($m2,$t,10,20,'b',$at),($m3,$t,20,10,'c',$at),($m4,$t,20,10,'d',$at);
                    INSERT INTO ConversationMessageOutbox(MessageId,Status,AvailableAtUtc,SentAtUtc) VALUES
                    ($m1,'Sent',$at,$at),($m2,'Sent',$at,$at),($m3,'Sent',$at,$at),($m4,'Sent',$at,$at);
                    """;
                cmd.Parameters.AddWithValue("$t", thread.ToString("D"));
                cmd.Parameters.AddWithValue("$b", bottle.ToString("D"));
                cmd.Parameters.AddWithValue("$at", now.ToString("O"));
                foreach (var key in new[] { "$m1", "$m2", "$m3", "$m4" }) cmd.Parameters.AddWithValue(key, Guid.NewGuid().ToString("D"));
                await cmd.ExecuteNonQueryAsync();
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ConsentToUnlockAsync(30, thread, "outsider", ct));
            Assert.Null((await store.ConsentToUnlockAsync(10, thread, "alice123", ct)).OtherUsername);
            Assert.Equal("alice123", (await store.ConsentToUnlockAsync(20, thread, "bob123", ct)).OtherUsername);
            Assert.Equal("bob123", (await store.ConsentToUnlockAsync(10, thread, "alice123", ct)).OtherUsername);
            await store.RevokeUnlockConsentAsync(20, thread, ct);
            Assert.False(await store.HasUnlockConsentAsync(20, thread, "bob123", ct));
            Assert.Null((await store.ConsentToUnlockAsync(10, thread, "alice123", ct)).OtherUsername);
            await store.ConsentToUnlockAsync(20, thread, "newbob123", ct);
            await store.RevokeStaleUnlockConsentAsync(20, thread, "bob123", ct);
            Assert.True(await store.HasUnlockConsentAsync(20, thread, "newbob123", ct));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Codes_regions_and_favorites_respect_ownership_and_visibility()
    {
        var dir = Directory.CreateTempSubdirectory("drift-engagement-");
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.RegisterUserAsync(10, now, 3, ct);
            await store.RegisterUserAsync(20, now, 3, ct);
            var code = await store.GetOrCreateReferralCodeAsync(10, ct);
            Assert.Equal(code, await store.GetOrCreateReferralCodeAsync(10, ct));
            Assert.Equal(10L, await store.ResolveReferralCodeAsync(code, ct));
            Assert.Null(await store.ResolveReferralCodeAsync("10", ct));
            await store.SetRegionAsync(10, "华东", ct);
            var id = Guid.NewGuid();
            await store.AddAsync(new Bottle { Id = id, BottleNo = "test", AuthorUserId = 10, Content = "hello", CreatedAt = now }, ct);
            await store.SetRegionAsync(10, "华南", ct);
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT Region FROM BottleRegions WHERE BottleId=$b";
                cmd.Parameters.AddWithValue("$b", id.ToString("D"));
                Assert.Equal("华东", await cmd.ExecuteScalarAsync());
            }
            Assert.False(await store.SetFavoriteAsync(20, id, true, ct));
            await store.RecordPickupAsync(20, id, now, ct);
            Assert.True(await store.SetFavoriteAsync(20, id, true, ct));
            Assert.True(await store.IsFavoriteAsync(20, id, ct));
            Assert.False(await store.IsFavoriteAsync(10, id, ct));
            Assert.Equal(1, (await store.GetPersonalStatsAsync(20, ct)).Favorites);
            await store.DeleteByIdAsync(id, 10, now, ct);
            Assert.False(await store.SetFavoriteAsync(20, id, true, ct));
            Assert.True(await store.SetFavoriteAsync(20, id, false, ct));
        }
        finally { dir.Delete(recursive: true); }
    }
}
