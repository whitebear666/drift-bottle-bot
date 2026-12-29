using Application.Administration;

namespace Infrastructure.Sqlite;

public sealed partial class SqliteStore
{
    public async Task<string> GetOrCreateReferralCodeAsync(long userId, CancellationToken ct)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var code = await ScalarTextInTransaction(db, tx, "SELECT Code FROM ReferralCodes WHERE UserId=$u", ct, ("$u", userId));
        if (code is null)
        {
            code = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            await ExecuteInTransactionAsync(db, tx, "INSERT INTO ReferralCodes(UserId,Code) VALUES($u,$c)", ct, ("$u", userId), ("$c", code));
        }
        await tx.CommitAsync(ct);
        return code;
    }

    public async Task<long?> ResolveReferralCodeAsync(string code, CancellationToken ct)
    {
        if (code.Length != 32 || !code.All(Uri.IsHexDigit)) return null;
        var value = await ScalarText("SELECT CAST(UserId AS TEXT) FROM ReferralCodes WHERE Code=$c", ct, ("$c", code));
        return long.TryParse(value, out var id) ? id : null;
    }

    public Task<bool> IsFavoriteAsync(long userId, Guid bottleId, CancellationToken ct)
        => Exists("SELECT 1 FROM BottleFavorites WHERE UserId=$u AND BottleId=$b", ct, ("$u", userId), ("$b", Id(bottleId)));

    public async Task<bool> SetFavoriteAsync(long userId, Guid bottleId, bool saved, CancellationToken ct)
    {
        if (userId <= 0 || bottleId == Guid.Empty) return false;
        if (!saved)
        {
            await Execute("DELETE FROM BottleFavorites WHERE UserId=$u AND BottleId=$b", ct,
                ("$u", userId), ("$b", Id(bottleId)));
            return true;
        }
        var bottle = await FindBottle("Id", Id(bottleId), ct);
        if (bottle is null) return false;
        var now = _transactionClock?.UtcNow ?? DateTimeOffset.UtcNow;
        if (!await CanDeliverPickupAsync(userId, bottleId, bottle.IsNightSea, now, now.AddDays(-36500), ct)) return false;
        await Execute("INSERT OR IGNORE INTO BottleFavorites(UserId,BottleId,SavedAtUtc) VALUES($u,$b,$at)", ct,
            ("$u", userId), ("$b", Id(bottleId)), ("$at", Dt(now)));
        return true;
    }

    public async Task<IReadOnlyList<Guid>> ListFavoritesAsync(long userId, int skip, int take, CancellationToken ct)
    {
        var result = new List<Guid>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT BottleId FROM BottleFavorites WHERE UserId=$u ORDER BY SavedAtUtc DESC,BottleId LIMIT $take OFFSET $skip";
        Add(cmd, ("$u", userId), ("$take", Math.Clamp(take, 1, 50)), ("$skip", Math.Max(0, skip)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) if (Guid.TryParse(reader.GetString(0), out var id)) result.Add(id);
        return result;
    }

    public async Task<PersonalStats> GetPersonalStatsAsync(long userId, CancellationToken ct)
    {
        var published = await ScalarInt("SELECT COUNT(*) FROM Bottles WHERE AuthorUserId=$u", ct, ("$u", userId));
        var picked = await ScalarInt("SELECT COUNT(*) FROM Pickups WHERE PickerUserId=$u", ct, ("$u", userId));
        var received = await ScalarInt("SELECT COUNT(*) FROM Pickups p JOIN Bottles b ON b.Id=p.BottleId WHERE b.AuthorUserId=$u", ct, ("$u", userId));
        var likes = await ScalarInt("SELECT COUNT(*) FROM Likes l JOIN Bottles b ON b.Id=l.BottleId WHERE b.AuthorUserId=$u", ct, ("$u", userId));
        var favorites = await ScalarInt("SELECT COUNT(*) FROM BottleFavorites WHERE UserId=$u", ct, ("$u", userId));
        return new PersonalStats(published, picked, received, likes, favorites);
    }
}
