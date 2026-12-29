using Microsoft.Data.Sqlite;

namespace Infrastructure.Sqlite;

public sealed partial class SqliteStore
{
    public async Task<DateTimeOffset?> GetTelegramDeliveryCooldownAsync(CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT UntilUtc FROM TelegramDeliveryCooldown WHERE Id=1";
        return await cmd.ExecuteScalarAsync(ct) is string value ? ParseDt(value) : null;
    }

    public async Task ExtendTelegramDeliveryCooldownAsync(DateTimeOffset untilUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO TelegramDeliveryCooldown(Id,UntilUtc) VALUES(1,$until)
            ON CONFLICT(Id) DO UPDATE SET UntilUtc=MAX(UntilUtc,excluded.UntilUtc)
            """;
        cmd.Parameters.AddWithValue("$until", Dt(untilUtc));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
