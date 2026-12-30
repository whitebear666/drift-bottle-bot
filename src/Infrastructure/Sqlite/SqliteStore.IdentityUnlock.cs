using Application.Administration;
using System.Text.RegularExpressions;

namespace Infrastructure.Sqlite;

public sealed partial class SqliteStore
{
    public async Task<IdentityUnlockResult> ConsentToUnlockAsync(long userId, Guid threadId, string username, CancellationToken ct)
    {
        if (userId <= 0 || threadId == Guid.Empty || !Regex.IsMatch(username, @"\A[A-Za-z0-9_]{5,32}\z"))
            throw new InvalidOperationException("请先设置 Telegram 用户名。");
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var now = Dt(_transactionClock?.UtcNow ?? DateTimeOffset.UtcNow);
        var otherText = await ScalarTextInTransaction(db, tx, """
            SELECT CAST(CASE WHEN t.AuthorUserId=$u THEN t.PickerUserId ELSE t.AuthorUserId END AS TEXT)
            FROM Threads t JOIN Bottles b ON b.Id=t.BottleId
            WHERE t.Id=$t AND $u IN (t.AuthorUserId,t.PickerUserId) AND b.IsDeleted=0
              AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
              AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords p WHERE p.BottleId=b.Id AND p.Status<>'Published')
              AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
              AND NOT EXISTS(SELECT 1 FROM MessageReports r WHERE r.ThreadId=t.Id AND r.Status='Pending')
              AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE (x.BlockerUserId=t.AuthorUserId AND x.BlockedUserId=t.PickerUserId)
                OR (x.BlockerUserId=t.PickerUserId AND x.BlockedUserId=t.AuthorUserId))
              AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId IN (t.AuthorUserId,t.PickerUserId) AND n.UntilUtc>$now)
              AND (b.IsNightSea=0 OR (SELECT COUNT(*) FROM NightSeaAdultConsents c
                WHERE c.UserId IN (t.AuthorUserId,t.PickerUserId) AND c.ConfirmedAtUtc<=$now)=2)
              AND (SELECT COUNT(*) FROM Messages m JOIN ConversationMessageOutbox o ON o.MessageId=m.Id
                WHERE m.ThreadId=t.Id AND m.FromUserId=t.AuthorUserId AND m.IsDeleted=0 AND o.Status='Sent')>=2
              AND (SELECT COUNT(*) FROM Messages m JOIN ConversationMessageOutbox o ON o.MessageId=m.Id
                WHERE m.ThreadId=t.Id AND m.FromUserId=t.PickerUserId AND m.IsDeleted=0 AND o.Status='Sent')>=2
            """, ct, ("$u", userId), ("$t", Id(threadId)), ("$now", now));
        if (!long.TryParse(otherText, out var other))
            throw new InvalidOperationException("会话不可用，或双方尚未各发送两条消息。");
        foreach (var (participant, counterpart) in new[] { (userId, other), (other, userId) })
        {
            var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", participant));
            if (!TryReadParticipantState(json, participant, out var state) || state?.BlockedUserIds.Contains(counterpart) == true ||
                state?.BlockedThreadIds.Contains(threadId) == true)
                throw new InvalidOperationException("此会话不可用。");
        }
        await ExecuteInTransactionAsync(db, tx, """
            INSERT INTO IdentityUnlockConsents(ThreadId,UserId,Username,ConsentedAtUtc) VALUES($t,$u,$name,$at)
            ON CONFLICT(ThreadId,UserId) DO UPDATE SET Username=excluded.Username,ConsentedAtUtc=excluded.ConsentedAtUtc
            """, ct, ("$t", Id(threadId)), ("$u", userId), ("$name", username), ("$at", now));
        var name = await ScalarTextInTransaction(db, tx, "SELECT Username FROM IdentityUnlockConsents WHERE ThreadId=$t AND UserId=$u", ct,
            ("$t", Id(threadId)), ("$u", other));
        await tx.CommitAsync(ct);
        return new IdentityUnlockResult(name is not null, name, name is null ? null : other);
    }

    public async Task RevokeUnlockConsentAsync(long userId, Guid threadId, CancellationToken ct)
    {
        if (userId <= 0 || threadId == Guid.Empty) return;
        await Execute("DELETE FROM IdentityUnlockConsents WHERE ThreadId=$t AND UserId=$u", ct,
            ("$t", Id(threadId)), ("$u", userId));
    }

    public Task<bool> HasUnlockConsentAsync(long userId, Guid threadId, string username, CancellationToken ct)
        => Exists("SELECT 1 FROM IdentityUnlockConsents WHERE ThreadId=$t AND UserId=$u AND Username=$name COLLATE NOCASE", ct,
            ("$t", Id(threadId)), ("$u", userId), ("$name", username));

    public async Task RevokeStaleUnlockConsentAsync(long userId, Guid threadId, string username, CancellationToken ct)
    {
        await Execute("DELETE FROM IdentityUnlockConsents WHERE ThreadId=$t AND UserId=$u AND Username=$name COLLATE NOCASE", ct,
            ("$t", Id(threadId)), ("$u", userId), ("$name", username));
    }
}
