using System.Text.Json;
using Application.Common;
using Application.Administration;
using Application.Bottles.Contracts;
using Application.Conversations.Contracts;
using Application.Risk.Contracts;
using Application.Users;
using Application.Users.Contracts;
using Domain.Bottles;
using Domain.Conversations;
using Microsoft.Data.Sqlite;

namespace Infrastructure.Sqlite;

public sealed class SqliteStore : IBottleRepository, IPickupRepository, IAtomicPickupRepository, IAtomicPublishRepository, IPhotoBottleRepository, IUserStateRepository, IUserRateLimitRepository, IDatabaseHealthRepository, IAdminRepository, IProductAnalyticsRepository, IBottleActivityRepository,
    IReportRepository, IUserBlockRepository, IBanRepository,
    IConversationThreadRepository, IConversationMessageRepository
{
    private readonly string _connectionString;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public SqliteStore(string connectionString) => _connectionString = connectionString;

    public async Task<bool> IsDatabaseReadyAsync(CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Bottles'";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    private SqliteConnection Open() => new(_connectionString);

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var db = Open();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS Bottles(Id TEXT PRIMARY KEY, BottleNo TEXT NOT NULL UNIQUE COLLATE NOCASE, AuthorUserId INTEGER NOT NULL, Content TEXT NOT NULL, CreatedAt TEXT NOT NULL, IsDeleted INTEGER NOT NULL, DeletedAt TEXT);
            CREATE INDEX IF NOT EXISTS IX_Bottles_Author_Created ON Bottles(AuthorUserId, CreatedAt DESC);
            CREATE INDEX IF NOT EXISTS IX_Bottles_PickupEligible ON Bottles(IsDeleted, CreatedAt);
            CREATE TABLE IF NOT EXISTS Pickups(PickerUserId INTEGER NOT NULL, BottleId TEXT NOT NULL, PickedAt TEXT NOT NULL, PRIMARY KEY(PickerUserId, BottleId));
            CREATE INDEX IF NOT EXISTS IX_Pickups_Bottle ON Pickups(BottleId);
            CREATE TABLE IF NOT EXISTS Likes(UserId INTEGER NOT NULL, BottleId TEXT NOT NULL, PRIMARY KEY(UserId, BottleId));
            CREATE TABLE IF NOT EXISTS UserStates(UserId INTEGER PRIMARY KEY, Json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Reports(ReporterUserId INTEGER NOT NULL, TargetAuthorUserId INTEGER NOT NULL, BottleId TEXT NOT NULL, ReportedAt TEXT NOT NULL, PRIMARY KEY(ReporterUserId, TargetAuthorUserId));
            CREATE TABLE IF NOT EXISTS ReportEvents(ReporterUserId INTEGER NOT NULL, TargetAuthorUserId INTEGER NOT NULL, BottleId TEXT NOT NULL, ReportedAt TEXT NOT NULL, PRIMARY KEY(ReporterUserId,BottleId));
            CREATE TABLE IF NOT EXISTS ReportEventsV2(ReporterUserId INTEGER NOT NULL, TargetAuthorUserId INTEGER NOT NULL, BottleId TEXT NOT NULL, ReportedAt TEXT NOT NULL, PRIMARY KEY(ReporterUserId,BottleId,ReportedAt));
            INSERT OR IGNORE INTO ReportEventsV2 SELECT ReporterUserId,TargetAuthorUserId,BottleId,ReportedAt FROM Reports;
            INSERT OR IGNORE INTO ReportEventsV2 SELECT ReporterUserId,TargetAuthorUserId,BottleId,ReportedAt FROM ReportEvents;
            CREATE INDEX IF NOT EXISTS IX_ReportEventsV2_Bottle ON ReportEventsV2(BottleId,TargetAuthorUserId,ReportedAt);
            CREATE TABLE IF NOT EXISTS BottleModerationHolds(BottleId TEXT PRIMARY KEY, CreatedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS PhotoBottleRecords(BottleId TEXT PRIMARY KEY, ImageFileId TEXT NOT NULL, Sha256 TEXT NOT NULL, FingerprintsJson TEXT NOT NULL, Status TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_PhotoBottleRecords_Sha256 ON PhotoBottleRecords(Sha256);
            CREATE INDEX IF NOT EXISTS IX_PhotoBottleRecords_Status ON PhotoBottleRecords(Status, CreatedAtUtc);
            CREATE TABLE IF NOT EXISTS PhotoFingerprintBands(BottleId TEXT NOT NULL, BandIndex INTEGER NOT NULL, BandValue INTEGER NOT NULL, PRIMARY KEY(BottleId,BandIndex,BandValue));
            CREATE INDEX IF NOT EXISTS IX_PhotoFingerprintBands_Value ON PhotoFingerprintBands(BandIndex,BandValue,BottleId);
            CREATE TABLE IF NOT EXISTS Blocks(BlockerUserId INTEGER NOT NULL, BlockedUserId INTEGER NOT NULL, BlockedAt TEXT NOT NULL, PRIMARY KEY(BlockerUserId, BlockedUserId));
            CREATE TABLE IF NOT EXISTS Bans(UserId INTEGER PRIMARY KEY, UntilUtc TEXT NOT NULL, Reason TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS AdminAudit(Id INTEGER PRIMARY KEY AUTOINCREMENT, AdminUserId INTEGER NOT NULL, Action TEXT NOT NULL, Target TEXT NOT NULL, Details TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS ReportReviews(BottleId TEXT NOT NULL, AuthorUserId INTEGER NOT NULL, ReviewedBy INTEGER NOT NULL, ReviewedAtUtc TEXT NOT NULL, PRIMARY KEY(BottleId, AuthorUserId));
            CREATE TABLE IF NOT EXISTS Feedback(Id INTEGER PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL, Category TEXT NOT NULL, Content TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, IsResolved INTEGER NOT NULL DEFAULT 0, ResolvedBy INTEGER, ResolvedAtUtc TEXT);
            CREATE TABLE IF NOT EXISTS FeedbackRateLimits(UserId INTEGER PRIMARY KEY, LastSubmittedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS UserRateLimits(UserId INTEGER NOT NULL, Action TEXT NOT NULL, WindowStartedAtUtc TEXT NOT NULL, EventCount INTEGER NOT NULL, PRIMARY KEY(UserId,Action));
            CREATE TABLE IF NOT EXISTS UserRegistrations(UserId INTEGER PRIMARY KEY, RegisteredAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS ProductEvents(Id INTEGER PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL, EventName TEXT NOT NULL, BottleId TEXT, OccurredAtUtc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_ProductEvents_Name_Time ON ProductEvents(EventName,OccurredAtUtc);
            CREATE INDEX IF NOT EXISTS IX_ProductEvents_User_Bottle ON ProductEvents(UserId,BottleId,EventName,OccurredAtUtc);
            CREATE TABLE IF NOT EXISTS Threads(Id TEXT PRIMARY KEY, BottleId TEXT NOT NULL, AuthorUserId INTEGER NOT NULL, PickerUserId INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, LastMessageAtUtc TEXT NOT NULL, UNIQUE(BottleId, PickerUserId));
            CREATE TABLE IF NOT EXISTS Messages(Id TEXT PRIMARY KEY, ThreadId TEXT NOT NULL, FromUserId INTEGER NOT NULL, ToUserId INTEGER NOT NULL, Content TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_Messages_Thread ON Messages(ThreadId, CreatedAtUtc);
            """;
        await cmd.ExecuteNonQueryAsync(ct);
        await BackfillPhotoFingerprintBandsAsync(db, ct);
        await ApplyMigrationsAsync(db, ct);
    }

    private async Task ApplyMigrationsAsync(SqliteConnection db, CancellationToken ct)
    {
        await using (var createHistory = db.CreateCommand())
        {
            createHistory.CommandText = "CREATE TABLE IF NOT EXISTS SchemaMigrations(MigrationId TEXT PRIMARY KEY, AppliedAtUtc TEXT NOT NULL)";
            await createHistory.ExecuteNonQueryAsync(ct);
        }
        await Execute("INSERT OR IGNORE INTO SchemaMigrations(MigrationId,AppliedAtUtc) VALUES('0000_legacy_schema_baseline',$at)", ct,
            ("$at", Dt(DateTimeOffset.UtcNow)));

        var migrations = new (string Id, string Sql)[]
        {
            ("20261222_bottle_activity_and_notification_outbox", """
                CREATE TABLE BottleActorAliases(BottleId TEXT NOT NULL, ActorUserId INTEGER NOT NULL, Alias TEXT NOT NULL, PRIMARY KEY(BottleId,ActorUserId), UNIQUE(BottleId,Alias));
                CREATE TABLE BottleEvents(Id INTEGER PRIMARY KEY AUTOINCREMENT, BottleId TEXT NOT NULL, AuthorUserId INTEGER NOT NULL, ActorUserId INTEGER NOT NULL, EventType TEXT NOT NULL, ActorAlias TEXT NOT NULL, OccurredAtUtc TEXT NOT NULL);
                CREATE INDEX IX_BottleEvents_Author_Time ON BottleEvents(AuthorUserId,OccurredAtUtc DESC);
                CREATE INDEX IX_BottleEvents_Bottle_Time ON BottleEvents(BottleId,OccurredAtUtc);
                CREATE UNIQUE INDEX IX_BottleEvents_OneActionPerActor ON BottleEvents(BottleId,ActorUserId,EventType) WHERE EventType IN ('publish','pickup','like');
                CREATE TABLE NotificationOutbox(Id INTEGER PRIMARY KEY AUTOINCREMENT, RecipientUserId INTEGER NOT NULL, NotificationType TEXT NOT NULL, BucketStartUtc TEXT NOT NULL, AvailableAtUtc TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', Attempts INTEGER NOT NULL DEFAULT 0, SentAtUtc TEXT, UNIQUE(RecipientUserId,NotificationType,BucketStartUtc));
                CREATE INDEX IX_NotificationOutbox_Due ON NotificationOutbox(Status,AvailableAtUtc,Id);
                """)
        };

        foreach (var migration in migrations)
        {
            await using var tx = db.BeginTransaction(deferred: false);
            await using (var check = db.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT 1 FROM SchemaMigrations WHERE MigrationId=$id";
                check.Parameters.AddWithValue("$id", migration.Id);
                if (await check.ExecuteScalarAsync(ct) is not null) { await tx.CommitAsync(ct); continue; }
            }
            await using (var apply = db.CreateCommand())
            {
                apply.Transaction = tx;
                apply.CommandText = migration.Sql;
                await apply.ExecuteNonQueryAsync(ct);
            }
            await using (var record = db.CreateCommand())
            {
                record.Transaction = tx;
                record.CommandText = "INSERT INTO SchemaMigrations(MigrationId,AppliedAtUtc) VALUES($id,$at)";
                Add(record, ("$id", migration.Id), ("$at", Dt(DateTimeOffset.UtcNow)));
                await record.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }

        await Execute("UPDATE NotificationOutbox SET Status='Pending' WHERE Status='Sending' AND AvailableAtUtc <= $now", ct, ("$now", Dt(DateTimeOffset.UtcNow)));
    }

    public async Task RecordBottleEventAsync(long actorUserId, Guid bottleId, string eventType, DateTimeOffset occurredAtUtc, CancellationToken ct)
    {
        if (actorUserId <= 0 || eventType is not ("publish" or "pickup" or "like" or "reply")) throw new ArgumentException("Invalid bottle event.");
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        long authorUserId;
        await using (var bottle = db.CreateCommand())
        {
            bottle.Transaction = tx;
            bottle.CommandText = "SELECT AuthorUserId FROM Bottles WHERE Id=$id AND IsDeleted=0";
            bottle.Parameters.AddWithValue("$id", Id(bottleId));
            var author = await bottle.ExecuteScalarAsync(ct);
            if (author is null) throw new InvalidOperationException("Bottle not found for activity event.");
            authorUserId = Convert.ToInt64(author);
        }
        var alias = actorUserId == authorUserId ? "你" : await GetOrCreateActorAliasAsync(db, tx, bottleId, actorUserId, ct);
        await using (var evt = db.CreateCommand())
        {
            evt.Transaction = tx;
            evt.CommandText = "INSERT OR IGNORE INTO BottleEvents(BottleId,AuthorUserId,ActorUserId,EventType,ActorAlias,OccurredAtUtc) VALUES($b,$a,$u,$e,$alias,$at)";
            Add(evt, ("$b", Id(bottleId)), ("$a", authorUserId), ("$u", actorUserId), ("$e", eventType), ("$alias", alias), ("$at", Dt(occurredAtUtc)));
            await evt.ExecuteNonQueryAsync(ct);
            if (eventType is "publish" or "pickup" or "like")
            {
                await using var inserted = db.CreateCommand();
                inserted.Transaction = tx;
                inserted.CommandText = "SELECT changes()";
                if (Convert.ToInt32(await inserted.ExecuteScalarAsync(ct)) == 0) { await tx.CommitAsync(ct); return; }
            }
        }
        await using (var productEvent = db.CreateCommand())
        {
            productEvent.Transaction = tx;
            productEvent.CommandText = "INSERT INTO ProductEvents(UserId,EventName,BottleId,OccurredAtUtc) VALUES($u,$e,$b,$at)";
            Add(productEvent, ("$u", actorUserId), ("$e", eventType), ("$b", Id(bottleId)), ("$at", Dt(occurredAtUtc)));
            await productEvent.ExecuteNonQueryAsync(ct);
        }
        if (eventType is "pickup" or "like")
        {
            const long bucketSeconds = 30 * 60;
            var bucket = DateTimeOffset.FromUnixTimeSeconds(occurredAtUtc.ToUnixTimeSeconds() / bucketSeconds * bucketSeconds);
            await using var notification = db.CreateCommand();
            notification.Transaction = tx;
            notification.CommandText = "INSERT OR IGNORE INTO NotificationOutbox(RecipientUserId,NotificationType,BucketStartUtc,AvailableAtUtc) VALUES($u,'engagement',$b,$due)";
            Add(notification, ("$u", authorUserId), ("$b", Dt(bucket)), ("$due", Dt(bucket.AddMinutes(30))));
            await notification.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task<string> GetOrCreateActorAliasAsync(SqliteConnection db, SqliteTransaction tx, Guid bottleId, long actorUserId, CancellationToken ct)
    {
        await using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT Alias FROM BottleActorAliases WHERE BottleId=$b AND ActorUserId=$u";
            Add(read, ("$b", Id(bottleId)), ("$u", actorUserId));
            if (await read.ExecuteScalarAsync(ct) is string existing) return existing;
        }
        string alias;
        do
        {
            var name = new[] { "雾岛", "月湾", "晚风", "星野", "远帆", "松间", "青屿", "听潮", "北辰", "白露" }[System.Security.Cryptography.RandomNumberGenerator.GetInt32(10)];
            alias = $"{name}-{System.Security.Cryptography.RandomNumberGenerator.GetInt32(10000):D4}";
            await using var check = db.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT 1 FROM BottleActorAliases WHERE BottleId=$b AND Alias=$alias";
            Add(check, ("$b", Id(bottleId)), ("$alias", alias));
            if (await check.ExecuteScalarAsync(ct) is not null) alias = "";
        } while (string.IsNullOrEmpty(alias));
        await using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT INTO BottleActorAliases(BottleId,ActorUserId,Alias) VALUES($b,$u,$alias)";
        Add(insert, ("$b", Id(bottleId)), ("$u", actorUserId), ("$alias", alias));
        await insert.ExecuteNonQueryAsync(ct);
        return alias;
    }

    public async Task<IReadOnlyList<BottleTimelineEvent>> ListAuthorTimelineAsync(long authorUserId, int skip, int take, CancellationToken ct)
    {
        var items = new List<BottleTimelineEvent>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT e.BottleId,b.BottleNo,e.EventType,e.ActorAlias,e.OccurredAtUtc FROM BottleEvents e JOIN Bottles b ON b.Id=e.BottleId WHERE e.AuthorUserId=$a ORDER BY e.OccurredAtUtc DESC,e.Id DESC LIMIT $take OFFSET $skip";
        Add(cmd, ("$a", authorUserId), ("$take", Math.Clamp(take, 1, 50)), ("$skip", Math.Max(0, skip)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new BottleTimelineEvent(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3), ParseDt(reader.GetString(4))));
        return items;
    }

    public async Task<IReadOnlyList<EngagementNotification>> GetDueNotificationsAsync(DateTimeOffset nowUtc, int take, CancellationToken ct)
    {
        var items = new List<EngagementNotification>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,RecipientUserId,BucketStartUtc FROM NotificationOutbox WHERE Status='Pending' AND AvailableAtUtc <= $now ORDER BY AvailableAtUtc,Id LIMIT $take";
        Add(cmd, ("$now", Dt(nowUtc)), ("$take", Math.Clamp(take, 1, 100)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new EngagementNotification(reader.GetInt64(0), reader.GetInt64(1), ParseDt(reader.GetString(2))));
        return items;
    }

    public async Task<bool> TryClaimNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct)
        => await Execute("UPDATE NotificationOutbox SET Status='Sending',Attempts=Attempts+1,AvailableAtUtc=$lease WHERE Id=$id AND Status='Pending' AND AvailableAtUtc <= $now", ct,
            ("$id", notificationId), ("$now", Dt(nowUtc)), ("$lease", Dt(nowUtc.AddMinutes(10)))) > 0;

    public async Task<EngagementSummary> GetEngagementSummaryAsync(long authorUserId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
        => new(
            await ScalarInt("SELECT COUNT(*) FROM BottleEvents WHERE AuthorUserId=$a AND EventType='pickup' AND OccurredAtUtc >= $from AND OccurredAtUtc < $to", ct, ("$a", authorUserId), ("$from", Dt(fromUtc)), ("$to", Dt(toUtc))),
            await ScalarInt("SELECT COUNT(*) FROM BottleEvents WHERE AuthorUserId=$a AND EventType='like' AND OccurredAtUtc >= $from AND OccurredAtUtc < $to", ct, ("$a", authorUserId), ("$from", Dt(fromUtc)), ("$to", Dt(toUtc))));

    public async Task CompleteNotificationAsync(long notificationId, DateTimeOffset sentAtUtc, CancellationToken ct)
        => await Execute("UPDATE NotificationOutbox SET Status='Sent',SentAtUtc=$at WHERE Id=$id AND Status='Sending'", ct, ("$at", Dt(sentAtUtc)), ("$id", notificationId));

    public async Task RetryNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var attempts = await ScalarInt("SELECT Attempts FROM NotificationOutbox WHERE Id=$id AND Status='Sending'", ct, ("$id", notificationId));
        var status = attempts >= 8 ? "Failed" : "Pending";
        var delaySeconds = Math.Min(3600, 30 * Math.Pow(2, Math.Max(0, attempts - 1)));
        await Execute("UPDATE NotificationOutbox SET Status=$status,AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct,
            ("$status", status), ("$next", Dt(nowUtc.AddSeconds(delaySeconds))), ("$id", notificationId));
    }

    public async Task<bool> RegisterUserAsync(long userId, DateTimeOffset registeredAtUtc, int starterPickupQuota, CancellationToken ct)
    {
        if (userId <= 0 || starterPickupQuota < 0) throw new ArgumentOutOfRangeException(nameof(userId));
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        await using (var exists = db.CreateCommand())
        {
            exists.Transaction = (SqliteTransaction)tx;
            exists.CommandText = "SELECT 1 FROM UserRegistrations WHERE UserId=$u";
            exists.Parameters.AddWithValue("$u", userId);
            if (await exists.ExecuteScalarAsync(ct) is not null) return false;
        }

        var existingState = false;
        await using (var exists = db.CreateCommand())
        {
            exists.Transaction = (SqliteTransaction)tx;
            exists.CommandText = "SELECT 1 FROM UserStates WHERE UserId=$u";
            exists.Parameters.AddWithValue("$u", userId);
            existingState = await exists.ExecuteScalarAsync(ct) is not null;
        }
        if (existingState) return false;
        await using (var registration = db.CreateCommand())
        {
            registration.Transaction = (SqliteTransaction)tx;
            registration.CommandText = "INSERT INTO UserRegistrations(UserId,RegisteredAtUtc) VALUES($u,$at)";
            Add(registration, ("$u", userId), ("$at", Dt(registeredAtUtc)));
            await registration.ExecuteNonQueryAsync(ct);
        }
        var state = new UserState { UserId = userId, PickupQuota = starterPickupQuota };
        await using (var insert = db.CreateCommand())
        {
            insert.Transaction = (SqliteTransaction)tx;
            insert.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($u,$j)";
            Add(insert, ("$u", userId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
            await insert.ExecuteNonQueryAsync(ct);
        }
        await using (var evt = db.CreateCommand())
        {
            evt.Transaction = (SqliteTransaction)tx;
            evt.CommandText = "INSERT INTO ProductEvents(UserId,EventName,OccurredAtUtc) VALUES($u,'registration',$at)";
            Add(evt, ("$u", userId), ("$at", Dt(registeredAtUtc)));
            await evt.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task RecordEventAsync(long userId, string eventName, Guid? bottleId, DateTimeOffset occurredAtUtc, CancellationToken ct)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(eventName) || eventName.Length > 40)
            throw new ArgumentException("Invalid product event.");
        await Execute("INSERT INTO ProductEvents(UserId,EventName,BottleId,OccurredAtUtc) VALUES($u,$e,$b,$at)", ct,
            ("$u", userId), ("$e", eventName), ("$b", bottleId is null ? DBNull.Value : Id(bottleId.Value)), ("$at", Dt(occurredAtUtc)));
    }

    public async Task<ProductAnalytics> GetProductAnalyticsAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        var today = nowUtc.UtcDateTime.Date;
        var dayStart = new DateTimeOffset(today, TimeSpan.Zero);
        var weekStart = dayStart.AddDays(-7);
        var dailyActive = await ScalarInt("SELECT COUNT(DISTINCT UserId) FROM ProductEvents WHERE OccurredAtUtc >= $from AND OccurredAtUtc < $to", ct,
            ("$from", Dt(dayStart)), ("$to", Dt(dayStart.AddDays(1))));
        var registered = await ScalarInt("SELECT COUNT(*) FROM UserRegistrations", ct);
        var d1Cohort = await ScalarInt("SELECT COUNT(*) FROM UserRegistrations WHERE date(RegisteredAtUtc,'+2 day') <= date($today) AND date(RegisteredAtUtc) >= date($today,'-31 day')", ct, ("$today", Dt(dayStart)));
        var d1Retained = await ScalarInt("SELECT COUNT(*) FROM UserRegistrations r WHERE date(r.RegisteredAtUtc,'+2 day') <= date($today) AND date(r.RegisteredAtUtc) >= date($today,'-31 day') AND EXISTS(SELECT 1 FROM ProductEvents e WHERE e.UserId=r.UserId AND date(e.OccurredAtUtc)=date(r.RegisteredAtUtc,'+1 day') AND e.EventName<>'registration')", ct, ("$today", Dt(dayStart)));
        var d7Cohort = await ScalarInt("SELECT COUNT(*) FROM UserRegistrations WHERE date(RegisteredAtUtc,'+8 day') <= date($today) AND date(RegisteredAtUtc) >= date($today,'-37 day')", ct, ("$today", Dt(dayStart)));
        var d7Retained = await ScalarInt("SELECT COUNT(*) FROM UserRegistrations r WHERE date(r.RegisteredAtUtc,'+8 day') <= date($today) AND date(r.RegisteredAtUtc) >= date($today,'-37 day') AND EXISTS(SELECT 1 FROM ProductEvents e WHERE e.UserId=r.UserId AND date(e.OccurredAtUtc)=date(r.RegisteredAtUtc,'+7 day') AND e.EventName<>'registration')", ct, ("$today", Dt(dayStart)));
        var activeSevenDays = await ScalarInt("SELECT COUNT(DISTINCT UserId) FROM ProductEvents WHERE OccurredAtUtc >= $from", ct, ("$from", Dt(weekStart)));
        var pickups = await ScalarInt("SELECT COUNT(*) FROM ProductEvents WHERE EventName='pickup' AND OccurredAtUtc >= $from", ct, ("$from", Dt(weekStart)));
        var publishes = await ScalarInt("SELECT COUNT(*) FROM ProductEvents WHERE EventName='publish' AND OccurredAtUtc >= $from", ct, ("$from", Dt(weekStart)));
        var replyCohortStart = dayStart.AddDays(-37);
        var replyCohortEnd = dayStart.AddDays(-7);
        var maturePickups = await ScalarInt("SELECT COUNT(*) FROM ProductEvents WHERE EventName='pickup' AND BottleId IS NOT NULL AND OccurredAtUtc >= $from AND OccurredAtUtc < $to", ct,
            ("$from", Dt(replyCohortStart)), ("$to", Dt(replyCohortEnd)));
        var pickupConversions = await ScalarInt("SELECT COUNT(DISTINCT p.UserId || ':' || p.BottleId) FROM ProductEvents p WHERE p.EventName='pickup' AND p.BottleId IS NOT NULL AND p.OccurredAtUtc >= $from AND p.OccurredAtUtc < $to AND EXISTS(SELECT 1 FROM ProductEvents r WHERE r.EventName='reply' AND r.UserId=p.UserId AND r.BottleId=p.BottleId AND julianday(r.OccurredAtUtc)>=julianday(p.OccurredAtUtc) AND julianday(r.OccurredAtUtc)<=julianday(p.OccurredAtUtc)+7)", ct,
            ("$from", Dt(replyCohortStart)), ("$to", Dt(replyCohortEnd)));
        var publishedBottles = await ScalarInt("SELECT COUNT(*) FROM Bottles b LEFT JOIN PhotoBottleRecords p ON p.BottleId=b.Id WHERE b.IsDeleted=0 AND b.CreatedAt >= $from AND (p.BottleId IS NULL OR p.Status='Published')", ct, ("$from", Dt(weekStart)));
        var reportedBottles = await ScalarInt("SELECT COUNT(DISTINCT r.BottleId) FROM ReportEventsV2 r JOIN Bottles b ON b.Id=r.BottleId LEFT JOIN PhotoBottleRecords p ON p.BottleId=b.Id WHERE b.IsDeleted=0 AND b.CreatedAt >= $from AND (p.BottleId IS NULL OR p.Status='Published')", ct, ("$from", Dt(weekStart)));
        var notificationWindowStart = dayStart.AddDays(-30);
        var notifiedAuthors = await ScalarInt("SELECT COUNT(DISTINCT RecipientUserId) FROM NotificationOutbox WHERE NotificationType='engagement' AND Status='Sent' AND SentAtUtc >= $from", ct, ("$from", Dt(notificationWindowStart)));
        var timelineOpeners = await ScalarInt("SELECT COUNT(DISTINCT n.RecipientUserId) FROM NotificationOutbox n WHERE n.NotificationType='engagement' AND n.Status='Sent' AND n.SentAtUtc >= $from AND EXISTS(SELECT 1 FROM ProductEvents e WHERE e.UserId=n.RecipientUserId AND e.EventName='timeline_open_engagement' AND e.OccurredAtUtc>=n.SentAtUtc)", ct, ("$from", Dt(notificationWindowStart)));
        return new ProductAnalytics(dailyActive, registered, d1Cohort, d1Retained, d7Cohort, d7Retained,
            activeSevenDays == 0 ? 0 : (double)pickups / activeSevenDays,
            activeSevenDays == 0 ? 0 : (double)publishes / activeSevenDays,
            maturePickups == 0 ? 0 : 100d * pickupConversions / maturePickups,
            publishedBottles == 0 ? 0 : 100d * reportedBottles / publishedBottles,
            notifiedAuthors, timelineOpeners, notifiedAuthors == 0 ? 0 : 100d * timelineOpeners / notifiedAuthors);
    }

    public async Task<bool> BottleNoExistsAsync(string bottleNo, CancellationToken ct)
        => await ScalarLong("SELECT COUNT(*) FROM Bottles WHERE BottleNo=$v", ct, ("$v", bottleNo)) > 0;

    public async Task AddAsync(Bottle bottle, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO Bottles VALUES($id,$no,$author,$content,$created,0,NULL)";
        Add(cmd, ("$id", Id(bottle.Id)), ("$no", bottle.BottleNo), ("$author", bottle.AuthorUserId), ("$content", bottle.Content), ("$created", Dt(bottle.CreatedAt)));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> PublishBottleAsync(Bottle bottle, DateTimeOffset publishedAtUtc, TimeSpan cooldown, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        string? stateJson;
        await using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT Json FROM UserStates WHERE UserId=$u";
            read.Parameters.AddWithValue("$u", bottle.AuthorUserId);
            stateJson = await read.ExecuteScalarAsync(ct) as string;
        }

        var state = stateJson is null
            ? new UserState { UserId = bottle.AuthorUserId }
            : JsonSerializer.Deserialize<UserState>(stateJson, JsonOptions)!;
        if (!state.IsComposing || state.IsReplying || state.IsProvidingFeedback)
            throw new InvalidOperationException("你还没有开始编辑瓶子。请先点击“开始发一个瓶子”。");
        if (!string.Equals(state.Draft?.Trim(), bottle.Content, StringComparison.Ordinal))
            throw new InvalidOperationException("草稿内容刚刚发生变化，请重新发布。");
        if (state.LastPublishAtUtc is { } last && publishedAtUtc - last < cooldown)
            throw new InvalidOperationException($"发布太频繁了，请 {Math.Ceiling((cooldown - (publishedAtUtc - last)).TotalSeconds)} 秒后再试。");

        await using (var add = db.CreateCommand())
        {
            add.Transaction = tx;
            add.CommandText = "INSERT INTO Bottles VALUES($id,$no,$author,$content,$created,0,NULL)";
            Add(add, ("$id", Id(bottle.Id)), ("$no", bottle.BottleNo), ("$author", bottle.AuthorUserId), ("$content", bottle.Content), ("$created", Dt(bottle.CreatedAt)));
            await add.ExecuteNonQueryAsync(ct);
        }

        state.PickupQuota++;
        state.IsComposing = false;
        state.Draft = "";
        state.LastPublishAtUtc = publishedAtUtc;
        await using (var save = db.CreateCommand())
        {
            save.Transaction = tx;
            save.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
            Add(save, ("$u", bottle.AuthorUserId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
            await save.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return state.PickupQuota;
    }

    async Task<Bottle?> IBottleRepository.GetByIdAsync(Guid bottleId, CancellationToken ct) => await FindBottle("Id", Id(bottleId), ct);
    public async Task<Bottle?> GetByNoAsync(string bottleNo, CancellationToken ct) => await FindBottle("BottleNo", bottleNo, ct);

    private async Task<Bottle?> FindBottle(string column, string value, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,DeletedAt,(SELECT ImageFileId FROM PhotoBottleRecords p WHERE p.BottleId=Bottles.Id) FROM Bottles WHERE {column}=$v";
        cmd.Parameters.AddWithValue("$v", value);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new Bottle { Id = Guid.Parse(r.GetString(0)), BottleNo = r.GetString(1), AuthorUserId = r.GetInt64(2), Content = r.GetString(3), CreatedAt = ParseDt(r.GetString(4)), IsDeleted = r.GetInt64(5) != 0, DeletedAt = r.IsDBNull(6) ? null : ParseDt(r.GetString(6)), ImageFileId = r.IsDBNull(7) ? null : r.GetString(7) };
    }

    public async Task<IReadOnlyList<Bottle>> ListByAuthorAsync(long authorUserId, int skip, int take, CancellationToken ct)
    {
        var result = new List<Bottle>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,DeletedAt FROM Bottles WHERE AuthorUserId=$u AND IsDeleted=0 ORDER BY CreatedAt DESC LIMIT $take OFFSET $skip";
        Add(cmd, ("$u", authorUserId), ("$take", take), ("$skip", skip));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add(new Bottle { Id=Guid.Parse(r.GetString(0)), BottleNo=r.GetString(1), AuthorUserId=r.GetInt64(2), Content=r.GetString(3), CreatedAt=ParseDt(r.GetString(4)), IsDeleted=false, DeletedAt=null });
        return result;
    }

    public async Task<bool> DeleteByIdAsync(Guid bottleId, long authorUserId, DateTimeOffset deletedAtUtc, CancellationToken ct)
        => await Execute("UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE Id=$id AND AuthorUserId=$u", ct, ("$d", Dt(deletedAtUtc)), ("$id", Id(bottleId)), ("$u", authorUserId)) > 0;

    public async Task<IReadOnlyList<Bottle>> ListEligibleForPickupAsync(DateTimeOffset nowUtc, DateTimeOffset expireBeforeUtc, CancellationToken ct)
    {
        var result = new List<Bottle>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,BottleNo,AuthorUserId,Content,CreatedAt,(SELECT ImageFileId FROM PhotoBottleRecords p WHERE p.BottleId=Bottles.Id) FROM Bottles WHERE IsDeleted=0 AND CreatedAt >= $expire AND CreatedAt <= $now AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=Bottles.Id) AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords p WHERE p.BottleId=Bottles.Id AND p.Status<>'Published')";
        Add(cmd, ("$expire", Dt(expireBeforeUtc)), ("$now", Dt(nowUtc)));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add(new Bottle { Id=Guid.Parse(r.GetString(0)), BottleNo=r.GetString(1), AuthorUserId=r.GetInt64(2), Content=r.GetString(3), CreatedAt=ParseDt(r.GetString(4)), ImageFileId=r.IsDBNull(5) ? null : r.GetString(5) });
        return result;
    }

    public async Task<AtomicPickupOutcome> TryPickupAsync(long userId, DateTimeOffset nowUtc, DateTimeOffset expireBeforeUtc, int maxPickupCount, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);

        string? stateJson;
        await using (var readState = db.CreateCommand())
        {
            readState.Transaction = tx;
            readState.CommandText = "SELECT Json FROM UserStates WHERE UserId=$u";
            readState.Parameters.AddWithValue("$u", userId);
            stateJson = await readState.ExecuteScalarAsync(ct) as string;
        }
        var state = stateJson is null ? new UserState { UserId = userId } : JsonSerializer.Deserialize<UserState>(stateJson, JsonOptions)!;
        state.BlockedUserIds ??= [];

        if (state.PickupQuota <= 0)
            return new AtomicPickupOutcome(AtomicPickupFailure.NoQuota, null, 0, state.PickupQuota, 0, TimeSpan.Zero);
        if (state.LastPickupAtUtc is { } last && nowUtc - last < TimeSpan.FromMinutes(1))
            return new AtomicPickupOutcome(AtomicPickupFailure.Cooldown, null, 0, state.PickupQuota, 0, TimeSpan.FromMinutes(1) - (nowUtc - last));

        var blockedIds = state.BlockedUserIds.ToArray();
        var blockedSql = blockedIds.Length == 0
            ? ""
            : $" AND b.AuthorUserId NOT IN ({string.Join(",", blockedIds.Select((_, index) => "$blocked" + index))})";
        Bottle? bottle;
        await using (var pick = db.CreateCommand())
        {
            pick.Transaction = tx;
            pick.CommandText = $"SELECT b.Id,b.BottleNo,b.AuthorUserId,b.Content,b.CreatedAt,(SELECT ImageFileId FROM PhotoBottleRecords z WHERE z.BottleId=b.Id) FROM Bottles b WHERE b.IsDeleted=0 AND b.CreatedAt >= $expire AND b.CreatedAt <= $now AND b.AuthorUserId<>$user AND NOT EXISTS(SELECT 1 FROM Pickups p WHERE p.PickerUserId=$user AND p.BottleId=b.Id) AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE x.BlockerUserId=$user AND x.BlockedUserId=b.AuthorUserId) AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id) AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords z WHERE z.BottleId=b.Id AND z.Status<>'Published') AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId=b.AuthorUserId AND n.UntilUtc>$now) AND (SELECT COUNT(*) FROM Pickups p WHERE p.BottleId=b.Id)<$max{blockedSql} ORDER BY RANDOM() LIMIT 1";
            Add(pick, ("$expire", Dt(expireBeforeUtc)), ("$now", Dt(nowUtc)), ("$user", userId), ("$max", maxPickupCount));
            for (var i = 0; i < blockedIds.Length; i++)
                pick.Parameters.AddWithValue($"$blocked{i}", blockedIds[i]);
            await using var reader = await pick.ExecuteReaderAsync(ct);
            bottle = await reader.ReadAsync(ct)
                ? new Bottle { Id = Guid.Parse(reader.GetString(0)), BottleNo = reader.GetString(1), AuthorUserId = reader.GetInt64(2), Content = reader.GetString(3), CreatedAt = ParseDt(reader.GetString(4)), ImageFileId = reader.IsDBNull(5) ? null : reader.GetString(5) }
                : null;
        }

        if (bottle is null)
            return new AtomicPickupOutcome(AtomicPickupFailure.NoEligibleBottle, null, 0, state.PickupQuota, 0, TimeSpan.Zero);

        await using (var record = db.CreateCommand())
        {
            record.Transaction = tx;
            record.CommandText = "INSERT INTO Pickups(PickerUserId,BottleId,PickedAt) VALUES($u,$b,$t)";
            Add(record, ("$u", userId), ("$b", Id(bottle.Id)), ("$t", Dt(nowUtc)));
            await record.ExecuteNonQueryAsync(ct);
        }

        state.PickupQuota--;
        state.LastPickupAtUtc = nowUtc;
        await using (var saveState = db.CreateCommand())
        {
            saveState.Transaction = tx;
            saveState.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
            Add(saveState, ("$u", userId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
            await saveState.ExecuteNonQueryAsync(ct);
        }

        var pickupCount = await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Pickups WHERE BottleId=$b", ct, ("$b", Id(bottle.Id)));
        var likeCount = await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Likes WHERE BottleId=$b", ct, ("$b", Id(bottle.Id)));
        await tx.CommitAsync(ct);
        return new AtomicPickupOutcome(AtomicPickupFailure.None, bottle, pickupCount, state.PickupQuota, likeCount, TimeSpan.Zero);
    }

    private static async Task<int> ScalarIntInTransaction(SqliteConnection db, SqliteTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        Add(cmd, args);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public async Task SetModerationHoldAsync(Guid bottleId, bool held, DateTimeOffset changedAtUtc, CancellationToken ct)
    {
        if (held)
            await Execute("INSERT INTO BottleModerationHolds(BottleId,CreatedAtUtc) VALUES($b,$t) ON CONFLICT(BottleId) DO UPDATE SET CreatedAtUtc=excluded.CreatedAtUtc", ct, ("$b", Id(bottleId)), ("$t", Dt(changedAtUtc)));
        else
            await Execute("DELETE FROM BottleModerationHolds WHERE BottleId=$b", ct, ("$b", Id(bottleId)));
    }

    public Task<int> DeleteAllByAuthorAsync(long authorUserId, DateTimeOffset deletedAtUtc, CancellationToken ct) => Execute("UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE AuthorUserId=$u AND IsDeleted=0", ct, ("$d", Dt(deletedAtUtc)), ("$u", authorUserId));
    public Task<int> DeleteExpiredAsync(DateTimeOffset expireBeforeUtc, DateTimeOffset deletedAtUtc, CancellationToken ct) => Execute("UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE CreatedAt < $e AND IsDeleted=0", ct, ("$d", Dt(deletedAtUtc)), ("$e", Dt(expireBeforeUtc)));

    public Task<bool> HasPickedAsync(long pickerUserId, Guid bottleId, CancellationToken ct) => Exists("SELECT 1 FROM Pickups WHERE PickerUserId=$u AND BottleId=$b", ct, ("$u", pickerUserId), ("$b", Id(bottleId)));
    public async Task RecordPickupAsync(long pickerUserId, Guid bottleId, DateTimeOffset pickedAtUtc, CancellationToken ct) => await Execute("INSERT OR IGNORE INTO Pickups VALUES($u,$b,$t)", ct, ("$u", pickerUserId), ("$b", Id(bottleId)), ("$t", Dt(pickedAtUtc)));
    public Task<int> CountPickupsAsync(Guid bottleId, CancellationToken ct) => ScalarInt("SELECT COUNT(*) FROM Pickups WHERE BottleId=$b", ct, ("$b", Id(bottleId)));
    public Task<bool> HasLikedAsync(long userId, Guid bottleId, CancellationToken ct) => Exists("SELECT 1 FROM Likes WHERE UserId=$u AND BottleId=$b", ct, ("$u", userId), ("$b", Id(bottleId)));
    public async Task<bool> AddLikeAsync(long userId, Guid bottleId, CancellationToken ct) => await Execute("INSERT OR IGNORE INTO Likes VALUES($u,$b)", ct, ("$u", userId), ("$b", Id(bottleId))) > 0;
    public Task<int> CountLikesAsync(Guid bottleId, CancellationToken ct) => ScalarInt("SELECT COUNT(*) FROM Likes WHERE BottleId=$b", ct, ("$b", Id(bottleId)));

    public async Task<UserState> GetAsync(long userId, CancellationToken ct)
    {
        var json = await ScalarText("SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        return json is null ? new UserState { UserId=userId } : JsonSerializer.Deserialize<UserState>(json, JsonOptions)!;
    }
    public async Task SaveAsync(UserState state, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        await using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT Json FROM UserStates WHERE UserId=$u";
            read.Parameters.AddWithValue("$u", state.UserId);
            if (await read.ExecuteScalarAsync(ct) is string json)
            {
                var current = JsonSerializer.Deserialize<UserState>(json, JsonOptions)!;
                state.PickupQuota = current.PickupQuota;
                state.LastPickupAtUtc = current.LastPickupAtUtc;
            }
        }

        await using var save = db.CreateCommand();
        save.Transaction = tx;
        save.CommandText = "INSERT INTO UserStates VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
        Add(save, ("$u", state.UserId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
        await save.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<bool> TryAcquireAsync(long userId, string action, DateTimeOffset nowUtc, int limit, TimeSpan window, CancellationToken ct)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(action) || limit < 1 || window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(limit), "Rate limit parameters are invalid.");

        var now = Dt(nowUtc);
        var cutoff = Dt(nowUtc - window);
        return await Execute("INSERT INTO UserRateLimits(UserId,Action,WindowStartedAtUtc,EventCount) VALUES($u,$a,$now,1) ON CONFLICT(UserId,Action) DO UPDATE SET WindowStartedAtUtc=CASE WHEN UserRateLimits.WindowStartedAtUtc <= $cutoff THEN excluded.WindowStartedAtUtc ELSE UserRateLimits.WindowStartedAtUtc END,EventCount=CASE WHEN UserRateLimits.WindowStartedAtUtc <= $cutoff THEN 1 ELSE UserRateLimits.EventCount+1 END WHERE UserRateLimits.WindowStartedAtUtc <= $cutoff OR UserRateLimits.EventCount < $limit", ct,
            ("$u", userId), ("$a", action), ("$now", now), ("$cutoff", cutoff), ("$limit", limit)) > 0;
    }

    public async Task<bool> AddReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId, DateTimeOffset reportedAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var effectiveReportedAt = reportedAtUtc;
        await using (var review = db.CreateCommand())
        {
            review.Transaction = (SqliteTransaction)tx;
            review.CommandText = "SELECT ReviewedAtUtc FROM ReportReviews WHERE BottleId=$b AND AuthorUserId=$a";
            Add(review, ("$b", Id(bottleId)), ("$a", targetAuthorUserId));
            if (await review.ExecuteScalarAsync(ct) is string reviewedAtText)
            {
                var reviewedAt = ParseDt(reviewedAtText);
                if (effectiveReportedAt <= reviewedAt) effectiveReportedAt = reviewedAt.AddTicks(1);
            }
        }
        await using (var previous = db.CreateCommand())
        {
            previous.Transaction = (SqliteTransaction)tx;
            previous.CommandText = "SELECT MAX(ReportedAt) FROM ReportEventsV2 WHERE ReporterUserId=$r AND BottleId=$b";
            Add(previous, ("$r", reporterUserId), ("$b", Id(bottleId)));
            if (await previous.ExecuteScalarAsync(ct) is string previousAtText)
            {
                var previousAt = ParseDt(previousAtText);
                if (effectiveReportedAt <= previousAt) effectiveReportedAt = previousAt.AddTicks(1);
            }
        }
        await using var cmd = db.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = "INSERT OR IGNORE INTO ReportEventsV2 VALUES($r,$a,$b,$t)";
        Add(cmd, ("$r", reporterUserId), ("$a", targetAuthorUserId), ("$b", Id(bottleId)), ("$t", Dt(effectiveReportedAt)));
        var added = await cmd.ExecuteNonQueryAsync(ct) > 0;
        if (added)
        {
            await using var hold = db.CreateCommand();
            hold.Transaction = (SqliteTransaction)tx;
            hold.CommandText = "INSERT INTO BottleModerationHolds(BottleId,CreatedAtUtc) VALUES($b,$t) ON CONFLICT(BottleId) DO UPDATE SET CreatedAtUtc=excluded.CreatedAtUtc";
            Add(hold, ("$b", Id(bottleId)), ("$t", Dt(effectiveReportedAt)));
            await hold.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return added;
    }
    public Task<int> CountDistinctReportersAsync(long targetAuthorUserId, CancellationToken ct) => ScalarInt("SELECT COUNT(DISTINCT ReporterUserId) FROM ReportEventsV2 WHERE TargetAuthorUserId=$u", ct, ("$u", targetAuthorUserId));
    public Task<int> CountDistinctReportersAsync(long targetAuthorUserId, Guid bottleId, CancellationToken ct) => ScalarInt("SELECT COUNT(DISTINCT r.ReporterUserId) FROM ReportEventsV2 r LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId WHERE r.TargetAuthorUserId=$u AND r.BottleId=$b AND (v.BottleId IS NULL OR r.ReportedAt > v.ReviewedAtUtc)", ct, ("$u", targetAuthorUserId), ("$b", Id(bottleId)));
    public async Task<bool> AddBlockAsync(long blockerUserId, long blockedAuthorUserId, DateTimeOffset blockedAtUtc, CancellationToken ct) => await Execute("INSERT OR IGNORE INTO Blocks VALUES($b,$u,$t)", ct, ("$b", blockerUserId), ("$u", blockedAuthorUserId), ("$t", Dt(blockedAtUtc))) > 0;
    public Task<bool> IsBlockedAsync(long blockerUserId, long blockedAuthorUserId, CancellationToken ct) => Exists("SELECT 1 FROM Blocks WHERE BlockerUserId=$b AND BlockedUserId=$u", ct, ("$b", blockerUserId), ("$u", blockedAuthorUserId));
    public Task<int> CountDistinctBlockersAsync(long blockedAuthorUserId, CancellationToken ct) => ScalarInt("SELECT COUNT(DISTINCT BlockerUserId) FROM Blocks WHERE BlockedUserId=$u", ct, ("$u", blockedAuthorUserId));

    public async Task<DateTimeOffset?> GetBannedUntilAsync(long userId, CancellationToken ct)
    {
        var text = await ScalarText("SELECT UntilUtc FROM Bans WHERE UserId=$u", ct, ("$u", userId));
        return text is null ? null : ParseDt(text);
    }
    public async Task BanAsync(long userId, DateTimeOffset untilUtc, string reason, CancellationToken ct) => await Execute("INSERT INTO Bans VALUES($u,$t,$r) ON CONFLICT(UserId) DO UPDATE SET UntilUtc=excluded.UntilUtc,Reason=excluded.Reason", ct, ("$u", userId), ("$t", Dt(untilUtc)), ("$r", reason));
    public async Task UnbanAsync(long userId, CancellationToken ct) => await Execute("DELETE FROM Bans WHERE UserId=$u", ct, ("$u", userId));

    public async Task<IReadOnlyList<AdminReport>> ListReportsAsync(int skip, int take, CancellationToken ct)
    {
        var items = new List<AdminReport>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT r.BottleId,b.BottleNo,r.TargetAuthorUserId,MIN(r.ReporterUserId),b.Content,MAX(r.ReportedAt),COUNT(DISTINCT r.ReporterUserId) FROM ReportEventsV2 r JOIN Bottles b ON b.Id=r.BottleId LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId WHERE b.IsDeleted=0 AND (v.BottleId IS NULL OR r.ReportedAt > v.ReviewedAtUtc) GROUP BY r.BottleId,b.BottleNo,r.TargetAuthorUserId,b.Content ORDER BY CASE WHEN COUNT(DISTINCT r.ReporterUserId)>=6 THEN 0 ELSE 1 END,MAX(r.ReportedAt) DESC LIMIT $take OFFSET $skip";
        Add(cmd, ("$take", take), ("$skip", skip));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new AdminReport(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4), ParseDt(reader.GetString(5)), reader.GetInt32(6)));
        return items;
    }

    public async Task<bool> ReviewReportAsync(Guid bottleId, long authorUserId, long reviewerUserId, DateTimeOffset reviewedAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = "INSERT OR REPLACE INTO ReportReviews(BottleId,AuthorUserId,ReviewedBy,ReviewedAtUtc) SELECT $b,$a,$r,$t WHERE EXISTS(SELECT 1 FROM ReportEventsV2 r LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId WHERE r.BottleId=$b AND r.TargetAuthorUserId=$a AND (v.BottleId IS NULL OR r.ReportedAt > v.ReviewedAtUtc))";
        Add(cmd, ("$b", Id(bottleId)), ("$a", authorUserId), ("$r", reviewerUserId), ("$t", Dt(reviewedAtUtc)));
        var reviewed = await cmd.ExecuteNonQueryAsync(ct) > 0;
        if (reviewed)
        {
            await using var clear = db.CreateCommand();
            clear.Transaction = (SqliteTransaction)tx;
            clear.CommandText = "DELETE FROM BottleModerationHolds WHERE BottleId=$b";
            clear.Parameters.AddWithValue("$b", Id(bottleId));
            await clear.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return reviewed;
    }

    public async Task<PhotoBottleResult> AddPhotoBottleAsync(Bottle bottle, string imageFileId, string sha256, IReadOnlyList<string> fingerprints, CancellationToken ct)
    {
        if (bottle is null || string.IsNullOrWhiteSpace(imageFileId) || imageFileId.Length > 512
            || string.IsNullOrWhiteSpace(sha256) || sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)
            || fingerprints is null || fingerprints.Count == 0
            || fingerprints.Any(x => x.Length != 22 || !x.All(Uri.IsHexDigit)))
            throw new ArgumentException("图片文件标识或指纹格式无效。");
        sha256 = sha256.ToUpperInvariant();
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var status = "Published";
        var existingExact = false;
        var duplicateMatch = false;
        var quarantineMatch = false;
        await using (var exact = db.CreateCommand())
        {
            exact.Transaction = (SqliteTransaction)tx;
            exact.CommandText = "SELECT 1 FROM PhotoBottleRecords WHERE Sha256=$sha LIMIT 1";
            exact.Parameters.AddWithValue("$sha", sha256);
            existingExact = await exact.ExecuteScalarAsync(ct) is not null;
        }
        if (!existingExact)
        {
            var bandTerms = fingerprints.SelectMany(FingerprintBands).Distinct().ToArray();
            await using var scan = db.CreateCommand();
            scan.Transaction = (SqliteTransaction)tx;
            var predicates = new List<string>(bandTerms.Length);
            for (var i = 0; i < bandTerms.Length; i++)
            {
                predicates.Add($"(f.BandIndex=$bi{i} AND f.BandValue=$bv{i})");
                scan.Parameters.AddWithValue($"$bi{i}", bandTerms[i].BandIndex);
                scan.Parameters.AddWithValue($"$bv{i}", bandTerms[i].BandValue);
            }
            scan.CommandText = $"SELECT DISTINCT p.FingerprintsJson FROM PhotoBottleRecords p WHERE p.Status='Published' AND EXISTS(SELECT 1 FROM PhotoFingerprintBands f WHERE f.BottleId=p.BottleId AND ({string.Join(" OR ", predicates)}))";
            await using var reader = await scan.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var prior = JsonSerializer.Deserialize<string[]>(reader.GetString(0)) ?? [];
                foreach (var left in fingerprints)
                    foreach (var right in prior)
                        if (left.Length >= 22 && right.Length >= 22
                            && ulong.TryParse(left[..16], System.Globalization.NumberStyles.HexNumber, null, out var a)
                            && ulong.TryParse(right[..16], System.Globalization.NumberStyles.HexNumber, null, out var b))
                        {
                            var distance = System.Numerics.BitOperations.PopCount(a ^ b);
                            var colorDelta = Math.Max(Math.Abs(Convert.ToInt32(left.Substring(16, 2), 16) - Convert.ToInt32(right.Substring(16, 2), 16)),
                                Math.Max(Math.Abs(Convert.ToInt32(left.Substring(18, 2), 16) - Convert.ToInt32(right.Substring(18, 2), 16)), Math.Abs(Convert.ToInt32(left.Substring(20, 2), 16) - Convert.ToInt32(right.Substring(20, 2), 16))));
                            duplicateMatch |= distance <= 3 && colorDelta <= 15;
                            quarantineMatch |= distance <= 9 && colorDelta <= 30;
                        }
            }
        }
        if (existingExact || duplicateMatch) status = "Duplicate";
        else if (quarantineMatch) status = "Quarantined";

        await using (var add = db.CreateCommand())
        {
            add.Transaction = (SqliteTransaction)tx;
            add.CommandText = "INSERT INTO Bottles VALUES($id,$no,$author,$content,$created,0,NULL)";
            Add(add, ("$id", Id(bottle.Id)), ("$no", bottle.BottleNo), ("$author", bottle.AuthorUserId), ("$content", bottle.Content), ("$created", Dt(bottle.CreatedAt)));
            await add.ExecuteNonQueryAsync(ct);
        }
        await using (var addImage = db.CreateCommand())
        {
            addImage.Transaction = (SqliteTransaction)tx;
            addImage.CommandText = "INSERT INTO PhotoBottleRecords(BottleId,ImageFileId,Sha256,FingerprintsJson,Status,CreatedAtUtc) VALUES($id,$file,$sha,$fp,$status,$created)";
            Add(addImage, ("$id", Id(bottle.Id)), ("$file", imageFileId), ("$sha", sha256), ("$fp", JsonSerializer.Serialize(fingerprints)), ("$status", status), ("$created", Dt(bottle.CreatedAt)));
            await addImage.ExecuteNonQueryAsync(ct);
        }
        foreach (var (bandIndex, bandValue) in fingerprints.SelectMany(FingerprintBands).Distinct())
        {
            await using var addBand = db.CreateCommand();
            addBand.Transaction = (SqliteTransaction)tx;
            addBand.CommandText = "INSERT OR IGNORE INTO PhotoFingerprintBands(BottleId,BandIndex,BandValue) VALUES($id,$i,$v)";
            Add(addBand, ("$id", Id(bottle.Id)), ("$i", bandIndex), ("$v", bandValue));
            await addBand.ExecuteNonQueryAsync(ct);
        }

        var quota = 0;
        string? stateJson;
        await using (var read = db.CreateCommand())
        {
            read.Transaction = (SqliteTransaction)tx;
            read.CommandText = "SELECT Json FROM UserStates WHERE UserId=$u";
            read.Parameters.AddWithValue("$u", bottle.AuthorUserId);
            stateJson = await read.ExecuteScalarAsync(ct) as string;
        }
        var state = stateJson is null ? new UserState { UserId = bottle.AuthorUserId } : JsonSerializer.Deserialize<UserState>(stateJson, JsonOptions)!;
        state.IsComposing = false;
        state.Draft = "";
        state.LastPublishAtUtc = bottle.CreatedAt;
        if (status == "Published")
        {
            state.PickupQuota++;
            quota = state.PickupQuota;
        }
        await using (var save = db.CreateCommand())
        {
            save.Transaction = (SqliteTransaction)tx;
            save.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
            Add(save, ("$u", bottle.AuthorUserId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
            await save.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new PhotoBottleResult(Enum.Parse<PhotoBottleStatus>(status), quota);
    }

    public async Task<IReadOnlyList<AdminPhotoBottle>> ListPhotoReviewQueueAsync(int skip, int take, CancellationToken ct)
    {
        var items = new List<AdminPhotoBottle>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT b.Id,b.BottleNo,b.AuthorUserId,p.ImageFileId,p.Status,b.CreatedAt FROM PhotoBottleRecords p JOIN Bottles b ON b.Id=p.BottleId WHERE p.Status<>'Published' AND b.IsDeleted=0 ORDER BY CASE p.Status WHEN 'Duplicate' THEN 0 ELSE 1 END,p.CreatedAtUtc LIMIT $take OFFSET $skip";
        Add(cmd, ("$take", take), ("$skip", skip));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new AdminPhotoBottle(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), ParseDt(reader.GetString(5))));
        return items;
    }

    public Task<string?> GetPendingPhotoFileIdAsync(Guid bottleId, CancellationToken ct)
        => ScalarText("SELECT p.ImageFileId FROM PhotoBottleRecords p JOIN Bottles b ON b.Id=p.BottleId WHERE p.BottleId=$b AND p.Status<>'Published' AND b.IsDeleted=0", ct, ("$b", Id(bottleId)));

    public async Task<bool> ResolvePhotoBottleAsync(Guid bottleId, bool publish, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (publish)
        {
            long? authorId = null;
            await using (var find = db.CreateCommand())
            {
                find.Transaction = tx;
                find.CommandText = "SELECT b.AuthorUserId FROM PhotoBottleRecords p JOIN Bottles b ON b.Id=p.BottleId WHERE p.BottleId=$b AND p.Status<>'Published' AND b.IsDeleted=0";
                find.Parameters.AddWithValue("$b", Id(bottleId));
                var value = await find.ExecuteScalarAsync(ct);
                if (value is not null && !ReferenceEquals(value, DBNull.Value)) authorId = Convert.ToInt64(value);
            }
            if (authorId is null) { await tx.CommitAsync(ct); return false; }
            await using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE PhotoBottleRecords SET Status='Published' WHERE BottleId=$b AND Status<>'Published'";
                cmd.Parameters.AddWithValue("$b", Id(bottleId));
                if (await cmd.ExecuteNonQueryAsync(ct) == 0) { await tx.CommitAsync(ct); return false; }
            }
            string? json;
            await using (var read = db.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT Json FROM UserStates WHERE UserId=$u";
                read.Parameters.AddWithValue("$u", authorId.Value);
                json = await read.ExecuteScalarAsync(ct) as string;
            }
            var state = json is null ? new UserState { UserId = authorId.Value } : JsonSerializer.Deserialize<UserState>(json, JsonOptions)!;
            state.PickupQuota++;
            await using (var save = db.CreateCommand())
            {
                save.Transaction = tx;
                save.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
                Add(save, ("$u", authorId.Value), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
                await save.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            return true;
        }
        await using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = "UPDATE Bottles SET IsDeleted=1,DeletedAt=$now WHERE Id=$b AND IsDeleted=0 AND EXISTS(SELECT 1 FROM PhotoBottleRecords WHERE BottleId=$b AND Status<>'Published')";
            Add(cmd, ("$now", Dt(DateTimeOffset.UtcNow)), ("$b", Id(bottleId)));
            var changed = await cmd.ExecuteNonQueryAsync(ct) > 0;
            await tx.CommitAsync(ct);
            return changed;
        }
    }

    public async Task<IReadOnlyList<Bottle>> SearchBottlesAsync(string query, int skip, int take, CancellationToken ct)
    {
        var items = new List<Bottle>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,DeletedAt FROM Bottles WHERE ($q='' OR BottleNo LIKE $like OR Content LIKE $like OR CAST(AuthorUserId AS TEXT)=$q) ORDER BY CreatedAt DESC LIMIT $take OFFSET $skip";
        Add(cmd, ("$q", query), ("$like", $"%{query}%"), ("$take", take), ("$skip", skip));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new Bottle { Id=Guid.Parse(reader.GetString(0)), BottleNo=reader.GetString(1), AuthorUserId=reader.GetInt64(2), Content=reader.GetString(3), CreatedAt=ParseDt(reader.GetString(4)), IsDeleted=reader.GetInt64(5) != 0, DeletedAt=reader.IsDBNull(6) ? null : ParseDt(reader.GetString(6)) });
        return items;
    }

    public async Task<AdminUserSummary> GetUserSummaryAsync(long userId, CancellationToken ct)
    {
        var active = await ScalarInt("SELECT COUNT(*) FROM Bottles WHERE AuthorUserId=$u AND IsDeleted=0", ct, ("$u", userId));
        var reports = await ScalarInt("SELECT COUNT(DISTINCT ReporterUserId) FROM ReportEventsV2 WHERE TargetAuthorUserId=$u", ct, ("$u", userId));
        var blocks = await ScalarInt("SELECT COUNT(DISTINCT BlockerUserId) FROM Blocks WHERE BlockedUserId=$u", ct, ("$u", userId));
        return new AdminUserSummary(userId, active, reports, blocks, await GetBannedUntilAsync(userId, ct));
    }

    public async Task<AdminDashboard> GetDashboardAsync(DateTimeOffset nowUtc, CancellationToken ct)
        => new(
            await ScalarInt("SELECT COUNT(*) FROM Bottles WHERE IsDeleted=0", ct),
            await ScalarInt("SELECT COUNT(*) FROM ReportEventsV2 r JOIN Bottles b ON b.Id=r.BottleId LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId WHERE b.IsDeleted=0 AND (v.BottleId IS NULL OR r.ReportedAt > v.ReviewedAtUtc)", ct),
            await ScalarInt("SELECT COUNT(*) FROM Bans WHERE UntilUtc>$now", ct, ("$now", Dt(nowUtc))),
            await ScalarInt("SELECT COUNT(*) FROM UserStates", ct));

    public async Task<bool> DeleteBottleAsync(Guid bottleId, DateTimeOffset deletedAtUtc, CancellationToken ct)
        => await Execute("UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE Id=$id AND IsDeleted=0", ct, ("$d", Dt(deletedAtUtc)), ("$id", Id(bottleId))) > 0;

    public async Task AddAuditAsync(long adminUserId, string action, string target, string details, DateTimeOffset createdAtUtc, CancellationToken ct)
        => await Execute("INSERT INTO AdminAudit(AdminUserId,Action,Target,Details,CreatedAtUtc) VALUES($admin,$action,$target,$details,$created)", ct,
            ("$admin", adminUserId), ("$action", action), ("$target", target), ("$details", details), ("$created", Dt(createdAtUtc)));

    public async Task<IReadOnlyList<AdminAuditEntry>> ListAuditAsync(int take, CancellationToken ct)
    {
        var items = new List<AdminAuditEntry>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,AdminUserId,Action,Target,Details,CreatedAtUtc FROM AdminAudit ORDER BY Id DESC LIMIT $take";
        cmd.Parameters.AddWithValue("$take", take);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new AdminAuditEntry(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), ParseDt(reader.GetString(5))));
        return items;
    }

    public async Task<long> AddFeedbackAsync(long userId, string category, string content, DateTimeOffset createdAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var limit = db.CreateCommand();
        limit.Transaction = (SqliteTransaction)tx;
        limit.CommandText = "INSERT INTO FeedbackRateLimits(UserId,LastSubmittedAtUtc) VALUES($u,$t) ON CONFLICT(UserId) DO UPDATE SET LastSubmittedAtUtc=excluded.LastSubmittedAtUtc WHERE FeedbackRateLimits.LastSubmittedAtUtc <= $cutoff";
        Add(limit, ("$u", userId), ("$t", Dt(createdAtUtc)), ("$cutoff", Dt(createdAtUtc.AddMinutes(-10))));
        if (await limit.ExecuteNonQueryAsync(ct) == 0)
            throw new InvalidOperationException("你刚提交过反馈，请 10 分钟后再试。");

        await using var cmd = db.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = "INSERT INTO Feedback(UserId,Category,Content,CreatedAtUtc) VALUES($u,$c,$x,$t); SELECT last_insert_rowid();";
        Add(cmd, ("$u", userId), ("$c", category), ("$x", content), ("$t", Dt(createdAtUtc)));
        var id = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task<IReadOnlyList<UserFeedback>> ListFeedbackAsync(int skip, int take, bool unresolvedOnly, CancellationToken ct)
    {
        var items = new List<UserFeedback>(); await using var db = await Connected(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,UserId,Category,Content,CreatedAtUtc,IsResolved FROM Feedback WHERE ($unresolved=0 OR IsResolved=0) ORDER BY IsResolved,Id DESC LIMIT $take OFFSET $skip";
        Add(cmd, ("$unresolved", unresolvedOnly ? 1 : 0), ("$take", take), ("$skip", skip)); await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new UserFeedback(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), ParseDt(reader.GetString(4)), reader.GetInt64(5) != 0));
        return items;
    }

    public async Task<bool> ResolveFeedbackAsync(long feedbackId, long adminUserId, DateTimeOffset resolvedAtUtc, CancellationToken ct)
        => await Execute("UPDATE Feedback SET IsResolved=1,ResolvedBy=$a,ResolvedAtUtc=$t WHERE Id=$id AND IsResolved=0", ct, ("$a", adminUserId), ("$t", Dt(resolvedAtUtc)), ("$id", feedbackId)) > 0;

    async Task<ConversationThread?> IConversationThreadRepository.GetByIdAsync(Guid threadId, CancellationToken ct)
    {
        await using var db = await Connected(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,BottleId,AuthorUserId,PickerUserId,CreatedAtUtc,LastMessageAtUtc FROM Threads WHERE Id=$id"; cmd.Parameters.AddWithValue("$id", Id(threadId));
        await using var r = await cmd.ExecuteReaderAsync(ct); if (!await r.ReadAsync(ct)) return null;
        return new ConversationThread { Id=Guid.Parse(r.GetString(0)), BottleId=Guid.Parse(r.GetString(1)), AuthorUserId=r.GetInt64(2), PickerUserId=r.GetInt64(3), CreatedAtUtc=ParseDt(r.GetString(4)), LastMessageAtUtc=ParseDt(r.GetString(5)) };
    }
    public async Task<ConversationThread> GetOrCreateAsync(Guid bottleId, long authorUserId, long pickerUserId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO Threads VALUES($id,$b,$a,$p,$c,$c)";
        var id = Guid.NewGuid(); Add(cmd, ("$id", Id(id)), ("$b", Id(bottleId)), ("$a", authorUserId), ("$p", pickerUserId), ("$c", Dt(nowUtc)));
        await cmd.ExecuteNonQueryAsync(ct);
        await using var find = db.CreateCommand(); find.CommandText = "SELECT Id,BottleId,AuthorUserId,PickerUserId,CreatedAtUtc,LastMessageAtUtc FROM Threads WHERE BottleId=$b AND PickerUserId=$p"; Add(find, ("$b", Id(bottleId)), ("$p", pickerUserId));
        await using var r = await find.ExecuteReaderAsync(ct); await r.ReadAsync(ct);
        return new ConversationThread { Id=Guid.Parse(r.GetString(0)), BottleId=Guid.Parse(r.GetString(1)), AuthorUserId=r.GetInt64(2), PickerUserId=r.GetInt64(3), CreatedAtUtc=ParseDt(r.GetString(4)), LastMessageAtUtc=ParseDt(r.GetString(5)) };
    }
    public async Task TouchAsync(Guid threadId, DateTimeOffset nowUtc, CancellationToken ct) => await Execute("UPDATE Threads SET LastMessageAtUtc=$t WHERE Id=$id", ct, ("$t", Dt(nowUtc)), ("$id", Id(threadId)));
    public async Task AddAsync(ConversationMessage message, CancellationToken ct) => await Execute("INSERT INTO Messages VALUES($id,$thread,$from,$to,$content,$created)", ct, ("$id", Id(message.Id)), ("$thread", Id(message.ThreadId)), ("$from", message.FromUserId), ("$to", message.ToUserId), ("$content", message.Content), ("$created", Dt(message.CreatedAtUtc)));

    private async Task<SqliteConnection> Connected(CancellationToken ct) { var db=Open(); await db.OpenAsync(ct); return db; }

    private async Task BackfillPhotoFingerprintBandsAsync(SqliteConnection db, CancellationToken ct)
    {
        var missing = new List<(string BottleId, string Fingerprints)>();
        await using (var read = db.CreateCommand())
        {
            read.CommandText = "SELECT p.BottleId,p.FingerprintsJson FROM PhotoBottleRecords p WHERE NOT EXISTS(SELECT 1 FROM PhotoFingerprintBands f WHERE f.BottleId=p.BottleId)";
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) missing.Add((reader.GetString(0), reader.GetString(1)));
        }
        if (missing.Count == 0) return;
        await using var tx = db.BeginTransaction(deferred: false);
        foreach (var item in missing)
            foreach (var (bandIndex, bandValue) in (JsonSerializer.Deserialize<string[]>(item.Fingerprints) ?? []).SelectMany(FingerprintBands).Distinct())
            {
                await using var add = db.CreateCommand();
                add.Transaction = tx;
                add.CommandText = "INSERT OR IGNORE INTO PhotoFingerprintBands(BottleId,BandIndex,BandValue) VALUES($id,$i,$v)";
                Add(add, ("$id", item.BottleId), ("$i", bandIndex), ("$v", bandValue));
                await add.ExecuteNonQueryAsync(ct);
            }
        await tx.CommitAsync(ct);
    }

    private static IEnumerable<(int BandIndex, int BandValue)> FingerprintBands(string fingerprint)
    {
        if (fingerprint.Length < 16 || !ulong.TryParse(fingerprint[..16], System.Globalization.NumberStyles.HexNumber, null, out var hash))
            yield break;
        for (var band = 0; band < 10; band++)
        {
            var start = band < 4 ? band * 7 : 28 + (band - 4) * 6;
            var width = band < 4 ? 7 : 6;
            yield return (band, (int)((hash >> start) & ((1UL << width) - 1)));
        }
    }

    private async Task<int> Execute(string sql, CancellationToken ct, params (string Name, object Value)[] args) { await using var db=await Connected(ct); await using var cmd=db.CreateCommand(); cmd.CommandText=sql; Add(cmd,args); return await cmd.ExecuteNonQueryAsync(ct); }
    private async Task<long> ScalarLong(string sql, CancellationToken ct, params (string Name, object Value)[] args) { await using var db=await Connected(ct); await using var cmd=db.CreateCommand(); cmd.CommandText=sql; Add(cmd,args); return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)); }
    private async Task<int> ScalarInt(string sql, CancellationToken ct, params (string Name, object Value)[] args) => checked((int)await ScalarLong(sql,ct,args));
    private async Task<string?> ScalarText(string sql, CancellationToken ct, params (string Name, object Value)[] args) { await using var db=await Connected(ct); await using var cmd=db.CreateCommand(); cmd.CommandText=sql; Add(cmd,args); return await cmd.ExecuteScalarAsync(ct) as string; }
    private async Task<bool> Exists(string sql, CancellationToken ct, params (string Name, object Value)[] args) => await ScalarLong($"SELECT COUNT(*) FROM ({sql})",ct,args)>0;
    private static void Add(SqliteCommand cmd, params (string Name, object Value)[] args) { foreach (var (name,value) in args) cmd.Parameters.AddWithValue(name,value); }
    private static string Id(Guid id) => id.ToString("D");
    private static string Dt(DateTimeOffset dt) => dt.ToUniversalTime().ToString("O");
    private static DateTimeOffset ParseDt(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
}
