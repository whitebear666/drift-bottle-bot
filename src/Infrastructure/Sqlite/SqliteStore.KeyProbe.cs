namespace Infrastructure.Sqlite;

public sealed partial class SqliteStore
{
    public async Task EnsureAdminKeyProbeAsync(Func<bool, string> create, Func<string, bool> validate, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var existing = await ScalarTextInTransaction(db, tx,
            "SELECT Details FROM AdminAudit WHERE Action='admin.keyring.probe' ORDER BY Id LIMIT 1", ct);
        if (existing is null)
        {
            var hasAdmins = await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM WebAdminAccounts", ct) > 0;
            await ExecuteInTransactionAsync(db, tx, """
                INSERT INTO AdminAudit(AdminUserId,Action,Target,Details,CreatedAtUtc)
                VALUES(0,'admin.keyring.probe','data-protection',$value,$at)
                """, ct, ("$value", create(hasAdmins)), ("$at", Dt(DateTimeOffset.UtcNow)));
        }
        else if (!validate(existing))
            throw new InvalidOperationException("Administrator key ring does not match the database.");
        await tx.CommitAsync(ct);
    }
}
