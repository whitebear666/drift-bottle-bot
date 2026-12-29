using Application.Administration;
using Microsoft.Data.Sqlite;

namespace Infrastructure.Sqlite;

public sealed partial class SqliteStore
{
    private static WebAdminAccount ReadAdmin(SqliteDataReader reader)
        => new(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetString(3));

    public async Task<WebAdminAccount?> FindWebAdminAsync(string username, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Username,PasswordHash,Enabled,SecurityStamp FROM WebAdminAccounts WHERE Username=$name";
        Add(cmd, ("$name", username));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAdmin(reader) : null;
    }

    public async Task<IReadOnlyList<WebAdminAccount>> ListWebAdminsAsync(CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Username,PasswordHash,Enabled,SecurityStamp FROM WebAdminAccounts ORDER BY Username";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<WebAdminAccount>();
        while (await reader.ReadAsync(ct)) result.Add(ReadAdmin(reader));
        return result;
    }

    public async Task BootstrapWebAdminAsync(string username, string hash, CancellationToken ct)
    {
        if (!WebAdminPasswords.ValidUsername(username) || !WebAdminPasswords.TryParse(hash, out _, out _, out _))
            throw new InvalidOperationException("Invalid bootstrap administrator configuration.");
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var inserted = await ExecuteInTransactionAsync(db, tx, """
            INSERT INTO WebAdminAccounts(Username,PasswordHash,Enabled,SecurityStamp,CreatedAtUtc)
            SELECT $name,$hash,1,$stamp,$now WHERE NOT EXISTS(SELECT 1 FROM WebAdminAccounts)
            """, ct, ("$name", username), ("$hash", hash), ("$stamp", Guid.NewGuid().ToString("N")), ("$now", Dt(DateTimeOffset.UtcNow)));
        if (inserted > 0) await WebAdminAuditAsync(db, tx, username, "admin.account.bootstrap", username, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<bool> ChangeWebAdminAsync(string actor, string actorStamp, string target, string action, string? hash, CancellationToken ct)
    {
        if (!WebAdminPasswords.ValidUsername(target) || action is not ("create" or "reset" or "enable" or "disable")) return false;
        if ((action is "create" or "reset") && (hash is null || !WebAdminPasswords.TryParse(hash, out _, out _, out _))) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        await using (var check = db.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT 1 FROM WebAdminAccounts WHERE Username=$actor AND SecurityStamp=$stamp AND Enabled=1";
            Add(check, ("$actor", actor), ("$stamp", actorStamp));
            if (await check.ExecuteScalarAsync(ct) is null) return false;
        }
        var stamp = Guid.NewGuid().ToString("N");
        int changed;
        if (action == "create")
            changed = await ExecuteInTransactionAsync(db, tx, """
                INSERT OR IGNORE INTO WebAdminAccounts(Username,PasswordHash,Enabled,SecurityStamp,CreatedAtUtc)
                VALUES($name,$hash,1,$stamp,$now)
                """, ct, ("$name", target), ("$hash", hash!), ("$stamp", stamp), ("$now", Dt(DateTimeOffset.UtcNow)));
        else if (action == "reset")
            changed = await ExecuteInTransactionAsync(db, tx, "UPDATE WebAdminAccounts SET PasswordHash=$hash,SecurityStamp=$stamp WHERE Username=$name",
                ct, ("$hash", hash!), ("$stamp", stamp), ("$name", target));
        else
            changed = await ExecuteInTransactionAsync(db, tx, """
                UPDATE WebAdminAccounts SET Enabled=$enabled,SecurityStamp=$stamp WHERE Username=$name AND Enabled<>$enabled
                AND ($enabled=1 OR (SELECT COUNT(*) FROM WebAdminAccounts WHERE Enabled=1)>1)
                """, ct, ("$enabled", action == "enable" ? 1 : 0), ("$stamp", stamp), ("$name", target));
        if (changed == 0) return false;
        await WebAdminAuditAsync(db, tx, actor, "admin.account." + action, target, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private static Task<int> WebAdminAuditAsync(SqliteConnection db, SqliteTransaction tx, string actor, string action, string target, CancellationToken ct)
        => ExecuteInTransactionAsync(db, tx, "INSERT INTO AdminAudit(AdminUserId,Action,Target,Details,CreatedAtUtc) VALUES($actor,$action,$target,'Web account management',$now)",
            ct, ("$actor", AdminAuditIdentity.FromUsername(actor)), ("$action", action), ("$target", target), ("$now", Dt(DateTimeOffset.UtcNow)));

    // Offline recovery requires direct write access to the database, not a web session.
    public async Task<bool> RecoverWebAdminAsync(string username, string hash, string operatorName, CancellationToken ct)
    {
        if (!WebAdminPasswords.ValidUsername(username) || !WebAdminPasswords.TryParse(hash, out _, out _, out _) ||
            string.IsNullOrWhiteSpace(operatorName)) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var changed = await ExecuteInTransactionAsync(db, tx, """
            UPDATE WebAdminAccounts SET PasswordHash=$hash,Enabled=1,SecurityStamp=$stamp WHERE Username=$name
            """, ct, ("$hash", hash), ("$stamp", Guid.NewGuid().ToString("N")), ("$name", username));
        if (changed != 1) return false;
        await ExecuteInTransactionAsync(db, tx, """
            INSERT INTO AdminAudit(AdminUserId,Action,Target,Details,CreatedAtUtc)
            VALUES(0,'admin.account.offline_recovery',$name,$operator,$now)
            """, ct, ("$name", username), ("$operator", "OS operator: " + operatorName), ("$now", Dt(DateTimeOffset.UtcNow)));
        await tx.CommitAsync(ct);
        return true;
    }
}
