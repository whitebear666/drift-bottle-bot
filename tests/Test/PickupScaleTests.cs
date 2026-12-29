using System.Diagnostics;
using Application.Bottles.Contracts;
using Application.Users;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace Test;

public sealed class PickupScaleTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Photo_review_candidates_search_hash_and_band_indexes()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-plan-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            await new SqliteStore(connection).InitializeAsync();
            var field = typeof(SqliteStore).GetField("PublishedPhotoCandidatesSql",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var sql = Assert.IsType<string>(field!.GetRawConstantValue());
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            cmd.Parameters.AddWithValue("$sha", new string('A', 64));
            var plan = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) plan.Add(reader.GetString(3));
            Assert.Contains(plan, line => line.Contains("SEARCH") && line.Contains("IX_PhotoBottleRecords_Sha256_NoCase"));
            Assert.Contains(plan, line => line.Contains("SEARCH f ") && line.Contains("IX_PhotoFingerprintBands_Value"));
            Assert.DoesNotContain(plan, line => line.Contains("SCAN p"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task First_publish_cohort_uses_bounded_date_search_and_author_lookup()
    {
        var directory = Directory.CreateTempSubdirectory("drift-cohort-plan-");
        try
        {
            var connection = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString();
            await new SqliteStore(connection).InitializeAsync();
            var field = typeof(SqliteStore).GetField("FirstPublishInWindow",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var sql = Assert.IsType<string>(field!.GetRawConstantValue());
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql + "SELECT COUNT(*) FROM FirstPublish";
            cmd.Parameters.AddWithValue("$from", "2026-06-01T00:00:00.0000000+00:00");
            cmd.Parameters.AddWithValue("$end", "2026-07-01T00:00:00.0000000+00:00");
            var plan = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) plan.Add(reader.GetString(3));
            Assert.Contains(plan, line => line.Contains("SEARCH p ") && line.Contains("IX_ProductEvents_Name_Time"));
            Assert.Contains(plan, line => line.Contains("SEARCH prior ") && line.Contains("IX_ProductEvents_FirstPublish"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Ten_thousand_bottles_use_ring_index_and_pick_atomically()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-scale-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "scale.db"), Pooling = false
            }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.SaveAsync(new UserState { UserId = 20, PickupQuota = 2 }, ct);
            await using (var db = new SqliteConnection(connection))
            {
                await db.OpenAsync(ct);
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    WITH RECURSIVE numbers(n) AS (
                      SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<10000
                    )
                    INSERT INTO Bottles(Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,IsNightSea,IsStoryBottle)
                    SELECT printf('%08x-0000-4000-8000-%012x',n,n),printf('scale-%d',n),10,'test',$at,0,0,0 FROM numbers;
                    """;
                cmd.Parameters.AddWithValue("$at", now.ToUniversalTime().ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct);
                cmd.CommandText = "EXPLAIN QUERY PLAN SELECT Id FROM Bottles INDEXED BY IX_Bottles_PickupRing WHERE IsNightSea=0 AND IsDeleted=0 AND Id>='50000000' ORDER BY Id LIMIT 1";
                await using var plan = await cmd.ExecuteReaderAsync(ct);
                var details = new List<string>();
                while (await plan.ReadAsync(ct)) details.Add(plan.GetString(3));
                Assert.Contains(details, detail => detail.Contains("IX_Bottles_PickupRing") && detail.Contains("SEARCH"));
            }
            var timer = Stopwatch.StartNew();
            var first = await store.TryPickupAsync(20, now, now.AddDays(-90), 10, false, ct);
            var second = await store.TryPickupAsync(20, now.AddMinutes(2), now.AddDays(-90), 10, false, ct);
            timer.Stop();
            Assert.Equal(AtomicPickupFailure.None, first.Failure);
            Assert.Equal(AtomicPickupFailure.None, second.Failure);
            Assert.NotEqual(first.Bottle!.Id, second.Bottle!.Id);
            Assert.Equal(0, second.PickupQuota);
            output.WriteLine($"10,000 bottles, two atomic pickups: {timer.ElapsedMilliseconds} ms (local only)");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
