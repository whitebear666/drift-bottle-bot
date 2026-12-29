using Application.Administration;

namespace Infrastructure.Sqlite;

public sealed partial class SqliteStore
{
    public async Task<bool> PublishDailySeedAsync(long operatorId, DateOnly date, DateTimeOffset now, CancellationToken ct)
    {
        if (operatorId <= 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var key = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM DailySeeds WHERE SeedDate=$d", ct, ("$d", key)) != 0) return false;
        var id = Id(Guid.NewGuid());
        await ExecuteInTransactionAsync(db, tx, """
            INSERT INTO Bottles(Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,IsNightSea,IsStoryBottle)
            VALUES($id,$no,$author,$content,$at,0,0,0)
            """, ct, ("$id", id), ("$no", "SEED-" + id), ("$author", operatorId),
            ("$content", "【运营话题】" + DailyTopics.ForDate(date)), ("$at", Dt(now)));
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO DailySeeds(SeedDate,BottleId,OperatorId) VALUES($d,$b,$u)", ct,
            ("$d", key), ("$b", id), ("$u", operatorId));
        await tx.CommitAsync(ct);
        return true;
    }
}
