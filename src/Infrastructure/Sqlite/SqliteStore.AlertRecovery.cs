using Microsoft.Data.Sqlite;

namespace Infrastructure.Sqlite;

public sealed record FailedRiskAlert(string Kind, long Id, long AdminUserId);

public sealed partial class SqliteStore
{
    public Task CancelFeedbackNotificationAsync(long id, IReadOnlyCollection<long> replacements, CancellationToken ct)
        => TransferAlertAsync("FeedbackNotificationOutbox", "FeedbackId", "FeedbackId", id, replacements, ct);

    public Task CancelConversationAlertAsync(long id, IReadOnlyCollection<long> replacements, CancellationToken ct)
        => TransferAlertAsync("ConversationRiskAlerts", "ReportId,MessageId,Reason,CreatedAtUtc",
            "ReportId,MessageId,Reason,CreatedAtUtc", id, replacements, ct);

    public Task CancelAsync(long id, IReadOnlyCollection<long> replacements, CancellationToken ct)
        => TransferAlertAsync("AdminReportAlertOutbox", "ReporterUserId,BottleId,Reason,DistinctReporterCount,CreatedAtUtc,Source",
            "ReporterUserId,BottleId,Reason,DistinctReporterCount,CreatedAtUtc,Source", id, replacements, ct);

    public Task CancelRiskAlertAsync(long id, IReadOnlyCollection<long> replacements, CancellationToken ct)
        => TransferAlertAsync("BlindRiskAlerts", "ExchangeId,Reason,CreatedAtUtc",
            "ExchangeId,Reason,CreatedAtUtc", id, replacements, ct);

    private async Task TransferAlertAsync(string table, string columns, string select, long id,
        IReadOnlyCollection<long> replacements, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var now = Dt(_transactionClock?.UtcNow ?? DateTimeOffset.UtcNow);
        var sameAlert = table switch
        {
            "FeedbackNotificationOutbox" => "p.FeedbackId=n.FeedbackId",
            "ConversationRiskAlerts" => "p.ReportId=n.ReportId",
            "AdminReportAlertOutbox" => "p.ReporterUserId=n.ReporterUserId AND p.BottleId=n.BottleId AND p.Reason=n.Reason AND p.Source=n.Source",
            "BlindRiskAlerts" => "p.ExchangeId=n.ExchangeId AND p.Reason=n.Reason",
            _ => throw new ArgumentOutOfRangeException(nameof(table))
        };
        var stillPending = table switch
        {
            "FeedbackNotificationOutbox" => "EXISTS(SELECT 1 FROM Feedback f WHERE f.Id=n.FeedbackId AND f.IsResolved=0)",
            "ConversationRiskAlerts" => "EXISTS(SELECT 1 FROM MessageReports r WHERE r.Id=n.ReportId AND r.Status='Pending')",
            "BlindRiskAlerts" => "EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=n.ExchangeId AND r.Reason=n.Reason AND r.Status='Pending')",
            "AdminReportAlertOutbox" => """
                EXISTS(SELECT 1 FROM Bottles b WHERE b.Id=n.BottleId AND
                  ((n.Source='story' AND EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.ReporterUserId=n.ReporterUserId AND r.Status='Pending' AND r.Reason=n.Reason))
                   OR (n.Source='bottle' AND b.IsDeleted=0 AND EXISTS(SELECT 1 FROM ReportEventsV2 r LEFT JOIN ReportReviews v
                     ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId
                     WHERE r.BottleId=b.Id AND r.ReporterUserId=n.ReporterUserId AND r.Reason=n.Reason
                       AND (v.BottleId IS NULL OR r.ReportedAt>v.ReviewedAtUtc)))))
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(table))
        };
        // This table has a full-history unique key. A previously removed admin may
        // return while the same alert is still pending for another recipient.
        if (table == "ConversationRiskAlerts")
        {
            await ExecuteInTransactionAsync(db, tx, $"""
                UPDATE {table} AS p SET Status='Pending',Attempts=0,AvailableAtUtc=$now
                WHERE p.Status='Cancelled' AND p.AdminUserId IN (SELECT value FROM json_each($admins))
                  AND EXISTS(SELECT 1 FROM {table} n WHERE n.Id=$id AND n.Status IN ('Pending','Sending') AND {stillPending}
                    AND n.AdminUserId<>p.AdminUserId AND {sameAlert})
                """, ct, ("$id", id), ("$now", now),
                ("$admins", System.Text.Json.JsonSerializer.Serialize(replacements)));
        }
        await ExecuteInTransactionAsync(db, tx, $"""
            INSERT OR IGNORE INTO {table}({columns},AdminUserId,AvailableAtUtc)
            SELECT {select},CAST(a.value AS INTEGER),$now FROM {table} n, json_each($admins) a
            WHERE n.Id=$id AND n.Status IN ('Pending','Sending') AND {stillPending} AND a.value>0 AND a.value<>n.AdminUserId
              AND NOT EXISTS(SELECT 1 FROM {table} p WHERE {sameAlert} AND p.AdminUserId=a.value AND p.Status<>'Cancelled')
            """, ct, ("$id", id), ("$now", now),
            ("$admins", System.Text.Json.JsonSerializer.Serialize(replacements)));
        await ExecuteInTransactionAsync(db, tx,
            $"UPDATE {table} SET Status='Cancelled' WHERE Id=$id AND Status IN ('Pending','Sending')", ct, ("$id", id));
        await tx.CommitAsync(ct);
    }

    public sealed record FailedFeedbackNotice(long Id, long FeedbackId, long AdminUserId);

    public sealed record FailedConversationDelivery(long Id, Guid MessageId);

    public sealed record FailedActivityNotice(long Id, string NotificationType, DateTimeOffset BucketStartUtc);

    public async Task<IReadOnlyList<FailedActivityNotice>> ListFailedActivityNoticesAsync(int take, int skip, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,NotificationType,BucketStartUtc FROM NotificationOutbox WHERE Status='Failed' ORDER BY Id LIMIT $take OFFSET $skip";
        Add(cmd, ("$take", Math.Clamp(take, 1, 51)), ("$skip", Math.Clamp(skip, 0, 50_000)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<FailedActivityNotice>();
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), reader.GetString(1), ParseDt(reader.GetString(2))));
        return result;
    }

    public async Task<bool> RecoverActivityNoticeAsync(long id, bool dismiss, long actor, string username, string stamp, DateTimeOffset now, CancellationToken ct)
    {
        if (id <= 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        now = _transactionClock?.UtcNow ?? now;
        if (await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM WebAdminAccounts WHERE Username=$name AND SecurityStamp=$stamp AND Enabled=1",
            ct, ("$name", username), ("$stamp", stamp)) != 1) return false;
        var changed = await ExecuteInTransactionAsync(db, tx, """
            UPDATE NotificationOutbox AS n SET Status=$status,Attempts=0,AvailableAtUtc=$now
            WHERE Id=$id AND Status='Failed' AND ($dismiss=1 OR NotificationType='engagement' OR
              (NotificationType='night_open' AND $open=1 AND BucketStartUtc=$cycle AND EXISTS(
                SELECT 1 FROM NightSeaSubscriptions s JOIN NightSeaAdultConsents c ON c.UserId=s.UserId
                WHERE s.UserId=n.RecipientUserId AND s.IsEnabled=1 AND c.ConfirmedAtUtc<=$now
                  AND NOT EXISTS(SELECT 1 FROM Bans b WHERE b.UserId=s.UserId AND b.UntilUtc>$now))))
            """, ct, ("$status", dismiss ? "Cancelled" : "Pending"), ("$now", Dt(now)), ("$id", id),
            ("$dismiss", dismiss ? 1 : 0), ("$open", Application.NightSea.NightSeaPolicy.IsOpen(now) ? 1 : 0),
            ("$cycle", Dt(Application.NightSea.NightSeaPolicy.CycleStartUtc(Application.NightSea.NightSeaPolicy.CycleDate(now)))));
        if (changed != 1) return false;
        await WriteAdminAuditInTransactionAsync(db, tx, actor, dismiss ? "activity.notice.dismiss" : "activity.notice.requeue",
            id.ToString(System.Globalization.CultureInfo.InvariantCulture), "处理活动通知投递失败", now, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<FailedConversationDelivery>> ListFailedConversationDeliveriesAsync(int take, int skip, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,MessageId FROM ConversationMessageOutbox WHERE Status='Failed' ORDER BY Id LIMIT $take OFFSET $skip";
        Add(cmd, ("$take", Math.Clamp(take, 1, 51)), ("$skip", Math.Clamp(skip, 0, 50_000)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<FailedConversationDelivery>();
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1))));
        return result;
    }

    public async Task<bool> RequeueConversationDeliveryAsync(long id, long actor, string username, string stamp, DateTimeOffset now, CancellationToken ct)
    {
        if (id <= 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        now = _transactionClock?.UtcNow ?? now;
        if (await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM WebAdminAccounts WHERE Username=$name AND SecurityStamp=$stamp AND Enabled=1",
            ct, ("$name", username), ("$stamp", stamp)) != 1) return false;
        var changed = await ExecuteInTransactionAsync(db, tx, """
            UPDATE ConversationMessageOutbox AS o SET Status='Pending',Attempts=0,AvailableAtUtc=$now
            WHERE o.Id=$id AND o.Status='Failed' AND EXISTS(
              SELECT 1 FROM Messages m JOIN Threads t ON t.Id=m.ThreadId JOIN Bottles b ON b.Id=t.BottleId
              WHERE m.Id=o.MessageId AND m.IsDeleted=0 AND b.IsDeleted=0
                AND (b.IsNightSea=0 OR (SELECT COUNT(*) FROM NightSeaAdultConsents c
                  WHERE c.UserId IN (m.FromUserId,m.ToUserId) AND c.ConfirmedAtUtc<=$now)=2)
                AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
                AND NOT EXISTS(SELECT 1 FROM MessageReports r WHERE r.ThreadId=t.Id AND r.Status='Pending' AND r.Reason IN ('minor','violence'))
                AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId IN (m.FromUserId,m.ToUserId) AND n.UntilUtc>$now)
                AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE (x.BlockerUserId=m.FromUserId AND x.BlockedUserId=m.ToUserId)
                  OR (x.BlockerUserId=m.ToUserId AND x.BlockedUserId=m.FromUserId))
                AND NOT EXISTS(SELECT 1 FROM UserStates s WHERE s.UserId IN (m.FromUserId,m.ToUserId) AND
                  (NOT user_state_valid(s.Json,s.UserId)
                   OR EXISTS(SELECT 1 FROM json_each(CASE WHEN json_valid(s.Json) THEN s.Json ELSE '{}' END,'$.blockedThreadIds') j WHERE j.value=m.ThreadId)
                   OR EXISTS(SELECT 1 FROM json_each(CASE WHEN json_valid(s.Json) THEN s.Json ELSE '{}' END,'$.blockedUserIds') j WHERE
                     j.value=CASE WHEN s.UserId=m.FromUserId THEN m.ToUserId ELSE m.FromUserId END)))
            )
            """, ct, ("$id", id), ("$now", Dt(now)));
        if (changed != 1) return false;
        await WriteAdminAuditInTransactionAsync(db, tx, actor, "conversation.notice.requeue",
            id.ToString(System.Globalization.CultureInfo.InvariantCulture), "重新排队匿名回复通知", now, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> DismissConversationDeliveryAsync(long id, long actor, string username, string stamp, DateTimeOffset now, CancellationToken ct)
        => await DismissFailedNoticeAsync("conversation", id, actor, username, stamp, now, ct);

    public async Task<bool> DismissFailedNoticeAsync(string kind, long id, long actor, string username, string stamp, DateTimeOffset now, CancellationToken ct)
    {
        var table = kind switch
        {
            "conversation" => "ConversationMessageOutbox", "story" => "StoryCompletionOutbox",
            "feedback" => "FeedbackNotificationOutbox", "pair" => "BlindPairNotices",
            "review" => "BlindReviewNotices", _ => null
        };
        if (table is null) return false;
        if (id <= 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM WebAdminAccounts WHERE Username=$name AND SecurityStamp=$stamp AND Enabled=1",
            ct, ("$name", username), ("$stamp", stamp)) != 1) return false;
        var changed = await ExecuteInTransactionAsync(db, tx,
            $"UPDATE {table} SET Status='Cancelled' WHERE Id=$id AND Status='Failed'", ct, ("$id", id));
        if (changed != 1) return false;
        await WriteAdminAuditInTransactionAsync(db, tx, actor, kind + ".notice.dismiss",
            id.ToString(System.Globalization.CultureInfo.InvariantCulture), "取消失败通知投递", _transactionClock?.UtcNow ?? now, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<FailedFeedbackNotice>> ListFailedFeedbackNoticesAsync(int take, int skip, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,FeedbackId,AdminUserId FROM FeedbackNotificationOutbox WHERE Status='Failed' ORDER BY Id LIMIT $take OFFSET $skip";
        Add(cmd, ("$take", Math.Clamp(take, 1, 51)), ("$skip", Math.Clamp(skip, 0, 50_000)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<FailedFeedbackNotice>();
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        return result;
    }

    public async Task<bool> RequeueFeedbackNoticeAsync(long id, IReadOnlyCollection<long> configuredAdmins,
        long actor, string username, string stamp, DateTimeOffset now, CancellationToken ct)
    {
        if (id <= 0 || configuredAdmins.Count == 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        now = _transactionClock?.UtcNow ?? now;
        if (await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM WebAdminAccounts WHERE Username=$name AND SecurityStamp=$stamp AND Enabled=1",
            ct, ("$name", username), ("$stamp", stamp)) != 1) return false;
        var changed = await ExecuteInTransactionAsync(db, tx, """
            UPDATE FeedbackNotificationOutbox AS o SET Status='Pending',Attempts=0,AvailableAtUtc=$now
            WHERE Id=$id AND Status='Failed' AND AdminUserId IN (SELECT value FROM json_each($admins))
              AND EXISTS(SELECT 1 FROM Feedback f WHERE f.Id=o.FeedbackId AND f.IsResolved=0)
            """, ct, ("$id", id), ("$now", Dt(now)), ("$admins", System.Text.Json.JsonSerializer.Serialize(configuredAdmins)));
        if (changed != 1) return false;
        await WriteAdminAuditInTransactionAsync(db, tx, actor, "feedback.notice.requeue",
            id.ToString(System.Globalization.CultureInfo.InvariantCulture), "重新排队反馈通知", now, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public sealed record FailedStoryNotice(long Id, Guid StoryId, long RecipientUserId);

    public async Task<IReadOnlyList<FailedStoryNotice>> ListFailedStoryNoticesAsync(int take, int skip, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,StoryId,RecipientUserId FROM StoryCompletionOutbox WHERE Status='Failed' ORDER BY Id LIMIT $take OFFSET $skip";
        Add(cmd, ("$take", Math.Clamp(take, 1, 51)), ("$skip", Math.Clamp(skip, 0, 50_000)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<FailedStoryNotice>();
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetInt64(2)));
        return result;
    }

    public async Task<bool> RequeueStoryNoticeAsync(long id, long actor, string username, string stamp, DateTimeOffset now, CancellationToken ct)
    {
        if (id <= 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        now = _transactionClock?.UtcNow ?? now;
        if (await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM WebAdminAccounts WHERE Username=$name AND SecurityStamp=$stamp AND Enabled=1",
            ct, ("$name", username), ("$stamp", stamp)) != 1) return false;
        var changed = await ExecuteInTransactionAsync(db, tx, $"""
            UPDATE StoryCompletionOutbox AS o SET Status='Pending',Attempts=0,AvailableAtUtc=$now
            WHERE Id=$id AND Status='Failed'
              AND EXISTS(SELECT 1 FROM Bottles b JOIN StoryBottles s ON s.BottleId=b.Id
                WHERE b.Id=o.StoryId AND b.IsDeleted=0 AND s.IsClosed=1
                  AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                  AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending'))
              AND EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=o.StoryId AND p.AuthorUserId=o.RecipientUserId)
              AND {StoryNotificationRecipientEligible}
            """, ct, ("$id", id), ("$now", Dt(now)));
        if (changed != 1) return false;
        await WriteAdminAuditInTransactionAsync(db, tx, actor, "story.notice.requeue", id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "重新排队接龙完结通知", now, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public sealed record FailedBlindNotice(string Kind, long Id, Guid ExchangeId, long RecipientUserId);

    public async Task<IReadOnlyList<FailedBlindNotice>> ListFailedBlindNoticesAsync(int take, int skip, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Kind,Id,ExchangeId,RecipientUserId FROM (
              SELECT 'pair' Kind,Id,ExchangeId,RecipientUserId FROM BlindPairNotices WHERE Status='Failed'
              UNION ALL SELECT 'review',Id,ExchangeId,RecipientUserId FROM BlindReviewNotices WHERE Status='Failed'
              UNION ALL SELECT 'portal',o.Id,o.ExchangeId,o.RecipientUserId FROM BlindExchangeOutbox o
                JOIN BlindExchanges e ON e.Id=o.ExchangeId WHERE o.Status='PortalFailed' AND e.Status='Revealed'
            ) ORDER BY Kind,Id LIMIT $take OFFSET $skip
            """;
        Add(cmd, ("$take", Math.Clamp(take, 1, 51)), ("$skip", Math.Clamp(skip, 0, 50_000)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<FailedBlindNotice>();
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetString(0), reader.GetInt64(1), Guid.Parse(reader.GetString(2)), reader.GetInt64(3)));
        return result;
    }

    public async Task<bool> RequeueBlindNoticeAsync(string kind, long id, long actor, string username,
        string stamp, DateTimeOffset now, CancellationToken ct)
    {
        var table = kind switch { "pair" => "BlindPairNotices", "review" => "BlindReviewNotices", "portal" => "BlindExchangeOutbox", _ => null };
        if (table is null || id <= 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) now = _transactionClock.UtcNow;
        if (await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM WebAdminAccounts WHERE Username=$name AND SecurityStamp=$stamp AND Enabled=1",
            ct, ("$name", username), ("$stamp", stamp)) != 1) return false;
        var eligible = kind == "portal" ? "e.Status='Revealed' AND e.UserAReveal=1 AND e.UserBReveal=1 AND e.ExpiresAtUtc>$now AND " + BlindApprovedPair.Replace("$at", "$now", StringComparison.Ordinal)
            : kind == "pair"
            ? "e.Status IN ('WaitingPhotos','Review','Ready','Revealing') AND e.ExpiresAtUtc>$now"
            : "((n.Ready=1 AND e.Status IN ('Ready','Revealing') AND e.ExpiresAtUtc>$now) OR (n.Ready=0 AND e.Status='Rejected'))";
        var changed = await ExecuteInTransactionAsync(db, tx, $"""
            UPDATE {table} AS n SET Status='{(kind == "portal" ? "PortalPending" : "Pending")}',AvailableAtUtc=$now,Attempts=0
            WHERE n.Id=$id AND n.Status='{(kind == "portal" ? "PortalFailed" : "Failed")}'
              AND NOT EXISTS(SELECT 1 FROM Bans b WHERE b.UserId=n.RecipientUserId AND b.UntilUtc>$now)
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers a JOIN BlindExchangeMembers b
                ON a.ExchangeId=b.ExchangeId AND a.UserId<>b.UserId
                WHERE a.ExchangeId=n.ExchangeId AND
                  (EXISTS(SELECT 1 FROM Blocks x WHERE x.BlockerUserId=a.UserId AND x.BlockedUserId=b.UserId)
                   OR EXISTS(SELECT 1 FROM Bans x WHERE x.UserId=a.UserId AND x.UntilUtc>$now)))
              AND EXISTS(SELECT 1 FROM BlindExchanges e WHERE e.Id=n.ExchangeId AND {eligible} AND {BlindNoLegacyBlocks})
            """, ct, ("$id", id), ("$now", Dt(now)));
        if (changed != 1) return false;
        await WriteAdminAuditInTransactionAsync(db, tx, actor, "blind.notice.requeue", kind + ":" + id,
            "重新排队盲盒通知（不含照片）", now, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<FailedRiskAlert>> ListFailedRiskAlertsAsync(int take, int skip, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Kind,Id,AdminUserId FROM (
              SELECT 'bottle' Kind,Id,AdminUserId FROM AdminReportAlertOutbox WHERE Status='Failed'
              UNION ALL SELECT 'conversation',Id,AdminUserId FROM ConversationRiskAlerts WHERE Status='Failed'
              UNION ALL SELECT 'blind',Id,AdminUserId FROM BlindRiskAlerts WHERE Status='Failed'
            ) ORDER BY Kind,Id LIMIT $take OFFSET $skip
            """;
        Add(cmd, ("$take", take), ("$skip", skip));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<FailedRiskAlert>();
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        return result;
    }

    public async Task<bool> RequeueRiskAlertAsync(string kind, long id, IReadOnlyCollection<long> configuredAdmins,
        long actor, string username, string stamp, DateTimeOffset now, CancellationToken ct)
    {
        var table = kind switch
        {
            "bottle" => "AdminReportAlertOutbox",
            "conversation" => "ConversationRiskAlerts",
            "blind" => "BlindRiskAlerts",
            _ => null
        };
        if (table is null || configuredAdmins.Count == 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM WebAdminAccounts WHERE Username=$name AND SecurityStamp=$stamp AND Enabled=1",
            ct, ("$name", username), ("$stamp", stamp)) != 1) return false;
        // Ignore a conflict with an already active notification for the same target.
        var changed = await ExecuteInTransactionAsync(db, tx, $"""
            UPDATE OR IGNORE {table} SET Status='Pending',AvailableAtUtc=$now,Attempts=0
            WHERE Id=$id AND Status='Failed' AND AdminUserId IN (SELECT value FROM json_each($admins))
              {(kind == "blind" ? "AND EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=BlindRiskAlerts.ExchangeId AND r.Reason=BlindRiskAlerts.Reason AND r.Status='Pending')" : "")}
              {(kind == "conversation" ? "AND EXISTS(SELECT 1 FROM MessageReports r WHERE r.Id=ConversationRiskAlerts.ReportId AND r.Status='Pending')" : "")}
              {(kind == "bottle" ? """
                AND ((Source='bottle' AND EXISTS(
                  SELECT 1 FROM ReportEventsV2 r JOIN Bottles b ON b.Id=r.BottleId
                  LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId
                  WHERE r.BottleId=AdminReportAlertOutbox.BottleId AND b.IsDeleted=0
                    AND r.ReporterUserId=AdminReportAlertOutbox.ReporterUserId
                    AND r.Reason=AdminReportAlertOutbox.Reason
                    AND (v.BottleId IS NULL OR r.ReportedAt>v.ReviewedAtUtc)))
                  OR (Source='story' AND EXISTS(SELECT 1 FROM StorySegmentReports r
                    WHERE r.BottleId=AdminReportAlertOutbox.BottleId
                      AND r.ReporterUserId=AdminReportAlertOutbox.ReporterUserId
                      AND r.Reason=AdminReportAlertOutbox.Reason AND r.Status='Pending')))
                """ : "")}
            """, ct, ("$id", id), ("$now", Dt(now)), ("$admins", System.Text.Json.JsonSerializer.Serialize(configuredAdmins)));
        if (changed != 1) return false;
        await WriteAdminAuditInTransactionAsync(db, tx, actor, "risk.alert.requeue", kind + ":" + id,
            "重新排队严重举报通知", now, ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
