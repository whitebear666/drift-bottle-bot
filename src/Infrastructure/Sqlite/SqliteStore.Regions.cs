using Application.Administration;

namespace Infrastructure.Sqlite;

public sealed partial class SqliteStore
{
    public Task<string?> GetRegionAsync(long userId, CancellationToken ct)
        => ScalarText("SELECT Region FROM UserRegions WHERE UserId=$u", ct, ("$u", userId));

    public async Task SetRegionAsync(long userId, string? region, CancellationToken ct)
    {
        if (userId <= 0 || !RegionalPool.IsValid(region)) throw new InvalidOperationException("无效地区。");
        if (region is null) await Execute("DELETE FROM UserRegions WHERE UserId=$u", ct, ("$u", userId));
        else await Execute("INSERT INTO UserRegions(UserId,Region) VALUES($u,$r) ON CONFLICT(UserId) DO UPDATE SET Region=excluded.Region", ct,
            ("$u", userId), ("$r", region));
    }
}
