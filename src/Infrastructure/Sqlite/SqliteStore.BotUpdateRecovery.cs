using Application.Common;

namespace Infrastructure.Sqlite;

public sealed partial class SqliteStore : IBotUpdateRecoveryRepository
{
    public async Task<bool> AuthorizeSkipAsync(long botId, int updateId, string operatorName, CancellationToken ct)
    {
        if (botId <= 0 || updateId <= 0 || string.IsNullOrWhiteSpace(operatorName) || operatorName.Length > 128) return false;
        return await Execute("""
            INSERT INTO BotUpdateRecovery(BotId,UpdateId,OperatorName,AuthorizedAtUtc) VALUES($bot,$id,$operator,$at)
            ON CONFLICT(BotId,UpdateId) DO UPDATE SET OperatorName=excluded.OperatorName,
              AuthorizedAtUtc=excluded.AuthorizedAtUtc,AppliedAtUtc=NULL
            """, ct, ("$bot", botId), ("$id", updateId), ("$operator", operatorName), ("$at", Dt(DateTimeOffset.UtcNow))) == 1;
    }

    public async Task<bool> TryApplySkipAsync(long botId, int updateId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        // Most updates have no recovery record. Avoid taking SQLite's write lock
        // on the normal polling path; the conditional UPDATE still rechecks eligibility.
        if (!await Exists("SELECT 1 FROM BotUpdateRecovery WHERE BotId=$bot AND UpdateId=$id", ct,
            ("$bot", botId), ("$id", updateId))) return false;
        // Telegram retains pending updates for at most 24 hours. Preserve an applied
        // decision across a crash, but do not suppress a future reused update ID forever.
        return await Execute("""
            UPDATE BotUpdateRecovery SET AppliedAtUtc=COALESCE(AppliedAtUtc,$now)
            WHERE BotId=$bot AND UpdateId=$id AND
              ((AppliedAtUtc IS NULL AND AuthorizedAtUtc BETWEEN $cutoff AND $now)
                OR AppliedAtUtc BETWEEN $replayCutoff AND $now)
            """, ct, ("$bot", botId), ("$id", updateId), ("$now", Dt(now)),
            ("$cutoff", Dt(now.AddHours(-1))), ("$replayCutoff", Dt(now.AddHours(-48)))) == 1;
    }
}
