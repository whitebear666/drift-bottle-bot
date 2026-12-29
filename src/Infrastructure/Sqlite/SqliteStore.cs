using System.Text.Json;
using Application.Common;
using Application.Administration;
using Application.Bottles.Contracts;
using Application.Conversations.Contracts;
using Application.Risk.Contracts;
using Application.Risk;
using Application.Users;
using Application.Users.Contracts;
using Application.NightSea;
using Application.Stories;
using Application.BlindExchange;
using Domain.Bottles;
using Domain.Conversations;
using Microsoft.Data.Sqlite;

namespace Infrastructure.Sqlite;

public sealed partial class SqliteStore : IBottleRepository, IPickupRepository, IAtomicPickupRepository, IAtomicPublishRepository, IPhotoBottleRepository, IUserStateRepository, IUserRateLimitRepository, IDatabaseHealthRepository, IAdminRepository, IProductAnalyticsRepository, IBottleActivityRepository,
    IAtomicReportHoldRepository, IUserBlockRepository, IBanRepository, ITelegramDeliveryCooldown, IReferralRegistration, IEngagementRepository, IIdentityUnlockRepository, IRegionalPoolRepository, IDailySeedRepository,
    IConversationThreadRepository, IConversationMessageRepository, IConversationDeliveryRepository, INightSeaRepository, IStoryRepository, IBlindExchangeRepository, IAdminReportAlertRepository, IFeedbackNotificationRepository, IConversationRiskAlertRepository
{
    private readonly string _connectionString;
    private readonly IClock? _transactionClock;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public SqliteStore(string connectionString, IClock? transactionClock = null)
    {
        _connectionString = connectionString;
        _transactionClock = transactionClock;
    }

    public static SqliteStore FromDatabasePath(string path, IClock? transactionClock = null)
        => new(new SqliteConnectionStringBuilder { DataSource = path }.ToString(), transactionClock);

    public async Task<bool> IsDatabaseReadyAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await Connected(ct);
            await using var tx = db.BeginTransaction(deferred: false);
            await using (var probe = db.CreateCommand())
            {
                probe.Transaction = tx;
                probe.CommandText = "INSERT INTO AdminAudit(AdminUserId,Action,Target,Details,CreatedAtUtc) VALUES(-1,'health.probe','readiness','rollback', $at)";
                probe.Parameters.AddWithValue("$at", Dt(DateTimeOffset.UtcNow));
                await probe.ExecuteNonQueryAsync(ct);
            }
            await using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Bottles'";
            var initialized = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) == 1;
            await tx.RollbackAsync(ct);
            return initialized;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.CreateFunction<string?, long, bool>("user_state_valid",
            (json, userId) => TryReadParticipantState(json, userId, out var state) && state is not null,
            isDeterministic: true);
        return db;
    }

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
            INSERT OR IGNORE INTO ReportEventsV2(ReporterUserId,TargetAuthorUserId,BottleId,ReportedAt) SELECT ReporterUserId,TargetAuthorUserId,BottleId,ReportedAt FROM Reports;
            INSERT OR IGNORE INTO ReportEventsV2(ReporterUserId,TargetAuthorUserId,BottleId,ReportedAt) SELECT ReporterUserId,TargetAuthorUserId,BottleId,ReportedAt FROM ReportEvents;
            CREATE INDEX IF NOT EXISTS IX_ReportEventsV2_Bottle ON ReportEventsV2(BottleId,TargetAuthorUserId,ReportedAt);
            CREATE TABLE IF NOT EXISTS BottleModerationHolds(BottleId TEXT PRIMARY KEY, CreatedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS PhotoBottleRecords(BottleId TEXT PRIMARY KEY, ImageFileId TEXT NOT NULL, Sha256 TEXT NOT NULL, FingerprintsJson TEXT NOT NULL, Status TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_PhotoBottleRecords_Sha256 ON PhotoBottleRecords(Sha256);
            CREATE INDEX IF NOT EXISTS IX_PhotoBottleRecords_Sha256_NoCase ON PhotoBottleRecords(Sha256 COLLATE NOCASE);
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
            ("20270106_bottle_report_review_history", """
                CREATE TABLE BottleReportReviewHistory(Id INTEGER PRIMARY KEY AUTOINCREMENT, BottleId TEXT NOT NULL, AuthorUserId INTEGER NOT NULL, ReviewedBy INTEGER NOT NULL, ReviewedAtUtc TEXT NOT NULL);
                INSERT INTO BottleReportReviewHistory(BottleId,AuthorUserId,ReviewedBy,ReviewedAtUtc)
                  SELECT BottleId,AuthorUserId,ReviewedBy,ReviewedAtUtc FROM ReportReviews;
                CREATE INDEX IX_BottleReportReviewHistory_Bottle ON BottleReportReviewHistory(BottleId,Id);
                """),
            ("20261222_bottle_activity_and_notification_outbox", """
                CREATE TABLE BottleActorAliases(BottleId TEXT NOT NULL, ActorUserId INTEGER NOT NULL, Alias TEXT NOT NULL, PRIMARY KEY(BottleId,ActorUserId), UNIQUE(BottleId,Alias));
                CREATE TABLE BottleEvents(Id INTEGER PRIMARY KEY AUTOINCREMENT, BottleId TEXT NOT NULL, AuthorUserId INTEGER NOT NULL, ActorUserId INTEGER NOT NULL, EventType TEXT NOT NULL, ActorAlias TEXT NOT NULL, OccurredAtUtc TEXT NOT NULL);
                CREATE INDEX IX_BottleEvents_Author_Time ON BottleEvents(AuthorUserId,OccurredAtUtc DESC);
                CREATE INDEX IX_BottleEvents_Bottle_Time ON BottleEvents(BottleId,OccurredAtUtc);
                CREATE UNIQUE INDEX IX_BottleEvents_OneActionPerActor ON BottleEvents(BottleId,ActorUserId,EventType) WHERE EventType IN ('publish','pickup','like');
                CREATE TABLE NotificationOutbox(Id INTEGER PRIMARY KEY AUTOINCREMENT, RecipientUserId INTEGER NOT NULL, NotificationType TEXT NOT NULL, BucketStartUtc TEXT NOT NULL, AvailableAtUtc TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', Attempts INTEGER NOT NULL DEFAULT 0, SentAtUtc TEXT, UNIQUE(RecipientUserId,NotificationType,BucketStartUtc));
                CREATE INDEX IX_NotificationOutbox_Due ON NotificationOutbox(Status,AvailableAtUtc,Id);
                """),
            ("20261223_conversation_message_reports", """
                ALTER TABLE Messages ADD COLUMN IsDeleted INTEGER NOT NULL DEFAULT 0;
                CREATE TABLE MessageReports(Id INTEGER PRIMARY KEY AUTOINCREMENT, MessageId TEXT NOT NULL, ThreadId TEXT NOT NULL, ReporterUserId INTEGER NOT NULL, Reason TEXT NOT NULL, ReportedAtUtc TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', ReviewedBy INTEGER, ReviewedAtUtc TEXT, UNIQUE(MessageId,ReporterUserId));
                CREATE INDEX IX_MessageReports_Status_Time ON MessageReports(Status,ReportedAtUtc,Id);
                """),
            ("20270107_message_report_review_cycles", """
                ALTER TABLE MessageReports RENAME TO MessageReportsLegacy;
                CREATE TABLE MessageReports(Id INTEGER PRIMARY KEY AUTOINCREMENT, MessageId TEXT NOT NULL, ThreadId TEXT NOT NULL, ReporterUserId INTEGER NOT NULL, Reason TEXT NOT NULL, ReportedAtUtc TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', ReviewedBy INTEGER, ReviewedAtUtc TEXT);
                INSERT INTO MessageReports SELECT * FROM MessageReportsLegacy;
                DROP TABLE MessageReportsLegacy;
                CREATE UNIQUE INDEX IX_MessageReports_Pending ON MessageReports(MessageId,ReporterUserId) WHERE Status='Pending';
                CREATE INDEX IX_MessageReports_Status_Time ON MessageReports(Status,ReportedAtUtc,Id);
                """),
            ("20261224_night_sea_pool_and_rewards", """
                ALTER TABLE Bottles ADD COLUMN IsNightSea INTEGER NOT NULL DEFAULT 0;
                CREATE INDEX IX_Bottles_Pool_Eligible ON Bottles(IsNightSea,IsDeleted,CreatedAt);
                CREATE TABLE NightSeaAdultConsents(UserId INTEGER PRIMARY KEY, ConfirmedAtUtc TEXT NOT NULL);
                CREATE TABLE NightSeaRewards(UserId INTEGER NOT NULL, CycleDate TEXT NOT NULL, GrantedAtUtc TEXT NOT NULL, PRIMARY KEY(UserId,CycleDate));
                CREATE TABLE NightSeaSubscriptions(UserId INTEGER PRIMARY KEY, IsEnabled INTEGER NOT NULL, ChangedAtUtc TEXT NOT NULL);
                """),
            ("20261225_bottle_report_reasons", """
                ALTER TABLE ReportEventsV2 ADD COLUMN Reason TEXT NOT NULL DEFAULT 'other';
                """),
            ("20261226_story_bottles", """
                ALTER TABLE Bottles ADD COLUMN IsStoryBottle INTEGER NOT NULL DEFAULT 0;
                CREATE TABLE StoryBottles(BottleId TEXT PRIMARY KEY, AuthorUserId INTEGER NOT NULL, SegmentCount INTEGER NOT NULL, LastSegmentAtUtc TEXT NOT NULL, IsClosed INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE StorySegments(BottleId TEXT NOT NULL, Sequence INTEGER NOT NULL, AuthorUserId INTEGER NOT NULL, Content TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(BottleId,Sequence), UNIQUE(BottleId,AuthorUserId));
                CREATE INDEX IX_StoryBottles_Open_LastSegment ON StoryBottles(IsClosed,LastSegmentAtUtc);
                CREATE TABLE StoryCompletionOutbox(Id INTEGER PRIMARY KEY AUTOINCREMENT, StoryId TEXT NOT NULL, RecipientUserId INTEGER NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', Attempts INTEGER NOT NULL DEFAULT 0, AvailableAtUtc TEXT NOT NULL, SentAtUtc TEXT, UNIQUE(StoryId,RecipientUserId));
                CREATE INDEX IX_StoryCompletionOutbox_Due ON StoryCompletionOutbox(Status,AvailableAtUtc,Id);
                """),
            ("20261227_blind_exchange_invite_review_reveal", """
                CREATE TABLE BlindExchangeInvites(UserId INTEGER PRIMARY KEY, InvitedBy INTEGER NOT NULL, InvitedAtUtc TEXT NOT NULL, AcceptedAtUtc TEXT, ConsentVersion TEXT);
                CREATE INDEX IX_BlindExchangeInvites_Accepted ON BlindExchangeInvites(AcceptedAtUtc,InvitedAtUtc);
                CREATE TABLE BlindExchanges(Id TEXT PRIMARY KEY, Status TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, ExpiresAtUtc TEXT NOT NULL, UserAReveal INTEGER NOT NULL DEFAULT 0, UserBReveal INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE BlindExchangeMembers(UserId INTEGER PRIMARY KEY, ExchangeId TEXT NOT NULL, Role TEXT NOT NULL, UNIQUE(ExchangeId,Role));
                CREATE INDEX IX_BlindExchangeMembers_Exchange ON BlindExchangeMembers(ExchangeId,UserId);
                CREATE TABLE BlindExchangePhotos(ExchangeId TEXT NOT NULL, UserId INTEGER NOT NULL, ImageFileId TEXT NOT NULL, Sha256 TEXT NOT NULL, Status TEXT NOT NULL, SubmittedAtUtc TEXT NOT NULL, ReviewedBy INTEGER, ReviewedAtUtc TEXT, PRIMARY KEY(ExchangeId,UserId));
                CREATE TABLE BlindExchangeAudit(Id INTEGER PRIMARY KEY AUTOINCREMENT, ExchangeId TEXT NOT NULL, ActorUserId INTEGER NOT NULL, Action TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL);
                CREATE TABLE BlindExchangeOutbox(Id INTEGER PRIMARY KEY AUTOINCREMENT, ExchangeId TEXT NOT NULL, RecipientUserId INTEGER NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', Attempts INTEGER NOT NULL DEFAULT 0, AvailableAtUtc TEXT NOT NULL, SentAtUtc TEXT, UNIQUE(ExchangeId,RecipientUserId));
                CREATE INDEX IX_BlindExchangeOutbox_Due ON BlindExchangeOutbox(Status,AvailableAtUtc,Id);
                """),
            ("20261228_conversation_delivery_outbox", """
                CREATE TABLE ConversationMessageOutbox(Id INTEGER PRIMARY KEY AUTOINCREMENT, MessageId TEXT NOT NULL UNIQUE, Status TEXT NOT NULL DEFAULT 'Pending', Attempts INTEGER NOT NULL DEFAULT 0, AvailableAtUtc TEXT NOT NULL, SentAtUtc TEXT);
                CREATE INDEX IX_ConversationMessageOutbox_Due ON ConversationMessageOutbox(Status,AvailableAtUtc,Id);
                """),
            ("20261228_blind_exchange_reports", """
                CREATE TABLE BlindExchangeReports(Id INTEGER PRIMARY KEY AUTOINCREMENT, ExchangeId TEXT NOT NULL, ReporterUserId INTEGER NOT NULL, Reason TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', CreatedAtUtc TEXT NOT NULL, ResolvedBy INTEGER, ResolvedAtUtc TEXT, UNIQUE(ExchangeId,ReporterUserId));
                CREATE INDEX IX_BlindExchangeReports_Pending ON BlindExchangeReports(Status,Id);
                """),
            ("20261228_serious_report_alert_outbox", """
                CREATE TABLE AdminReportAlertOutbox(Id INTEGER PRIMARY KEY AUTOINCREMENT, ReporterUserId INTEGER NOT NULL, AdminUserId INTEGER NOT NULL, BottleId TEXT NOT NULL, Reason TEXT NOT NULL, DistinctReporterCount INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', Attempts INTEGER NOT NULL DEFAULT 0, AvailableAtUtc TEXT NOT NULL, SentAtUtc TEXT, UNIQUE(ReporterUserId,AdminUserId,BottleId,Reason));
                CREATE INDEX IX_AdminReportAlertOutbox_Due ON AdminReportAlertOutbox(Status,AvailableAtUtc,Id);
                """),
            ("20270108_report_alert_generations", """
                ALTER TABLE AdminReportAlertOutbox RENAME TO OldAdminReportAlertOutbox;
                CREATE TABLE AdminReportAlertOutbox(Id INTEGER PRIMARY KEY AUTOINCREMENT, ReporterUserId INTEGER NOT NULL, AdminUserId INTEGER NOT NULL, BottleId TEXT NOT NULL, Reason TEXT NOT NULL, DistinctReporterCount INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', Attempts INTEGER NOT NULL DEFAULT 0, AvailableAtUtc TEXT NOT NULL, SentAtUtc TEXT);
                INSERT INTO AdminReportAlertOutbox(Id,ReporterUserId,AdminUserId,BottleId,Reason,DistinctReporterCount,CreatedAtUtc,Status,Attempts,AvailableAtUtc,SentAtUtc)
                  SELECT Id,ReporterUserId,AdminUserId,BottleId,Reason,DistinctReporterCount,CreatedAtUtc,Status,Attempts,AvailableAtUtc,SentAtUtc FROM OldAdminReportAlertOutbox;
                DROP TABLE OldAdminReportAlertOutbox;
                CREATE INDEX IX_AdminReportAlertOutbox_Due ON AdminReportAlertOutbox(Status,AvailableAtUtc,Id);
                CREATE UNIQUE INDEX IX_AdminReportAlertOutbox_Active ON AdminReportAlertOutbox(ReporterUserId,AdminUserId,BottleId,Reason) WHERE Status IN ('Pending','Sending');
                """),
            ("20261230_blind_review_notice_outbox", """
                CREATE TABLE BlindReviewNotices(Id INTEGER PRIMARY KEY AUTOINCREMENT, ExchangeId TEXT NOT NULL, RecipientUserId INTEGER NOT NULL, Ready INTEGER NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', AvailableAtUtc TEXT NOT NULL, UNIQUE(ExchangeId,RecipientUserId));
                CREATE INDEX IX_BlindReviewNotices_Due ON BlindReviewNotices(Status,AvailableAtUtc);
                """),
            ("20261231_blind_risk_alerts", """
                CREATE TABLE BlindRiskAlerts(Id INTEGER PRIMARY KEY AUTOINCREMENT, ExchangeId TEXT NOT NULL, AdminUserId INTEGER NOT NULL, Reason TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', AvailableAtUtc TEXT NOT NULL, UNIQUE(ExchangeId,AdminUserId));
                CREATE INDEX IX_BlindRiskAlerts_Due ON BlindRiskAlerts(Status,AvailableAtUtc,Id);
                """),
            ("20270101_blind_pair_notices", """
                CREATE TABLE BlindPairNotices(Id INTEGER PRIMARY KEY AUTOINCREMENT, ExchangeId TEXT NOT NULL, RecipientUserId INTEGER NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', AvailableAtUtc TEXT NOT NULL, UNIQUE(ExchangeId,RecipientUserId));
                CREATE INDEX IX_BlindPairNotices_Due ON BlindPairNotices(Status,AvailableAtUtc,Id);
                """),
            ("20270102_story_segment_reports", """
                CREATE TABLE StorySegmentReports(Id INTEGER PRIMARY KEY AUTOINCREMENT, BottleId TEXT NOT NULL, Sequence INTEGER NOT NULL, ReporterUserId INTEGER NOT NULL, Reason TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', CreatedAtUtc TEXT NOT NULL, ReviewedBy INTEGER, ReviewedAtUtc TEXT, UNIQUE(BottleId,Sequence,ReporterUserId));
                CREATE INDEX IX_StorySegmentReports_Pending ON StorySegmentReports(Status,BottleId,Id);
                """),
            ("20270105_story_report_review_cycles", """
                ALTER TABLE StorySegmentReports RENAME TO StorySegmentReportsLegacy;
                CREATE TABLE StorySegmentReports(Id INTEGER PRIMARY KEY AUTOINCREMENT, BottleId TEXT NOT NULL, Sequence INTEGER NOT NULL, ReporterUserId INTEGER NOT NULL, Reason TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', CreatedAtUtc TEXT NOT NULL, ReviewedBy INTEGER, ReviewedAtUtc TEXT);
                INSERT INTO StorySegmentReports SELECT * FROM StorySegmentReportsLegacy;
                DROP TABLE StorySegmentReportsLegacy;
                CREATE UNIQUE INDEX IX_StorySegmentReports_Pending ON StorySegmentReports(BottleId,Sequence,ReporterUserId) WHERE Status='Pending';
                CREATE INDEX IX_StorySegmentReports_Bottle_Status ON StorySegmentReports(BottleId,Status);
                """),
            ("20270103_story_author_rate_index", """
                CREATE INDEX IX_StorySegments_Author_Created ON StorySegments(AuthorUserId,CreatedAtUtc) WHERE Sequence>1;
                """),
            ("20270104_blind_own_photo_consent", """
                UPDATE BlindExchanges SET Status='Withdrawn' WHERE Status IN ('WaitingPhotos','Review','Ready','Revealing','Revealed')
                  AND Id IN (SELECT m.ExchangeId FROM BlindExchangeMembers m JOIN BlindExchangeInvites i ON i.UserId=m.UserId
                    WHERE i.ConsentVersion IS NULL OR i.ConsentVersion<>'blind-own-photo-consent-v2');
                DELETE FROM BlindExchangePhotos WHERE ExchangeId IN (SELECT Id FROM BlindExchanges WHERE Status='Withdrawn');
                DELETE FROM BlindExchangeOutbox WHERE ExchangeId IN (SELECT Id FROM BlindExchanges WHERE Status='Withdrawn');
                UPDATE BlindPairNotices SET Status='Cancelled' WHERE Status IN ('Pending','Sending') AND ExchangeId IN (SELECT Id FROM BlindExchanges WHERE Status='Withdrawn');
                UPDATE BlindReviewNotices SET Status='Cancelled' WHERE Status IN ('Pending','Sending') AND ExchangeId IN (SELECT Id FROM BlindExchanges WHERE Status='Withdrawn');
                INSERT INTO BlindExchangeAudit(ExchangeId,ActorUserId,Action,CreatedAtUtc)
                  SELECT m.ExchangeId,m.UserId,'legacy_consent_revoked',strftime('%Y-%m-%dT%H:%M:%f0000+00:00','now')
                  FROM BlindExchangeMembers m JOIN BlindExchanges e ON e.Id=m.ExchangeId
                  WHERE e.Status='Withdrawn' AND EXISTS(SELECT 1 FROM BlindExchangeMembers legacy
                    JOIN BlindExchangeInvites i ON i.UserId=legacy.UserId WHERE legacy.ExchangeId=e.Id
                    AND (i.ConsentVersion IS NULL OR i.ConsentVersion<>'blind-own-photo-consent-v2'));
                UPDATE BlindExchangeInvites SET AcceptedAtUtc=NULL,ConsentVersion=NULL WHERE UserId IN (
                  SELECT m.UserId FROM BlindExchangeMembers m WHERE m.ExchangeId IN (
                    SELECT legacy.ExchangeId FROM BlindExchangeMembers legacy JOIN BlindExchangeInvites i ON i.UserId=legacy.UserId
                    WHERE i.ConsentVersion IS NULL OR i.ConsentVersion<>'blind-own-photo-consent-v2'));
                DELETE FROM BlindExchangeMembers WHERE ExchangeId IN (SELECT m.ExchangeId FROM BlindExchangeMembers m
                  JOIN BlindExchangeInvites i ON i.UserId=m.UserId WHERE i.ConsentVersion IS NULL OR i.ConsentVersion<>'blind-own-photo-consent-v2');
                UPDATE BlindExchangeInvites SET AcceptedAtUtc=NULL,ConsentVersion=NULL WHERE ConsentVersion IS NULL OR ConsentVersion<>'blind-own-photo-consent-v2';
                """),
            ("20270110_feedback_notification_outbox", """
                CREATE TABLE FeedbackNotificationOutbox(Id INTEGER PRIMARY KEY AUTOINCREMENT, AdminUserId INTEGER NOT NULL, FeedbackId INTEGER NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', AvailableAtUtc TEXT NOT NULL, SentAtUtc TEXT);
                CREATE UNIQUE INDEX IX_FeedbackNotification_Active ON FeedbackNotificationOutbox(AdminUserId) WHERE Status IN ('Pending','Sending');
                CREATE INDEX IX_FeedbackNotification_Due ON FeedbackNotificationOutbox(Status,AvailableAtUtc);
                """),
            ("20270112_draft_message_receipts", """
                CREATE TABLE DraftMessageReceipts(UserId INTEGER NOT NULL, MessageId INTEGER NOT NULL,
                  DraftId TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(UserId,MessageId));
                CREATE INDEX IX_DraftMessageReceipts_Created ON DraftMessageReceipts(CreatedAtUtc);
                """),
            ("20270113_feedback_message_receipts", """
                CREATE TABLE FeedbackMessageReceipts(UserId INTEGER NOT NULL, MessageId INTEGER NOT NULL,
                  FeedbackId INTEGER NOT NULL, PRIMARY KEY(UserId,MessageId));
                """),
            ("20270120_photo_message_receipts", """
                CREATE TABLE PhotoMessageReceipts(UserId INTEGER NOT NULL, MessageId INTEGER NOT NULL,
                  BottleId TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(UserId,MessageId));
                CREATE INDEX IX_PhotoMessageReceipts_Created ON PhotoMessageReceipts(CreatedAtUtc);
                """),
            ("20270119_reply_draft_receipts", """
                CREATE TABLE ReplyDraftReceipts(UserId INTEGER NOT NULL, DraftId TEXT NOT NULL,
                  MessageId TEXT NOT NULL, PRIMARY KEY(UserId,DraftId));
                """),
            ("20270118_publish_draft_receipts", """
                CREATE TABLE PublishedDraftReceipts(UserId INTEGER NOT NULL, DraftId TEXT NOT NULL,
                  BottleId TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(UserId,DraftId));
                """),
            ("20270117_cooldown_pickup_receipts", """
                CREATE TABLE CooldownPickupMessageReceipts(UserId INTEGER NOT NULL, MessageId INTEGER NOT NULL,
                  IsNightSea INTEGER NOT NULL, RetryAtUtc TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(UserId,MessageId));
                CREATE INDEX IX_CooldownPickupMessageReceipts_Created ON CooldownPickupMessageReceipts(CreatedAtUtc);
                """),
            ("20270116_empty_pickup_receipts", """
                CREATE TABLE EmptyPickupMessageReceipts(UserId INTEGER NOT NULL, MessageId INTEGER NOT NULL,
                  IsNightSea INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(UserId,MessageId));
                CREATE INDEX IX_EmptyPickupMessageReceipts_Created ON EmptyPickupMessageReceipts(CreatedAtUtc);
                """),
            ("20270115_pickup_message_receipts", """
                CREATE TABLE PickupMessageReceipts(UserId INTEGER NOT NULL, MessageId INTEGER NOT NULL,
                  BottleId TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(UserId,MessageId));
                CREATE INDEX IX_PickupMessageReceipts_Created ON PickupMessageReceipts(CreatedAtUtc);
                """),
            ("20270114_feedback_receipt_cleanup_indexes", """
                CREATE INDEX IX_Feedback_CreatedAtUtc ON Feedback(CreatedAtUtc);
                CREATE INDEX IX_FeedbackMessageReceipts_FeedbackId ON FeedbackMessageReceipts(FeedbackId);
                """),
            ("20270111_blind_invite_revocation", """
                ALTER TABLE BlindExchangeInvites ADD COLUMN RevokedAtUtc TEXT;
                """),
            ("20270117_blind_risk_alert_reason", """
                ALTER TABLE BlindRiskAlerts RENAME TO BlindRiskAlertsLegacy;
                CREATE TABLE BlindRiskAlerts(Id INTEGER PRIMARY KEY AUTOINCREMENT, ExchangeId TEXT NOT NULL, AdminUserId INTEGER NOT NULL, Reason TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending', AvailableAtUtc TEXT NOT NULL, UNIQUE(ExchangeId,AdminUserId,Reason));
                INSERT INTO BlindRiskAlerts SELECT * FROM BlindRiskAlertsLegacy;
                DROP TABLE BlindRiskAlertsLegacy;
                CREATE INDEX IX_BlindRiskAlerts_Due ON BlindRiskAlerts(Status,AvailableAtUtc,Id);
                """),
            ("20270116_web_admin_accounts", """
                CREATE TABLE WebAdminAccounts(Username TEXT PRIMARY KEY COLLATE NOCASE, PasswordHash TEXT NOT NULL,
                  Enabled INTEGER NOT NULL, SecurityStamp TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL);
                """),
            ("20261229_recover_failed_notification_outbox", """
                UPDATE NotificationOutbox SET Status='Pending' WHERE Status='Failed';
                UPDATE StoryCompletionOutbox SET Status='Pending' WHERE Status='Failed';
                """),
            ("20270118_pickup_ring_index", """
                CREATE INDEX IX_Bottles_PickupRing ON Bottles(IsNightSea,IsDeleted,Id);
                """),
            ("20270119_feedback_spacing_index", """
                CREATE INDEX IX_FeedbackNotification_Admin_Status_Time ON FeedbackNotificationOutbox(AdminUserId,Status,SentAtUtc,AvailableAtUtc);
                """),
            ("20270120_legacy_registration_observation", """
                ALTER TABLE UserRegistrations ADD COLUMN IsLegacy INTEGER NOT NULL DEFAULT 0;
                """),
            ("20270121_conversation_risk_alerts", """
                CREATE TABLE ConversationRiskAlerts(Id INTEGER PRIMARY KEY AUTOINCREMENT,ReportId INTEGER NOT NULL,MessageId TEXT NOT NULL,
                  AdminUserId INTEGER NOT NULL,Reason TEXT NOT NULL,Status TEXT NOT NULL DEFAULT 'Pending',
                  CreatedAtUtc TEXT NOT NULL,AvailableAtUtc TEXT NOT NULL,UNIQUE(ReportId,AdminUserId));
                CREATE INDEX IX_ConversationRiskAlerts_Due ON ConversationRiskAlerts(Status,AvailableAtUtc,Id);
                """),
            ("20270122_blind_alert_creation", """
                ALTER TABLE BlindRiskAlerts ADD COLUMN CreatedAtUtc TEXT;
                UPDATE BlindRiskAlerts SET CreatedAtUtc=COALESCE((SELECT MIN(r.CreatedAtUtc) FROM BlindExchangeReports r
                  WHERE r.ExchangeId=BlindRiskAlerts.ExchangeId AND r.Reason=BlindRiskAlerts.Reason),AvailableAtUtc);
                """),
            ("20270123_story_alert_source", """
                ALTER TABLE AdminReportAlertOutbox ADD COLUMN Source TEXT NOT NULL DEFAULT 'bottle';
                DROP INDEX IX_AdminReportAlertOutbox_Active;
                CREATE UNIQUE INDEX IX_AdminReportAlertOutbox_Active ON AdminReportAlertOutbox(ReporterUserId,AdminUserId,BottleId,Reason,Source) WHERE Status IN ('Pending','Sending');
                """),
            ("20270124_legacy_story_alert_source", """
                UPDATE AdminReportAlertOutbox SET Source='story'
                WHERE Source='bottle' AND EXISTS(SELECT 1 FROM StorySegmentReports r
                  WHERE r.BottleId=AdminReportAlertOutbox.BottleId AND r.ReporterUserId=AdminReportAlertOutbox.ReporterUserId
                    AND r.Reason=AdminReportAlertOutbox.Reason AND r.CreatedAtUtc=AdminReportAlertOutbox.CreatedAtUtc);
                UPDATE AdminReportAlertOutbox SET Status='Cancelled' WHERE Source='story' AND Status IN ('Pending','Sending')
                  AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=AdminReportAlertOutbox.BottleId AND r.Status='Pending' AND r.Reason IN ('minor','violence'));
                """),
            ("20270125_legacy_user_blocks", """
                INSERT OR IGNORE INTO Blocks(BlockerUserId,BlockedUserId,BlockedAt)
                SELECT s.UserId,j.value,strftime('%Y-%m-%dT%H:%M:%f0000+00:00','now')
                FROM UserStates s, json_each(CASE WHEN json_valid(s.Json) THEN s.Json ELSE '{}' END,'$.blockedUserIds') j
                WHERE s.UserId>0 AND json_type(CASE WHEN json_valid(s.Json) THEN s.Json ELSE '{}' END,'$.blockedUserIds')='array'
                  AND j.type='integer' AND j.value>0 AND j.value<>s.UserId;
                """),
            ("20270126_night_subscription_receipts", """
                CREATE TABLE NightSubscriptionReceipts(UserId INTEGER NOT NULL, MessageId INTEGER NOT NULL,
                  CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(UserId,MessageId));
                CREATE INDEX IX_NightSubscriptionReceipts_Created ON NightSubscriptionReceipts(CreatedAtUtc);
                """),
            ("20270127_blind_alert_generations", """
                ALTER TABLE BlindRiskAlerts RENAME TO BlindRiskAlertsLegacy;
                CREATE TABLE BlindRiskAlerts(Id INTEGER PRIMARY KEY AUTOINCREMENT, ExchangeId TEXT NOT NULL,
                  AdminUserId INTEGER NOT NULL, Reason TEXT NOT NULL, Status TEXT NOT NULL DEFAULT 'Pending',
                  AvailableAtUtc TEXT NOT NULL, CreatedAtUtc TEXT);
                INSERT INTO BlindRiskAlerts SELECT * FROM BlindRiskAlertsLegacy;
                DROP TABLE BlindRiskAlertsLegacy;
                CREATE INDEX IX_BlindRiskAlerts_Due ON BlindRiskAlerts(Status,AvailableAtUtc,Id);
                CREATE UNIQUE INDEX IX_BlindRiskAlerts_Active ON BlindRiskAlerts(ExchangeId,AdminUserId,Reason)
                  WHERE Status IN ('Pending','Sending');
                """),
            ("20270128_night_age_challenges", """
                CREATE TABLE NightAgeChallenges(UserId INTEGER PRIMARY KEY, Token TEXT NOT NULL, ExpiresAtUtc TEXT NOT NULL);
                """),
            ("20270131_message_report_thread_hold_index", """
                CREATE INDEX IX_MessageReports_Thread_Severe ON MessageReports(ThreadId,Reason)
                  WHERE Status='Pending' AND Reason IN ('minor','violence');
                """),
            ("20270130_blind_review_copy_cleanup", """
                CREATE TABLE BlindReviewCopies(Id INTEGER PRIMARY KEY AUTOINCREMENT, ExchangeId TEXT NOT NULL,
                  UserId INTEGER NOT NULL, ChatId INTEGER NOT NULL, MessageId INTEGER NOT NULL,
                  DeleteAfterUtc TEXT NOT NULL, LeaseUntilUtc TEXT,
                  AvailableAtUtc TEXT NOT NULL, UNIQUE(ChatId,MessageId));
                CREATE INDEX IX_BlindReviewCopies_Due ON BlindReviewCopies(AvailableAtUtc,Id);
                """),
            ("20270129_blind_risk_pair_exclusions", """
                CREATE TABLE BlindRiskPairExclusions(UserLow INTEGER NOT NULL, UserHigh INTEGER NOT NULL,
                  ExchangeId TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(UserLow,UserHigh),
                  CHECK(UserLow<UserHigh));
                INSERT OR IGNORE INTO BlindRiskPairExclusions(UserLow,UserHigh,ExchangeId,CreatedAtUtc)
                  SELECT MIN(a.UserId,b.UserId),MAX(a.UserId,b.UserId),a.ExchangeId,MIN(r.CreatedAtUtc)
                  FROM BlindExchangeMembers a JOIN BlindExchangeMembers b ON b.ExchangeId=a.ExchangeId AND a.UserId<b.UserId
                  JOIN BlindExchangeReports r ON r.ExchangeId=a.ExchangeId GROUP BY a.UserId,b.UserId,a.ExchangeId;
                """),
            ("20270201_rate_limit_retention", """
                CREATE INDEX IX_UserRateLimits_Window ON UserRateLimits(WindowStartedAtUtc);
                """),
            ("20270202_story_participant_list", """
                CREATE INDEX IX_StorySegments_Participant ON StorySegments(AuthorUserId,BottleId);
                """),
            ("20270203_blind_review_challenges", """
                CREATE TABLE BlindReviewChallenges(Token TEXT PRIMARY KEY, AdminId INTEGER NOT NULL,
                  ExchangeId TEXT NOT NULL, UserId INTEGER NOT NULL, ExpiresAtUtc TEXT NOT NULL);
                CREATE INDEX IX_BlindReviewChallenges_Expiry ON BlindReviewChallenges(ExpiresAtUtc);
                """),
            ("20270204_blind_upload_attempts", """
                CREATE TABLE BlindUploadAttempts(Id INTEGER PRIMARY KEY AUTOINCREMENT, ExchangeId TEXT NOT NULL,
                  UserId INTEGER NOT NULL, ReviewerId INTEGER NOT NULL, StartedAtUtc TEXT NOT NULL,
                  UNIQUE(ExchangeId,UserId));
                """),
            ("20270205_product_bottle_event_index", """
                CREATE INDEX IX_ProductEvents_Bottle_Name_Time ON ProductEvents(BottleId,EventName,OccurredAtUtc);
                """),
            ("20270206_product_retention_day_index", """
                CREATE INDEX IX_ProductEvents_User_UtcDay ON ProductEvents(UserId,substr(OccurredAtUtc,1,10),EventName);
                CREATE INDEX IX_UserRegistrations_Legacy_UtcDay ON UserRegistrations(IsLegacy,substr(RegisteredAtUtc,1,10));
                """),
            ("20270207_story_submission_receipts", """
                CREATE TABLE StorySubmissionReceipts(UserId INTEGER NOT NULL, DraftId TEXT NOT NULL,
                  BottleId TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(UserId,DraftId));
                """),
            ("20270208_blind_review_hash_binding", """
                ALTER TABLE BlindReviewChallenges ADD COLUMN PhotoSha256 TEXT;
                DELETE FROM BlindReviewChallenges;
                """),
            ("20270209_bot_update_recovery", """
                CREATE TABLE BotUpdateRecovery(BotId INTEGER NOT NULL, UpdateId INTEGER NOT NULL,
                  OperatorName TEXT NOT NULL, AuthorizedAtUtc TEXT NOT NULL, AppliedAtUtc TEXT,
                  PRIMARY KEY(BotId,UpdateId));
                """),
            ("20270210_draft_receipt_retention", """
                ALTER TABLE ReplyDraftReceipts ADD COLUMN CreatedAtUtc TEXT;
                UPDATE ReplyDraftReceipts SET CreatedAtUtc=(SELECT CreatedAtUtc FROM Messages WHERE Id=MessageId);
                DELETE FROM ReplyDraftReceipts WHERE CreatedAtUtc IS NULL;
                CREATE INDEX IX_ReplyDraftReceipts_Created ON ReplyDraftReceipts(CreatedAtUtc);
                CREATE INDEX IX_PublishedDraftReceipts_Created ON PublishedDraftReceipts(CreatedAtUtc);
                CREATE INDEX IX_StorySubmissionReceipts_Created ON StorySubmissionReceipts(CreatedAtUtc);
                """),
            ("20270211_blind_invite_tokens", """
                ALTER TABLE BlindExchangeInvites ADD COLUMN InviteToken TEXT;
                UPDATE BlindExchangeInvites SET InviteToken=lower(hex(randomblob(16))) WHERE RevokedAtUtc IS NULL;
                """),
            ("20270212_blind_risk_attempts", """
                ALTER TABLE BlindRiskAlerts ADD COLUMN Attempts INTEGER NOT NULL DEFAULT 0;
                """),
            ("20270213_risk_alert_attempts", """
                ALTER TABLE ConversationRiskAlerts ADD COLUMN Attempts INTEGER NOT NULL DEFAULT 0;
                """),
            ("20270214_first_publish_index", """
                CREATE INDEX IX_ProductEvents_FirstPublish ON ProductEvents(UserId,OccurredAtUtc) WHERE EventName='publish';
                """),
            ("20270215_feedback_notice_attempts", """
                ALTER TABLE FeedbackNotificationOutbox ADD COLUMN Attempts INTEGER NOT NULL DEFAULT 0;
                """),
            ("20270216_blind_notice_attempts", """
                ALTER TABLE BlindPairNotices ADD COLUMN Attempts INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE BlindReviewNotices ADD COLUMN Attempts INTEGER NOT NULL DEFAULT 0;
                """),
            ("20270217_notification_open_index", """
                CREATE INDEX IX_ProductEvents_User_Name_Time ON ProductEvents(UserId,EventName,OccurredAtUtc);
                """),
            ("20270218_blind_review_checks", """
                ALTER TABLE BlindReviewChallenges ADD COLUMN Checks INTEGER NOT NULL DEFAULT 0;
                """),
            ("20270219_telegram_delivery_cooldown", """
                CREATE TABLE TelegramDeliveryCooldown (Id INTEGER PRIMARY KEY CHECK(Id=1), UntilUtc TEXT NOT NULL);
                """),
            ("20270220_feedback_notice_per_item", """
                DROP INDEX IX_FeedbackNotification_Active;
                CREATE UNIQUE INDEX IX_FeedbackNotification_Active ON FeedbackNotificationOutbox(AdminUserId,FeedbackId)
                  WHERE Status IN ('Pending','Sending');
                CREATE INDEX IX_FeedbackNotification_Admin_Queue ON FeedbackNotificationOutbox(AdminUserId,Status,Id);
                """),
            ("20270221_referral_rewards", """
                CREATE TABLE ReferralRewards(NewUserId INTEGER PRIMARY KEY, InviterId INTEGER NOT NULL,
                  RewardedAtUtc TEXT NOT NULL, CHECK(NewUserId<>InviterId));
                """),
            ("20270222_favorites", """
                CREATE TABLE BottleFavorites(UserId INTEGER NOT NULL, BottleId TEXT NOT NULL, SavedAtUtc TEXT NOT NULL,
                  PRIMARY KEY(UserId,BottleId));
                CREATE INDEX IX_BottleFavorites_User_Time ON BottleFavorites(UserId,SavedAtUtc DESC);
                """),
            ("20270223_identity_unlock", """
                CREATE TABLE IdentityUnlockConsents(ThreadId TEXT NOT NULL, UserId INTEGER NOT NULL,
                  Username TEXT NOT NULL, ConsentedAtUtc TEXT NOT NULL, PRIMARY KEY(ThreadId,UserId));
                """),
            ("20270224_regional_pool", """
                CREATE TABLE UserRegions(UserId INTEGER PRIMARY KEY, Region TEXT NOT NULL);
                CREATE TABLE BottleRegions(BottleId TEXT PRIMARY KEY, Region TEXT NOT NULL);
                CREATE INDEX IX_BottleRegions_Region ON BottleRegions(Region,BottleId);
                CREATE TRIGGER SnapshotBottleRegion AFTER INSERT ON Bottles WHEN NEW.IsNightSea=0
                BEGIN
                  INSERT INTO BottleRegions(BottleId,Region) SELECT NEW.Id,Region FROM UserRegions WHERE UserId=NEW.AuthorUserId;
                END;
                """),
            ("20270225_referral_codes", """
                CREATE TABLE ReferralCodes(UserId INTEGER PRIMARY KEY, Code TEXT NOT NULL UNIQUE);
                """),
            ("20270226_daily_seeds", """
                CREATE TABLE DailySeeds(SeedDate TEXT PRIMARY KEY, BottleId TEXT NOT NULL UNIQUE, OperatorId INTEGER NOT NULL);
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
        await Execute("UPDATE AdminReportAlertOutbox SET Status='Pending' WHERE Status='Sending' AND AvailableAtUtc <= $now", ct, ("$now", Dt(DateTimeOffset.UtcNow)));
    }

    public async Task RecordBottleEventAsync(long actorUserId, Guid bottleId, string eventType, DateTimeOffset occurredAtUtc, CancellationToken ct)
    {
        if (actorUserId <= 0 || eventType is not ("publish" or "pickup" or "like" or "reply")) throw new ArgumentException("Invalid bottle event.");
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        await RecordBottleEventInTransactionAsync(db, tx, actorUserId, bottleId, eventType, occurredAtUtc, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task RecordBottleEventInTransactionAsync(SqliteConnection db, SqliteTransaction tx, long actorUserId, Guid bottleId, string eventType, DateTimeOffset occurredAtUtc, CancellationToken ct)
    {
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
                if (Convert.ToInt32(await inserted.ExecuteScalarAsync(ct)) == 0) return;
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

    private const string UnblockedLegacyAuthorActivity = """
        NOT EXISTS(SELECT 1 FROM UserStates u WHERE u.UserId IN (e.AuthorUserId,e.ActorUserId) AND NOT user_state_valid(u.Json,u.UserId))
        AND NOT EXISTS(SELECT 1 FROM UserStates u, json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedUserIds') j
          WHERE u.UserId=e.AuthorUserId AND j.value=e.ActorUserId)
        AND NOT EXISTS(SELECT 1 FROM UserStates u, json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedUserIds') j
          WHERE u.UserId=e.ActorUserId AND j.value=e.AuthorUserId)
        """;

    private const string VisibleAuthorActivity = """
        b.IsDeleted=0 AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
        AND NOT (e.EventType='reply' AND e.ActorUserId=e.AuthorUserId)
        AND NOT (e.EventType='reply' AND EXISTS(
          SELECT 1 FROM Threads t JOIN UserStates u ON u.UserId IN (t.AuthorUserId,t.PickerUserId),
            json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedThreadIds') j
          WHERE t.BottleId=e.BottleId AND t.AuthorUserId=e.AuthorUserId
            AND t.PickerUserId=e.ActorUserId AND j.value=t.Id))
        AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
        AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords p WHERE p.BottleId=b.Id AND p.Status<>'Published')
        AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE
          (x.BlockerUserId=e.AuthorUserId AND x.BlockedUserId=e.ActorUserId) OR
          (x.BlockedUserId=e.AuthorUserId AND x.BlockerUserId=e.ActorUserId))
        AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId IN (e.AuthorUserId,e.ActorUserId) AND n.UntilUtc>$now)
        AND (b.IsNightSea=0 OR (SELECT COUNT(*) FROM NightSeaAdultConsents c
          WHERE c.UserId IN (e.AuthorUserId,e.ActorUserId) AND c.ConfirmedAtUtc<=$now)=
          CASE WHEN e.AuthorUserId=e.ActorUserId THEN 1 ELSE 2 END)
        """ + " AND " + UnblockedLegacyAuthorActivity;

    public async Task<IReadOnlyList<BottleTimelineEvent>> ListAuthorTimelineAsync(long authorUserId, int skip, int take, CancellationToken ct)
    {
        var items = new List<BottleTimelineEvent>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT e.BottleId,b.BottleNo,e.EventType,e.ActorAlias,e.OccurredAtUtc FROM BottleEvents e JOIN Bottles b ON b.Id=e.BottleId WHERE e.AuthorUserId=$a AND e.OccurredAtUtc<=$now AND {VisibleAuthorActivity} ORDER BY e.OccurredAtUtc DESC,e.Id DESC LIMIT $take OFFSET $skip";
        Add(cmd, ("$a", authorUserId), ("$now", Dt(_transactionClock?.UtcNow ?? DateTimeOffset.UtcNow)), ("$take", Math.Clamp(take, 1, 50)), ("$skip", Math.Max(0, skip)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new BottleTimelineEvent(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3), ParseDt(reader.GetString(4))));
        return items;
    }

    public async Task<IReadOnlyList<EngagementNotification>> GetDueNotificationsAsync(DateTimeOffset nowUtc, int take, CancellationToken ct)
    {
        var items = new List<EngagementNotification>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,RecipientUserId,NotificationType,BucketStartUtc FROM NotificationOutbox WHERE Status IN ('Pending','Sending') AND AvailableAtUtc <= $now ORDER BY AvailableAtUtc,Id LIMIT $take";
        Add(cmd, ("$now", Dt(nowUtc)), ("$take", Math.Clamp(take, 1, 100)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new EngagementNotification(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), ParseDt(reader.GetString(3))));
        return items;
    }

    public async Task<bool> TryClaimNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await Execute("UPDATE NotificationOutbox SET Status='Failed' WHERE Id=$id AND Status IN ('Pending','Sending') AND AvailableAtUtc<=$now AND Attempts>=5", ct,
            ("$id", notificationId), ("$now", Dt(nowUtc)));
        return await Execute("UPDATE NotificationOutbox SET Status='Sending',Attempts=Attempts+1,AvailableAtUtc=$lease WHERE Id=$id AND Status IN ('Pending','Sending') AND AvailableAtUtc <= $now AND Attempts<5", ct,
            ("$id", notificationId), ("$now", Dt(nowUtc)), ("$lease", Dt(nowUtc.AddMinutes(10)))) > 0;
    }

    public async Task<EngagementSummary> GetEngagementSummaryAsync(long authorUserId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: true);
        async Task<int> Count(string sql, params (string Name, object Value)[] args)
            => await ScalarIntInTransaction(db, tx, sql, ct, args);
        var now = Dt(_transactionClock?.UtcNow ?? DateTimeOffset.UtcNow);
        var held = await Count($"""
            SELECT COUNT(*) FROM BottleEvents e JOIN Bottles b ON b.Id=e.BottleId
            WHERE e.AuthorUserId=$a AND e.EventType IN ('pickup','like') AND b.IsDeleted=0
              AND e.OccurredAtUtc >= $from AND e.OccurredAtUtc < $to AND e.OccurredAtUtc <= $now
              AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE
                (x.BlockerUserId=e.AuthorUserId AND x.BlockedUserId=e.ActorUserId) OR
                (x.BlockedUserId=e.AuthorUserId AND x.BlockerUserId=e.ActorUserId))
              AND {UnblockedLegacyAuthorActivity}
              AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId IN (e.AuthorUserId,e.ActorUserId) AND n.UntilUtc>$now)
              AND (b.IsNightSea=0 OR (SELECT COUNT(*) FROM NightSeaAdultConsents c
                WHERE c.UserId IN (e.AuthorUserId,e.ActorUserId) AND c.ConfirmedAtUtc<=$now)=2)
              AND (EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                OR EXISTS(SELECT 1 FROM PhotoBottleRecords p WHERE p.BottleId=b.Id AND p.Status<>'Published')
                OR EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending'))
            """,
            ("$a", authorUserId), ("$from", Dt(fromUtc)), ("$to", Dt(toUtc)), ("$now", now));
        async Task<int> Visible(string kind) => await Count($"SELECT COUNT(*) FROM BottleEvents e JOIN Bottles b ON b.Id=e.BottleId WHERE e.AuthorUserId=$a AND e.EventType=$kind AND e.OccurredAtUtc >= $from AND e.OccurredAtUtc < $to AND e.OccurredAtUtc <= $now AND {VisibleAuthorActivity}",
            ("$a", authorUserId), ("$kind", kind), ("$from", Dt(fromUtc)), ("$to", Dt(toUtc)), ("$now", now));
        return new(await Visible("pickup"), await Visible("like"), held > 0);
    }

    public async Task CompleteNotificationAsync(long notificationId, DateTimeOffset sentAtUtc, CancellationToken ct)
        => await Execute("UPDATE NotificationOutbox SET Status='Sent',SentAtUtc=$at WHERE Id=$id AND Status='Sending'", ct, ("$at", Dt(sentAtUtc)), ("$id", notificationId));

    public async Task CancelNotificationAsync(long notificationId, CancellationToken ct)
        => await Execute("UPDATE NotificationOutbox SET Status='Cancelled',SentAtUtc=NULL WHERE Id=$id AND Status='Sending'", ct, ("$id", notificationId));

    public async Task RetryNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var attempts = await ScalarInt("SELECT Attempts FROM NotificationOutbox WHERE Id=$id AND Status='Sending'", ct, ("$id", notificationId));
        var delaySeconds = Math.Min(3600, 30 * Math.Pow(2, Math.Max(0, attempts - 1)));
        await Execute("UPDATE NotificationOutbox SET Status=CASE WHEN Attempts>=5 THEN 'Failed' ELSE 'Pending' END,AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct,
            ("$next", Dt(nowUtc.AddSeconds(delaySeconds))), ("$id", notificationId));
    }

    public async Task DeferNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct)
        => await Execute("UPDATE NotificationOutbox SET Status='Pending',Attempts=MAX(0,Attempts-1),AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct,
            ("$next", Dt(nowUtc.AddMinutes(5))), ("$id", notificationId));

    public Task<bool> RegisterUserAsync(long userId, DateTimeOffset registeredAtUtc, int starterPickupQuota, CancellationToken ct)
        => RegisterWithReferralAsync(userId, null, registeredAtUtc, starterPickupQuota, ct);

    public async Task<bool> RegisterWithReferralAsync(long userId, long? inviterId, DateTimeOffset registeredAtUtc, int starterPickupQuota, CancellationToken ct)
    {
        if (userId <= 0 || starterPickupQuota < 0) throw new ArgumentOutOfRangeException(nameof(userId));
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        registeredAtUtc = _transactionClock?.UtcNow ?? registeredAtUtc;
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
        await using (var registration = db.CreateCommand())
        {
            registration.Transaction = (SqliteTransaction)tx;
            registration.CommandText = "INSERT INTO UserRegistrations(UserId,RegisteredAtUtc) VALUES($u,$at)";
            Add(registration, ("$u", userId), ("$at", Dt(registeredAtUtc)));
            await registration.ExecuteNonQueryAsync(ct);
        }
        if (existingState)
        {
            // Legacy accounts have no reliable registration date. Track first observation without granting a new-user bonus.
            await ExecuteInTransactionAsync(db, tx, "UPDATE UserRegistrations SET IsLegacy=1 WHERE UserId=$u", ct, ("$u", userId));
            await tx.CommitAsync(ct);
            return false;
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
        if (inviterId is > 0 && inviterId != userId && await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM UserRegistrations WHERE UserId=$u AND RegisteredAtUtc<=$at
              AND NOT EXISTS(SELECT 1 FROM Bans WHERE UserId=$u AND UntilUtc>$at)
            """, ct, ("$u", inviterId.Value), ("$at", Dt(registeredAtUtc))) == 1)
        {
            var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", inviterId.Value));
            if (TryReadParticipantState(json, inviterId.Value, out var inviter) && inviter is not null)
            {
                inviter.PickupQuota = checked(inviter.PickupQuota + 3);
                state.PickupQuota = checked(state.PickupQuota + 3);
                await ExecuteInTransactionAsync(db, tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
                    ("$u", inviterId.Value), ("$j", JsonSerializer.Serialize(inviter, JsonOptions)));
                await ExecuteInTransactionAsync(db, tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
                    ("$u", userId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
                await ExecuteInTransactionAsync(db, tx, "INSERT INTO ReferralRewards VALUES($new,$inviter,$at)", ct,
                    ("$new", userId), ("$inviter", inviterId.Value), ("$at", Dt(registeredAtUtc)));
            }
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

    public async Task<bool> RecordNotificationTimelineOpenAsync(long userId, string eventName, DateTimeOffset occurredAtUtc, CancellationToken ct)
    {
        if (userId <= 0 || eventName.Length > 40) return false;
        string eligibility;
        object id;
        if (eventName.StartsWith("timeline_n:", StringComparison.Ordinal) &&
            long.TryParse(eventName[11..], out var notificationId) && notificationId > 0 && eventName == $"timeline_n:{notificationId}")
        {
            eligibility = "SELECT SentAtUtc FROM NotificationOutbox WHERE Id=$id AND RecipientUserId=$u AND NotificationType='engagement' AND Status='Sent' AND SentAtUtc<=$at";
            id = notificationId;
        }
        else if (eventName.StartsWith("tr_n:", StringComparison.Ordinal) &&
                 Guid.TryParseExact(eventName[5..], "N", out var messageId) && messageId != Guid.Empty && eventName == $"tr_n:{messageId:N}")
        {
            eligibility = """
                SELECT o.SentAtUtc FROM ConversationMessageOutbox o JOIN Messages m ON m.Id=o.MessageId
                JOIN Threads t ON t.Id=m.ThreadId AND t.AuthorUserId=m.ToUserId
                WHERE m.Id=$id AND m.ToUserId=$u AND o.Status='Sent' AND o.SentAtUtc<=$at AND m.IsDeleted=0
                """;
            id = Id(messageId);
        }
        else return false;

        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var inserted = await ExecuteInTransactionAsync(db, tx, $"""
            INSERT INTO ProductEvents(UserId,EventName,OccurredAtUtc)
            SELECT $u,$event,$at FROM ({eligibility}) eligible
              WHERE NOT EXISTS(SELECT 1 FROM ProductEvents WHERE UserId=$u AND EventName=$event AND OccurredAtUtc>=eligible.SentAtUtc)
            """, ct, ("$u", userId), ("$event", eventName), ("$at", Dt(occurredAtUtc)), ("$id", id));
        await tx.CommitAsync(ct);
        return inserted == 1;
    }

    private const string ActiveProductEvent = "(e.EventName IN ('start','publish','pickup','pickup_empty','night_sea_pool_empty','reply','like','report','block','story_continue','timeline_open_other') OR e.EventName GLOB 'timeline_n:[0-9]*' OR e.EventName GLOB 'tr_n:*')";

    // Restrict candidates by date before checking their earlier publications.
    private const string FirstPublishInWindow = """
        WITH FirstPublish AS (
          SELECT p.UserId,MIN(p.OccurredAtUtc) AS FirstAt FROM ProductEvents p INDEXED BY IX_ProductEvents_Name_Time
          WHERE p.EventName='publish' AND p.OccurredAtUtc >= $from AND p.OccurredAtUtc < $end
            AND NOT EXISTS(SELECT 1 FROM ProductEvents prior INDEXED BY IX_ProductEvents_FirstPublish WHERE prior.EventName='publish'
              AND prior.UserId=p.UserId AND prior.OccurredAtUtc<$from)
            AND NOT EXISTS(SELECT 1 FROM Bottles legacy WHERE legacy.AuthorUserId=p.UserId
              AND legacy.CreatedAt<p.OccurredAtUtc AND NOT EXISTS(
                SELECT 1 FROM ProductEvents recorded WHERE recorded.BottleId=legacy.Id AND recorded.EventName='publish'))
          GROUP BY p.UserId
        )
        """;

    public async Task<AuthorReturnComparison> GetAuthorReturnComparisonAsync(DateOnly rolloutDate, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(nowUtc.UtcDateTime);
        if (rolloutDate > today) throw new ArgumentOutOfRangeException(nameof(rolloutDate));
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: true);
        static DateTimeOffset Midnight(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        async Task<AuthorReturnCohort> Cohort(DateOnly from, DateOnly end)
        {
            var sql = FirstPublishInWindow + """
                SELECT COUNT(*),COALESCE(SUM(CASE WHEN EXISTS(
                  SELECT 1 FROM ProductEvents e WHERE e.UserId=p.UserId AND
                """ + ActiveProductEvent + """
                  AND substr(e.OccurredAtUtc,1,10)=date(substr(p.FirstAt,1,10),'+1 day')
                  AND e.OccurredAtUtc<=$now
                ) THEN 1 ELSE 0 END),0)
                FROM FirstPublish p
                """;
            await using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            Add(cmd, ("$now", Dt(nowUtc)), ("$from", Dt(Midnight(from))), ("$end", Dt(Midnight(end))));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return new(reader.GetInt32(0), reader.GetInt32(1));
        }
        // Exclude pre-rollout authors whose next-day observation overlaps the rollout.
        var before = await Cohort(rolloutDate.AddDays(-31), rolloutDate.AddDays(-1));
        var afterEnd = today.AddDays(-1);
        var afterStart = afterEnd.AddDays(-30) > rolloutDate ? afterEnd.AddDays(-30) : rolloutDate;
        var after = afterEnd > afterStart ? await Cohort(afterStart, afterEnd) : new AuthorReturnCohort(0, 0);
        return new(rolloutDate, before, after);
    }

    public async Task<ProductAnalytics> GetProductAnalyticsAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: true);
        async Task<int> ScalarInt(string sql, CancellationToken token, params (string Name, object Value)[] args)
        {
            await using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            Add(cmd, args);
            return checked(Convert.ToInt32(await cmd.ExecuteScalarAsync(token)));
        }
        var today = nowUtc.UtcDateTime.Date;
        var dayStart = new DateTimeOffset(today, TimeSpan.Zero);
        var weekStart = nowUtc.AddDays(-7);
        const string activeEvent = ActiveProductEvent;
        var dailyActive = await ScalarInt("SELECT COUNT(DISTINCT e.UserId) FROM ProductEvents e WHERE " + activeEvent + " AND e.OccurredAtUtc >= $from AND e.OccurredAtUtc <= $now", ct,
            ("$from", Dt(dayStart)), ("$now", Dt(nowUtc)));
        var registered = await ScalarInt("SELECT COUNT(*) FROM UserRegistrations WHERE IsLegacy=0 AND RegisteredAtUtc<=$now", ct, ("$now", Dt(nowUtc)));
        // SQLite rounds fractional seconds when parsing timestamps. Extract the UTC date first.
        var d1Cohort = await ScalarInt("SELECT COUNT(*) FROM UserRegistrations WHERE IsLegacy=0 AND substr(RegisteredAtUtc,1,10) BETWEEN date($today,'-31 day') AND date($today,'-2 day')", ct, ("$today", Dt(dayStart)));
        var d1Retained = await ScalarInt("SELECT COUNT(*) FROM UserRegistrations r WHERE r.IsLegacy=0 AND substr(r.RegisteredAtUtc,1,10) BETWEEN date($today,'-31 day') AND date($today,'-2 day') AND EXISTS(SELECT 1 FROM ProductEvents e WHERE e.UserId=r.UserId AND substr(e.OccurredAtUtc,1,10)=date(substr(r.RegisteredAtUtc,1,10),'+1 day') AND " + activeEvent + ")", ct, ("$today", Dt(dayStart)));
        var d7Cohort = await ScalarInt("SELECT COUNT(*) FROM UserRegistrations WHERE IsLegacy=0 AND substr(RegisteredAtUtc,1,10) BETWEEN date($today,'-37 day') AND date($today,'-8 day')", ct, ("$today", Dt(dayStart)));
        var d7Retained = await ScalarInt("SELECT COUNT(*) FROM UserRegistrations r WHERE r.IsLegacy=0 AND substr(r.RegisteredAtUtc,1,10) BETWEEN date($today,'-37 day') AND date($today,'-8 day') AND EXISTS(SELECT 1 FROM ProductEvents e WHERE e.UserId=r.UserId AND substr(e.OccurredAtUtc,1,10)=date(substr(r.RegisteredAtUtc,1,10),'+7 day') AND " + activeEvent + ")", ct, ("$today", Dt(dayStart)));
        var activeSevenDays = await ScalarInt("SELECT COUNT(DISTINCT e.UserId) FROM ProductEvents e WHERE " + activeEvent + " AND e.OccurredAtUtc >= $from AND e.OccurredAtUtc <= $now", ct, ("$from", Dt(weekStart)), ("$now", Dt(nowUtc)));
        var pickups = await ScalarInt("SELECT COUNT(*) FROM ProductEvents WHERE EventName='pickup' AND OccurredAtUtc >= $from AND OccurredAtUtc <= $now", ct, ("$from", Dt(weekStart)), ("$now", Dt(nowUtc)));
        var publishes = await ScalarInt("SELECT COUNT(*) FROM ProductEvents WHERE EventName='publish' AND OccurredAtUtc >= $from AND OccurredAtUtc <= $now", ct, ("$from", Dt(weekStart)), ("$now", Dt(nowUtc)));
        var replyCohortStart = dayStart.AddDays(-37);
        var replyCohortEnd = dayStart.AddDays(-7);
        var maturePickups = await ScalarInt("SELECT COUNT(DISTINCT UserId || ':' || BottleId) FROM ProductEvents WHERE EventName='pickup' AND BottleId IS NOT NULL AND OccurredAtUtc >= $from AND OccurredAtUtc < $to", ct,
            ("$from", Dt(replyCohortStart)), ("$to", Dt(replyCohortEnd)));
        var pickupConversions = await ScalarInt("SELECT COUNT(DISTINCT p.UserId || ':' || p.BottleId) FROM ProductEvents p WHERE p.EventName='pickup' AND p.BottleId IS NOT NULL AND p.OccurredAtUtc >= $from AND p.OccurredAtUtc < $to AND EXISTS(SELECT 1 FROM ProductEvents r WHERE r.EventName='reply' AND r.UserId=p.UserId AND r.BottleId=p.BottleId AND r.OccurredAtUtc<=$now AND r.OccurredAtUtc>=p.OccurredAtUtc AND r.OccurredAtUtc<=date(substr(p.OccurredAtUtc,1,10),'+7 days') || substr(p.OccurredAtUtc,11))", ct,
            ("$from", Dt(replyCohortStart)), ("$to", Dt(replyCohortEnd)), ("$now", Dt(nowUtc)));
        const string publishedCohort = """
            WITH Published AS (
                SELECT b.Id, COALESCE((SELECT MIN(e.OccurredAtUtc) FROM ProductEvents e
                    WHERE e.BottleId=b.Id AND e.EventName='publish'), b.CreatedAt) AS PublishedAt
                FROM Bottles b LEFT JOIN PhotoBottleRecords p ON p.BottleId=b.Id
                WHERE p.BottleId IS NULL OR p.Status='Published'
            )
            """;
        var publishedBottles = await ScalarInt(publishedCohort + """
            SELECT COUNT(*) FROM Published WHERE PublishedAt >= $from AND PublishedAt <= $now
            """, ct, ("$from", Dt(weekStart)), ("$now", Dt(nowUtc)));
        var reportedBottles = await ScalarInt(publishedCohort + """
            SELECT COUNT(*) FROM Published p WHERE p.PublishedAt >= $from AND p.PublishedAt <= $now
              AND (EXISTS(SELECT 1 FROM ReportEventsV2 r WHERE r.BottleId=p.Id AND r.ReportedAt <= $now)
                OR EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=p.Id AND r.CreatedAtUtc <= $now))
            """, ct, ("$from", Dt(weekStart)), ("$now", Dt(nowUtc)));
        var notificationWindowStart = dayStart.AddDays(-30);
        var notifiedAuthors = await ScalarInt("""
            SELECT COUNT(*) FROM (
              SELECT RecipientUserId FROM NotificationOutbox WHERE NotificationType='engagement' AND Status='Sent' AND SentAtUtc BETWEEN $from AND $now
              UNION SELECT m.ToUserId FROM ConversationMessageOutbox o JOIN Messages m ON m.Id=o.MessageId
                JOIN Threads t ON t.Id=m.ThreadId AND t.AuthorUserId=m.ToUserId
                WHERE o.Status='Sent' AND o.SentAtUtc BETWEEN $from AND $now
            )
            """, ct, ("$from", Dt(notificationWindowStart)), ("$now", Dt(nowUtc)));
        var timelineOpeners = await ScalarInt("""
            SELECT COUNT(*) FROM (
              SELECT n.RecipientUserId FROM NotificationOutbox n WHERE n.NotificationType='engagement' AND n.Status='Sent'
                AND n.SentAtUtc BETWEEN $from AND $now AND EXISTS(SELECT 1 FROM ProductEvents e WHERE e.UserId=n.RecipientUserId
                  AND e.EventName='timeline_n:' || n.Id AND e.OccurredAtUtc>=n.SentAtUtc AND e.OccurredAtUtc<=$now)
              UNION SELECT m.ToUserId FROM ConversationMessageOutbox o JOIN Messages m ON m.Id=o.MessageId
                JOIN Threads t ON t.Id=m.ThreadId AND t.AuthorUserId=m.ToUserId
                WHERE o.Status='Sent' AND o.SentAtUtc BETWEEN $from AND $now
                  AND EXISTS(SELECT 1 FROM ProductEvents e WHERE e.UserId=m.ToUserId
                    AND e.EventName='tr_n:' || replace(m.Id,'-','') AND e.OccurredAtUtc>=o.SentAtUtc AND e.OccurredAtUtc<=$now)
            )
            """, ct, ("$from", Dt(notificationWindowStart)), ("$now", Dt(nowUtc)));
        var sevenDayBottleActions = await ScalarInt("SELECT COUNT(*) FROM ProductEvents e JOIN Bottles b ON b.Id=e.BottleId WHERE e.EventName IN ('publish','pickup') AND e.OccurredAtUtc >= $from AND e.OccurredAtUtc <= $now", ct, ("$from", Dt(weekStart)), ("$now", Dt(nowUtc)));
        var sevenDayNightActions = await ScalarInt("SELECT COUNT(*) FROM ProductEvents e JOIN Bottles b ON b.Id=e.BottleId WHERE e.EventName IN ('publish','pickup') AND b.IsNightSea=1 AND e.OccurredAtUtc >= $from AND e.OccurredAtUtc <= $now", ct, ("$from", Dt(weekStart)), ("$now", Dt(nowUtc)));
        var sevenDayInteractions = await ScalarInt("""
            SELECT COUNT(*) FROM ProductEvents
            WHERE EventName IN ('publish','pickup','pickup_empty','night_sea_pool_empty','reply','like','report','block','story_continue')
              AND OccurredAtUtc >= $from AND OccurredAtUtc <= $to
            """, ct, ("$from", Dt(nowUtc.AddDays(-7))), ("$to", Dt(nowUtc)));
        var nightWindowInteractions = await ScalarInt("""
            SELECT COUNT(*) FROM ProductEvents
            WHERE EventName IN ('publish','pickup','pickup_empty','night_sea_pool_empty','reply','like','report','block','story_continue')
              AND OccurredAtUtc >= $from AND OccurredAtUtc <= $to
              AND substr(OccurredAtUtc,12,2) >= '15' AND substr(OccurredAtUtc,12,2) < '19'
            """, ct, ("$from", Dt(nowUtc.AddDays(-7))), ("$to", Dt(nowUtc)));
        var nightPickupSuccesses = await ScalarInt("SELECT COUNT(*) FROM ProductEvents e JOIN Bottles b ON b.Id=e.BottleId WHERE e.EventName='pickup' AND b.IsNightSea=1 AND e.OccurredAtUtc >= $from AND e.OccurredAtUtc <= $now", ct, ("$from", Dt(weekStart)), ("$now", Dt(nowUtc)));
        var nightEmptyAttempts = await ScalarInt("SELECT COUNT(*) FROM ProductEvents WHERE EventName='night_sea_pool_empty' AND OccurredAtUtc >= $from AND OccurredAtUtc <= $now", ct, ("$from", Dt(weekStart)), ("$now", Dt(nowUtc)));
        var nightPickupAttempts = nightPickupSuccesses + nightEmptyAttempts;
        var storyCohortEnd = dayStart.AddDays(-7);
        var storyCohortStart = storyCohortEnd.AddDays(-7);
        var storyPickups = await ScalarInt("SELECT COUNT(DISTINCT e.UserId) FROM ProductEvents e JOIN Bottles b ON b.Id=e.BottleId WHERE e.EventName='pickup' AND b.IsStoryBottle=1 AND e.OccurredAtUtc >= $from AND e.OccurredAtUtc < $end", ct, ("$from", Dt(storyCohortStart)), ("$end", Dt(storyCohortEnd)));
        var storyContinuers = await ScalarInt("SELECT COUNT(DISTINCT p.UserId) FROM ProductEvents p JOIN Bottles b ON b.Id=p.BottleId WHERE p.EventName='pickup' AND b.IsStoryBottle=1 AND p.OccurredAtUtc >= $from AND p.OccurredAtUtc < $end AND EXISTS(SELECT 1 FROM ProductEvents c WHERE c.EventName='story_continue' AND c.UserId=p.UserId AND c.BottleId=p.BottleId AND c.OccurredAtUtc>=p.OccurredAtUtc AND c.OccurredAtUtc<=date(substr(p.OccurredAtUtc,1,10),'+7 days') || substr(p.OccurredAtUtc,11) AND c.OccurredAtUtc<=$now)", ct, ("$from", Dt(storyCohortStart)), ("$end", Dt(storyCohortEnd)), ("$now", Dt(nowUtc)));
        var firstPublishAuthors = await ScalarInt(FirstPublishInWindow + "SELECT COUNT(*) FROM FirstPublish", ct,
            ("$from", Dt(dayStart.AddDays(-31))), ("$end", Dt(dayStart.AddDays(-1))));
        var firstPublishReturns = await ScalarInt(FirstPublishInWindow + """
            SELECT COUNT(*) FROM FirstPublish p WHERE EXISTS(SELECT 1 FROM ProductEvents e WHERE e.UserId=p.UserId AND
            """ + activeEvent + """
                AND substr(e.OccurredAtUtc,1,10)=date(substr(p.FirstAt,1,10),'+1 day'))
            """, ct, ("$from", Dt(dayStart.AddDays(-31))), ("$end", Dt(dayStart.AddDays(-1))), ("$now", Dt(nowUtc)));
        return new ProductAnalytics(dailyActive, registered, d1Cohort, d1Retained, d7Cohort, d7Retained,
            activeSevenDays == 0 ? 0 : (double)pickups / activeSevenDays,
            activeSevenDays == 0 ? 0 : (double)publishes / activeSevenDays,
            maturePickups, pickupConversions,
            maturePickups == 0 ? 0 : 100d * pickupConversions / maturePickups,
            publishedBottles == 0 ? 0 : 100d * reportedBottles / publishedBottles,
            notifiedAuthors, timelineOpeners, notifiedAuthors == 0 ? 0 : 100d * timelineOpeners / notifiedAuthors,
            sevenDayBottleActions, sevenDayNightActions, nightPickupAttempts, nightEmptyAttempts,
            sevenDayBottleActions == 0 ? 0 : 100d * sevenDayNightActions / sevenDayBottleActions,
            nightPickupAttempts == 0 ? 0 : 100d * nightEmptyAttempts / nightPickupAttempts,
            storyPickups, storyContinuers, storyPickups == 0 ? 0 : 100d * storyContinuers / storyPickups,
            sevenDayInteractions, nightWindowInteractions, sevenDayInteractions == 0 ? 0 : 100d * nightWindowInteractions / sevenDayInteractions,
            firstPublishAuthors, firstPublishReturns, firstPublishAuthors == 0 ? 0 : 100d * firstPublishReturns / firstPublishAuthors,
            publishedBottles, reportedBottles);
    }

    public async Task<bool> BottleNoExistsAsync(string bottleNo, CancellationToken ct)
        => await ScalarLong("SELECT COUNT(*) FROM Bottles WHERE BottleNo=$v", ct, ("$v", bottleNo)) > 0;

    public async Task AddAsync(Bottle bottle, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        await using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO Bottles(Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,DeletedAt,IsNightSea,IsStoryBottle) VALUES($id,$no,$author,$content,$created,0,NULL,$night,$story)";
            Add(cmd, ("$id", Id(bottle.Id)), ("$no", bottle.BottleNo), ("$author", bottle.AuthorUserId), ("$content", bottle.Content), ("$created", Dt(bottle.CreatedAt)), ("$night", bottle.IsNightSea ? 1 : 0), ("$story", bottle.IsStoryBottle ? 1 : 0));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (bottle.IsStoryBottle)
        {
            await using var story = db.CreateCommand();
            story.Transaction = tx;
            story.CommandText = "INSERT INTO StoryBottles(BottleId,AuthorUserId,SegmentCount,LastSegmentAtUtc,IsClosed) VALUES($b,$a,1,$t,0); INSERT INTO StorySegments(BottleId,Sequence,AuthorUserId,Content,CreatedAtUtc) VALUES($b,1,$a,$content,$t)";
            Add(story, ("$b", Id(bottle.Id)), ("$a", bottle.AuthorUserId), ("$content", bottle.Content), ("$t", Dt(bottle.CreatedAt)));
            await story.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<Bottle?> FindPublishedDraftAsync(long userId, Guid draftId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT b.Id,b.BottleNo,b.AuthorUserId,b.Content,b.CreatedAt,b.IsNightSea,b.IsStoryBottle
            FROM PublishedDraftReceipts r JOIN Bottles b ON b.Id=r.BottleId
            WHERE r.UserId=$u AND r.DraftId=$d AND b.AuthorUserId=$u
            """;
        Add(cmd, ("$u", userId), ("$d", Id(draftId)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new Bottle { Id=Guid.Parse(reader.GetString(0)), BottleNo=reader.GetString(1), AuthorUserId=reader.GetInt64(2),
            Content=reader.GetString(3), CreatedAt=ParseDt(reader.GetString(4)), IsNightSea=reader.GetInt64(5)!=0, IsStoryBottle=reader.GetInt64(6)!=0 };
    }

    public async Task<int> PublishBottleAsync(Bottle bottle, DateTimeOffset publishedAtUtc, TimeSpan cooldown, CancellationToken ct, Guid? expectedDraftId = null)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null)
        {
            publishedAtUtc = _transactionClock.UtcNow;
            bottle = WithCreatedAt(bottle, publishedAtUtc);
        }
        if (expectedDraftId is { } priorDraft && await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM PublishedDraftReceipts WHERE UserId=$u AND DraftId=$d", ct,
            ("$u", bottle.AuthorUserId), ("$d", Id(priorDraft))) != 0)
        {
            var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", bottle.AuthorUserId));
            return json is null ? 0 : JsonSerializer.Deserialize<UserState>(json, JsonOptions)!.PickupQuota;
        }
        string? stateJson;
        await using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT Json FROM UserStates WHERE UserId=$u";
            read.Parameters.AddWithValue("$u", bottle.AuthorUserId);
            stateJson = await read.ExecuteScalarAsync(ct) as string;
        }

        if (!TryReadParticipantState(stateJson, bottle.AuthorUserId, out var savedState))
            throw new InvalidOperationException("用户状态无法核实，请联系管理员。");
        var state = savedState ?? new UserState { UserId = bottle.AuthorUserId };
        if (!state.IsComposing || state.IsReplying || state.IsProvidingFeedback || state.IsContinuingStory)
            throw new InvalidOperationException("你还没有开始编辑瓶子。请先点击“开始发一个瓶子”。");
        if (expectedDraftId is { } expected && (expected == Guid.Empty || state.ComposeDraftId != expected))
            throw new InvalidOperationException("此按钮属于之前的草稿，请使用当前草稿的按钮。");
        if (!string.Equals(state.Draft?.Trim(), bottle.Content, StringComparison.Ordinal))
            throw new InvalidOperationException("草稿内容刚刚发生变化，请重新发布。");
        if (state.IsStoryDraft != bottle.IsStoryBottle || state.IsNightSeaDraft != bottle.IsNightSea)
            throw new InvalidOperationException("草稿类型刚刚发生变化，请重新发布。");
        await EnsurePublishEligibilityAsync(db, tx, bottle, publishedAtUtc, ct);
        if (state.LastPublishAtUtc is { } last && publishedAtUtc - last < cooldown)
            throw new InvalidOperationException($"发布太频繁了，请 {Math.Ceiling((cooldown - (publishedAtUtc - last)).TotalSeconds)} 秒后再试。");

        await using (var add = db.CreateCommand())
        {
            add.Transaction = tx;
            add.CommandText = "INSERT INTO Bottles(Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,DeletedAt,IsNightSea,IsStoryBottle) VALUES($id,$no,$author,$content,$created,0,NULL,$night,$story)";
            Add(add, ("$id", Id(bottle.Id)), ("$no", bottle.BottleNo), ("$author", bottle.AuthorUserId), ("$content", bottle.Content), ("$created", Dt(bottle.CreatedAt)), ("$night", bottle.IsNightSea ? 1 : 0), ("$story", bottle.IsStoryBottle ? 1 : 0));
            await add.ExecuteNonQueryAsync(ct);
        }

        if (bottle.IsStoryBottle)
        {
            await using var story = db.CreateCommand();
            story.Transaction = tx;
            story.CommandText = "INSERT INTO StoryBottles(BottleId,AuthorUserId,SegmentCount,LastSegmentAtUtc,IsClosed) VALUES($b,$a,1,$t,0); INSERT INTO StorySegments(BottleId,Sequence,AuthorUserId,Content,CreatedAtUtc) VALUES($b,1,$a,$content,$t)";
            Add(story, ("$b", Id(bottle.Id)), ("$a", bottle.AuthorUserId), ("$content", bottle.Content), ("$t", Dt(bottle.CreatedAt)));
            await story.ExecuteNonQueryAsync(ct);
        }

        if (bottle.IsNightSea && NightSeaPolicy.IsOpen(publishedAtUtc) &&
            await GrantNightRewardInTransactionAsync(db, tx, bottle.AuthorUserId, NightSeaPolicy.CycleDate(publishedAtUtc), publishedAtUtc, ct))
            state.PickupQuota++;
        state.PickupQuota++;
        if (expectedDraftId is { } publishedDraft)
            await ExecuteInTransactionAsync(db, tx, "INSERT INTO PublishedDraftReceipts(UserId,DraftId,BottleId,CreatedAtUtc) VALUES($u,$d,$b,$at)", ct,
                ("$u", bottle.AuthorUserId), ("$d", Id(publishedDraft)), ("$b", Id(bottle.Id)), ("$at", Dt(publishedAtUtc)));
        state.IsComposing = false;
        state.ComposeDraftId = null;
        state.Draft = "";
        state.IsNightSeaDraft = false;
        state.IsStoryDraft = false;
        state.LastPublishAtUtc = publishedAtUtc;
        await using (var save = db.CreateCommand())
        {
            save.Transaction = tx;
            save.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
            Add(save, ("$u", bottle.AuthorUserId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
            await save.ExecuteNonQueryAsync(ct);
        }
        await RecordBottleEventInTransactionAsync(db, tx, bottle.AuthorUserId, bottle.Id, "publish", publishedAtUtc, ct);
        await tx.CommitAsync(ct);
        return state.PickupQuota;
    }

    async Task<Bottle?> IBottleRepository.GetByIdAsync(Guid bottleId, CancellationToken ct) => await FindBottle("Id", Id(bottleId), ct);
    public async Task<bool> IsAvailableForConversationAsync(Guid bottleId, CancellationToken ct)
        => await ScalarInt("""
            SELECT COUNT(*) FROM Bottles b WHERE b.Id=$b AND b.IsDeleted=0
            AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
            AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords p WHERE p.BottleId=b.Id AND p.Status<>'Published')
            AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
            """, ct, ("$b", Id(bottleId))) != 0;
    public async Task<Bottle?> GetByNoAsync(string bottleNo, CancellationToken ct) => await FindBottle("BottleNo", bottleNo, ct);

    private async Task<Bottle?> FindBottle(string column, string value, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,DeletedAt,(SELECT ImageFileId FROM PhotoBottleRecords p WHERE p.BottleId=Bottles.Id),IsNightSea,IsStoryBottle FROM Bottles WHERE {column}=$v";
        cmd.Parameters.AddWithValue("$v", value);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new Bottle { Id = Guid.Parse(r.GetString(0)), BottleNo = r.GetString(1), AuthorUserId = r.GetInt64(2), Content = r.GetString(3), CreatedAt = ParseDt(r.GetString(4)), IsDeleted = r.GetInt64(5) != 0, DeletedAt = r.IsDBNull(6) ? null : ParseDt(r.GetString(6)), ImageFileId = r.IsDBNull(7) ? null : r.GetString(7), IsNightSea = r.GetInt64(8) != 0, IsStoryBottle = r.GetInt64(9) != 0 };
    }

    public async Task<IReadOnlyList<Bottle>> ListByAuthorAsync(long authorUserId, int skip, int take, CancellationToken ct, bool includeNightSea = true)
    {
        var result = new List<Bottle>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,BottleNo,AuthorUserId,Content,CreatedAt,IsNightSea,IsStoryBottle FROM Bottles WHERE AuthorUserId=$u AND IsDeleted=0 AND (IsNightSea=0 OR $night=1) ORDER BY CreatedAt DESC,Id LIMIT $take OFFSET $skip";
        Add(cmd, ("$u", authorUserId), ("$take", take), ("$skip", skip), ("$night", includeNightSea ? 1 : 0));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add(new Bottle { Id=Guid.Parse(r.GetString(0)), BottleNo=r.GetString(1), AuthorUserId=r.GetInt64(2), Content=r.GetString(3), CreatedAt=ParseDt(r.GetString(4)), IsDeleted=false, DeletedAt=null, IsNightSea=r.GetInt64(5) != 0, IsStoryBottle=r.GetInt64(6) != 0 });
        return result;
    }

    public async Task<bool> DeleteByIdAsync(Guid bottleId, long authorUserId, DateTimeOffset deletedAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var changed = await ExecuteInTransactionAsync(db, tx,
            "UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE Id=$id AND AuthorUserId=$u AND IsDeleted=0",
            ct, ("$d", Dt(deletedAtUtc)), ("$id", Id(bottleId)), ("$u", authorUserId));
        if (changed != 1) return false;
        await CancelBottleAlertsInTransactionAsync(db, tx, Id(bottleId), ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private const string NightAuthorEligible = "(b.IsNightSea=0 OR EXISTS(SELECT 1 FROM NightSeaAdultConsents c WHERE c.UserId=b.AuthorUserId AND c.ConfirmedAtUtc<=$now))";

    public async Task<IReadOnlyList<Bottle>> ListEligibleForPickupAsync(DateTimeOffset nowUtc, DateTimeOffset expireBeforeUtc, bool nightSea, CancellationToken ct)
    {
        var result = new List<Bottle>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT b.Id,b.BottleNo,b.AuthorUserId,b.Content,b.CreatedAt,(SELECT ImageFileId FROM PhotoBottleRecords p WHERE p.BottleId=b.Id),b.IsStoryBottle FROM Bottles b WHERE b.IsDeleted=0 AND b.IsNightSea=$night AND (b.CreatedAt >= $expire OR EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=b.Id AND s.IsClosed=0 AND s.LastSegmentAtUtc>$storyCutoff)) AND b.CreatedAt <= $now AND {NightAuthorEligible} AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id) AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending') AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords p WHERE p.BottleId=b.Id AND p.Status<>'Published') AND NOT EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=b.Id AND (s.IsClosed=1 OR s.LastSegmentAtUtc<=$storyCutoff))";
        Add(cmd, ("$expire", Dt(expireBeforeUtc)), ("$now", Dt(nowUtc)), ("$night", nightSea ? 1 : 0));
        cmd.Parameters.AddWithValue("$storyCutoff", Dt(nowUtc.AddDays(-7)));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add(new Bottle { Id=Guid.Parse(r.GetString(0)), BottleNo=r.GetString(1), AuthorUserId=r.GetInt64(2), Content=r.GetString(3), CreatedAt=ParseDt(r.GetString(4)), ImageFileId=r.IsDBNull(5) ? null : r.GetString(5), IsNightSea=nightSea, IsStoryBottle=r.GetInt64(6) != 0 });
        return result;
    }

    public async Task<bool> CanDeliverPickupAsync(long userId, Guid bottleId, bool nightSea, DateTimeOffset nowUtc, DateTimeOffset expireBeforeUtc, CancellationToken ct)
    {
        if (userId <= 0 || bottleId == Guid.Empty) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: true);
        if (_transactionClock is not null)
        {
            var lifetime = nowUtc - expireBeforeUtc;
            nowUtc = _transactionClock.UtcNow;
            expireBeforeUtc = nowUtc - lifetime;
        }
        if (nightSea && !NightSeaPolicy.IsOpen(nowUtc)) return false;
        var eligible = await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM Bottles b JOIN Pickups p ON p.BottleId=b.Id AND p.PickerUserId=$u
            WHERE b.Id=$b AND b.IsDeleted=0 AND b.IsNightSea=$night AND b.CreatedAt<=$now
              AND (b.CreatedAt >= $expire OR EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=b.Id AND s.IsClosed=0 AND s.LastSegmentAtUtc>$cutoff))
              AND NOT EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=b.Id AND (s.IsClosed=1 OR s.LastSegmentAtUtc<=$cutoff))
              AND (b.IsNightSea=0 OR (SELECT COUNT(*) FROM NightSeaAdultConsents c WHERE c.UserId IN ($u,b.AuthorUserId) AND c.ConfirmedAtUtc<=$now)=2)
              AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
              AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
              AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords f WHERE f.BottleId=b.Id AND f.Status<>'Published')
              AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UntilUtc>$now AND (n.UserId IN ($u,b.AuthorUserId)
                OR EXISTS(SELECT 1 FROM StorySegments s WHERE s.BottleId=b.Id AND s.AuthorUserId=n.UserId)))
              AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE
                (x.BlockerUserId=$u AND (x.BlockedUserId=b.AuthorUserId OR EXISTS(SELECT 1 FROM StorySegments s WHERE s.BottleId=b.Id AND s.AuthorUserId=x.BlockedUserId))) OR
                (x.BlockedUserId=$u AND (x.BlockerUserId=b.AuthorUserId OR EXISTS(SELECT 1 FROM StorySegments s WHERE s.BottleId=b.Id AND s.AuthorUserId=x.BlockerUserId))))
              AND NOT EXISTS(SELECT 1 FROM UserStates u WHERE NOT user_state_valid(u.Json,u.UserId) AND u.UserId IN
                (SELECT $u UNION SELECT b.AuthorUserId UNION SELECT s.AuthorUserId FROM StorySegments s WHERE s.BottleId=b.Id))
            """, ct, ("$u", userId), ("$b", Id(bottleId)), ("$night", nightSea ? 1 : 0), ("$now", Dt(nowUtc)),
            ("$expire", Dt(expireBeforeUtc)), ("$cutoff", Dt(nowUtc.AddDays(-7))));
        if (eligible != 1) return false;
        var reverseBlock = await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM UserStates u, json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedUserIds') j
            WHERE u.UserId IN (SELECT AuthorUserId FROM Bottles WHERE Id=$b
              UNION SELECT AuthorUserId FROM StorySegments WHERE BottleId=$b) AND j.type='integer' AND j.value=$u
            """, ct, ("$u", userId), ("$b", Id(bottleId)));
        if (reverseBlock != 0) return false;
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        if (!TryReadParticipantState(json, userId, out var state)) return false;
        if (state?.BlockedUserIds is { Count: > 0 })
        {
            var blocked = await ScalarIntInTransaction(db, tx, """
                SELECT COUNT(*) FROM Bottles b WHERE b.Id=$b AND (b.AuthorUserId IN (SELECT value FROM json_each($ids))
                  OR EXISTS(SELECT 1 FROM StorySegments s WHERE s.BottleId=b.Id AND s.AuthorUserId IN (SELECT value FROM json_each($ids))))
                """, ct, ("$b", Id(bottleId)), ("$ids", JsonSerializer.Serialize(state.BlockedUserIds)));
            if (blocked != 0) return false;
        }
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<AtomicPickupOutcome> TryPickupAsync(long userId, DateTimeOffset nowUtc, DateTimeOffset expireBeforeUtc, int maxPickupCount, bool nightSea, CancellationToken ct, int? messageId = null)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null)
        {
            var lifetime = nowUtc - expireBeforeUtc;
            nowUtc = _transactionClock.UtcNow;
            expireBeforeUtc = nowUtc - lifetime;
        }
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Bans WHERE UserId=$u AND UntilUtc>$at", ct, ("$u", userId), ("$at", Dt(nowUtc))) != 0)
            return new AtomicPickupOutcome(AtomicPickupFailure.Banned, null, 0, 0, 0, TimeSpan.Zero);
        if (nightSea && (!NightSeaPolicy.IsOpen(nowUtc) ||
            await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM NightSeaAdultConsents WHERE UserId=$u AND ConfirmedAtUtc<=$at", ct,
                ("$u", userId), ("$at", Dt(nowUtc))) == 0))
            return new AtomicPickupOutcome(AtomicPickupFailure.NightAccessDenied, null, 0, 0, 0, TimeSpan.Zero);

        string? stateJson;
        await using (var readState = db.CreateCommand())
        {
            readState.Transaction = tx;
            readState.CommandText = "SELECT Json FROM UserStates WHERE UserId=$u";
            readState.Parameters.AddWithValue("$u", userId);
            stateJson = await readState.ExecuteScalarAsync(ct) as string;
        }
        if (!TryReadParticipantState(stateJson, userId, out var savedState))
            throw new InvalidOperationException("用户状态无法核实，请联系管理员。");
        var state = savedState ?? new UserState { UserId = userId };

        if (messageId is { } incoming)
        {
            if (incoming <= 0) throw new InvalidOperationException("消息编号无效。");
            var retryAt = await ScalarTextInTransaction(db, tx, """
                SELECT RetryAtUtc FROM CooldownPickupMessageReceipts WHERE UserId=$u AND MessageId=$m AND IsNightSea=$night
                """, ct, ("$u", userId), ("$m", incoming), ("$night", nightSea ? 1 : 0));
            if (retryAt is not null)
            {
                var remaining = ParseDt(retryAt) - nowUtc;
                return new AtomicPickupOutcome(AtomicPickupFailure.Cooldown, null, 0, state.PickupQuota, 0,
                    remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1));
            }
            var empty = await ScalarIntInTransaction(db, tx, """
                SELECT COUNT(*) FROM EmptyPickupMessageReceipts WHERE UserId=$u AND MessageId=$m AND IsNightSea=$night
                """, ct, ("$u", userId), ("$m", incoming), ("$night", nightSea ? 1 : 0));
            if (empty != 0)
                return new AtomicPickupOutcome(AtomicPickupFailure.NoEligibleBottle, null, 0, state.PickupQuota, 0, TimeSpan.Zero);
            var previous = await ScalarTextInTransaction(db, tx,
                "SELECT BottleId FROM PickupMessageReceipts WHERE UserId=$u AND MessageId=$m", ct, ("$u", userId), ("$m", incoming));
            if (previous is not null)
            {
                Bottle? replay = null;
                await using (var find = db.CreateCommand())
                {
                    find.Transaction = tx;
                    find.CommandText = $"""
                        SELECT b.Id,b.BottleNo,b.AuthorUserId,b.Content,b.CreatedAt,
                          (SELECT ImageFileId FROM PhotoBottleRecords p WHERE p.BottleId=b.Id),b.IsStoryBottle
                        FROM Bottles b JOIN Pickups p ON p.BottleId=b.Id AND p.PickerUserId=$u
                        WHERE b.Id=$b AND b.IsDeleted=0 AND b.IsNightSea=$night
                          AND {NightAuthorEligible}
                          AND (b.CreatedAt >= $expire OR EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=b.Id AND s.IsClosed=0 AND s.LastSegmentAtUtc>$storyCutoff))
                          AND NOT EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=b.Id AND (s.IsClosed=1 OR s.LastSegmentAtUtc<=$storyCutoff))
                          AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                          AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
                          AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords f WHERE f.BottleId=b.Id AND f.Status<>'Published')
                          AND b.AuthorUserId NOT IN (SELECT value FROM json_each($legacyBlocked))
                          AND NOT EXISTS(SELECT 1 FROM StorySegments s WHERE s.BottleId=b.Id AND s.AuthorUserId IN (SELECT value FROM json_each($legacyBlocked)))
                          AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE (x.BlockerUserId=$u AND x.BlockedUserId=b.AuthorUserId) OR (x.BlockerUserId=b.AuthorUserId AND x.BlockedUserId=$u))
                          AND NOT EXISTS(SELECT 1 FROM UserStates u,
                            json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE 'null' END,'$.blockedUserIds') j
                            WHERE u.UserId IN (SELECT b.AuthorUserId UNION SELECT AuthorUserId FROM StorySegments WHERE BottleId=b.Id)
                              AND j.type='integer' AND j.value=$u)
                          AND NOT EXISTS(SELECT 1 FROM StorySegments s JOIN Blocks x ON (x.BlockerUserId=$u AND x.BlockedUserId=s.AuthorUserId) OR (x.BlockedUserId=$u AND x.BlockerUserId=s.AuthorUserId) WHERE s.BottleId=b.Id)
                          AND NOT EXISTS(SELECT 1 FROM StorySegments s JOIN Bans n ON n.UserId=s.AuthorUserId WHERE s.BottleId=b.Id AND n.UntilUtc>$now)
                          AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId=b.AuthorUserId AND n.UntilUtc>$now)
                          AND NOT EXISTS(SELECT 1 FROM UserStates u WHERE NOT user_state_valid(u.Json,u.UserId) AND u.UserId IN
                            (SELECT b.AuthorUserId UNION SELECT s.AuthorUserId FROM StorySegments s WHERE s.BottleId=b.Id))
                        """;
                    Add(find, ("$u", userId), ("$b", previous), ("$night", nightSea ? 1 : 0), ("$now", Dt(nowUtc)),
                        ("$expire", Dt(expireBeforeUtc)), ("$storyCutoff", Dt(nowUtc.AddDays(-7))),
                        ("$legacyBlocked", JsonSerializer.Serialize(state.BlockedUserIds, JsonOptions)));
                    await using var reader = await find.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                        replay = new Bottle { Id = Guid.Parse(reader.GetString(0)), BottleNo = reader.GetString(1), AuthorUserId = reader.GetInt64(2),
                            Content = reader.GetString(3), CreatedAt = ParseDt(reader.GetString(4)), ImageFileId = reader.IsDBNull(5) ? null : reader.GetString(5),
                            IsNightSea = nightSea, IsStoryBottle = reader.GetInt64(6) != 0 };
                }
                if (replay is null) return new AtomicPickupOutcome(AtomicPickupFailure.ReplayUnavailable, null, 0, state.PickupQuota, 0, TimeSpan.Zero);
                var count = await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Pickups WHERE BottleId=$b", ct, ("$b", previous));
                var likes = await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Likes WHERE BottleId=$b", ct, ("$b", previous));
                return new AtomicPickupOutcome(AtomicPickupFailure.None, replay, count, state.PickupQuota, likes, TimeSpan.Zero);
            }
        }

        var rewardGranted = false;
        if (nightSea)
        {
            rewardGranted = await GrantNightRewardInTransactionAsync(db, tx, userId, NightSeaPolicy.CycleDate(nowUtc), nowUtc, ct);
            if (rewardGranted) state.PickupQuota++;
        }
        if (state.PickupQuota <= 0)
            return new AtomicPickupOutcome(AtomicPickupFailure.NoQuota, null, 0, state.PickupQuota, 0, TimeSpan.Zero);
        if (state.LastPickupAtUtc is { } last && nowUtc - last < TimeSpan.FromMinutes(1))
        {
            if (messageId is { } cooldownMessage)
                await ExecuteInTransactionAsync(db, tx, """
                    INSERT INTO CooldownPickupMessageReceipts(UserId,MessageId,IsNightSea,RetryAtUtc,CreatedAtUtc)
                    VALUES($u,$m,$night,$retry,$at)
                    """, ct, ("$u", userId), ("$m", cooldownMessage), ("$night", nightSea ? 1 : 0),
                    ("$retry", Dt(last.AddMinutes(1))), ("$at", Dt(nowUtc)));
            if (rewardGranted)
            {
                await ExecuteInTransactionAsync(db, tx, "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json", ct,
                    ("$u", userId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
            }
            await tx.CommitAsync(ct);
            return new AtomicPickupOutcome(AtomicPickupFailure.Cooldown, null, 0, state.PickupQuota, 0, TimeSpan.FromMinutes(1) - (nowUtc - last), rewardGranted);
        }

        var blockedSql = " " + """
            AND b.AuthorUserId NOT IN (SELECT value FROM json_each($legacyBlocked))
            AND NOT EXISTS(SELECT 1 FROM UserStates u WHERE NOT user_state_valid(u.Json,u.UserId) AND u.UserId IN
              (SELECT b.AuthorUserId UNION SELECT s.AuthorUserId FROM StorySegments s WHERE s.BottleId=b.Id))
            AND NOT EXISTS(SELECT 1 FROM StorySegments s WHERE s.BottleId=b.Id
              AND s.AuthorUserId IN (SELECT value FROM json_each($legacyBlocked)))
            AND NOT EXISTS(SELECT 1 FROM UserStates u,
              json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedUserIds') j
              WHERE u.UserId IN (SELECT b.AuthorUserId UNION SELECT AuthorUserId FROM StorySegments WHERE BottleId=b.Id)
                AND j.type='integer' AND j.value=$user)
            AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE
              (x.BlockerUserId=b.AuthorUserId AND x.BlockedUserId=$user)
              OR (x.BlockerUserId=$user AND x.BlockedUserId=b.AuthorUserId))
            AND NOT EXISTS(
                SELECT 1 FROM StorySegments s JOIN Blocks x
                  ON (x.BlockerUserId=$user AND x.BlockedUserId=s.AuthorUserId)
                  OR (x.BlockedUserId=$user AND x.BlockerUserId=s.AuthorUserId)
                WHERE s.BottleId=b.Id)
            AND NOT EXISTS(SELECT 1 FROM StorySegments s JOIN Bans n ON n.UserId=s.AuthorUserId
              WHERE s.BottleId=b.Id AND n.UntilUtc>$now)
            """;
        Bottle? bottle;
        await using (var pick = db.CreateCommand())
        {
            pick.Transaction = tx;
            var selectionSql = $"""
                SELECT b.Id,b.BottleNo,b.AuthorUserId,b.Content,b.CreatedAt,
                  (SELECT ImageFileId FROM PhotoBottleRecords z WHERE z.BottleId=b.Id),b.IsStoryBottle
                FROM Bottles b INDEXED BY IX_Bottles_PickupRing WHERE b.IsDeleted=0 AND b.IsNightSea=$night
                  AND {NightAuthorEligible}
                  AND (b.CreatedAt >= $expire OR EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=b.Id AND s.IsClosed=0 AND s.LastSegmentAtUtc>$storyCutoff))
                  AND b.CreatedAt <= $now AND b.AuthorUserId<>$user
                  AND ($regional=0 OR EXISTS(SELECT 1 FROM BottleRegions r WHERE r.BottleId=b.Id AND r.Region=$region))
                  AND NOT EXISTS(SELECT 1 FROM Pickups p WHERE p.PickerUserId=$user AND p.BottleId=b.Id)
                  AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE x.BlockerUserId=$user AND x.BlockedUserId=b.AuthorUserId)
                  AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                  AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
                  AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords z WHERE z.BottleId=b.Id AND z.Status<>'Published')
                  AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId=b.AuthorUserId AND n.UntilUtc>$now)
                  AND NOT EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=b.Id AND (s.IsClosed=1 OR s.LastSegmentAtUtc<=$storyCutoff))
                  AND (b.IsStoryBottle=1 OR (SELECT COUNT(*) FROM Pickups p WHERE p.BottleId=b.Id)<$max)
                  {blockedSql} AND b.Id __comparison__ $pivot ORDER BY b.Id LIMIT 1
                """;
            Add(pick, ("$expire", Dt(expireBeforeUtc)), ("$now", Dt(nowUtc)), ("$user", userId), ("$max", maxPickupCount), ("$night", nightSea ? 1 : 0),
                ("$legacyBlocked", JsonSerializer.Serialize(state.BlockedUserIds, JsonOptions)), ("$storyCutoff", Dt(nowUtc.AddDays(-7))),
                ("$pivot", Id(Guid.NewGuid())));
            bottle = null;
            var region = nightSea ? null : await ScalarTextInTransaction(db, tx, "SELECT Region FROM UserRegions WHERE UserId=$u", ct, ("$u", userId));
            pick.Parameters.AddWithValue("$region", (object?)region ?? DBNull.Value);
            pick.Parameters.AddWithValue("$regional", 0);
            // Prefer the selected region, then fall back to the national pool. Each pass wraps the UUID ring.
            foreach (var regional in region is null ? new[] { 0 } : new[] { 1, 0 })
            {
                pick.Parameters["$regional"].Value = regional;
                foreach (var comparison in new[] { ">=", "<" })
                {
                    pick.CommandText = selectionSql.Replace("__comparison__", comparison, StringComparison.Ordinal);
                    await using var reader = await pick.ExecuteReaderAsync(ct);
                    if (!await reader.ReadAsync(ct)) continue;
                    bottle = new Bottle { Id = Guid.Parse(reader.GetString(0)), BottleNo = reader.GetString(1), AuthorUserId = reader.GetInt64(2), Content = reader.GetString(3), CreatedAt = ParseDt(reader.GetString(4)), ImageFileId = reader.IsDBNull(5) ? null : reader.GetString(5), IsNightSea = nightSea, IsStoryBottle = reader.GetInt64(6) != 0 };
                    break;
                }
                if (bottle is not null) break;
            }
        }

        if (bottle is null)
        {
            if (messageId is { } emptyMessage)
                await ExecuteInTransactionAsync(db, tx,
                    "INSERT INTO EmptyPickupMessageReceipts(UserId,MessageId,IsNightSea,CreatedAtUtc) VALUES($u,$m,$night,$at)",
                    ct, ("$u", userId), ("$m", emptyMessage), ("$night", nightSea ? 1 : 0), ("$at", Dt(nowUtc)));
            await ExecuteInTransactionAsync(db, tx, "INSERT INTO ProductEvents(UserId,EventName,OccurredAtUtc) VALUES($u,$event,$at)", ct,
                ("$u", userId), ("$event", nightSea ? "night_sea_pool_empty" : "pickup_empty"), ("$at", Dt(nowUtc)));
            if (rewardGranted)
                await ExecuteInTransactionAsync(db, tx, "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json", ct,
                    ("$u", userId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
            await tx.CommitAsync(ct);
            return new AtomicPickupOutcome(AtomicPickupFailure.NoEligibleBottle, null, 0, state.PickupQuota, 0, TimeSpan.Zero, rewardGranted);
        }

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
        await RecordBottleEventInTransactionAsync(db, tx, userId, bottle.Id, "pickup", nowUtc, ct);
        if (messageId is { } receipt)
            await ExecuteInTransactionAsync(db, tx, "INSERT INTO PickupMessageReceipts(UserId,MessageId,BottleId,CreatedAtUtc) VALUES($u,$m,$b,$at)", ct,
                ("$u", userId), ("$m", receipt), ("$b", Id(bottle.Id)), ("$at", Dt(nowUtc)));
        await tx.CommitAsync(ct);
        return new AtomicPickupOutcome(AtomicPickupFailure.None, bottle, pickupCount, state.PickupQuota, likeCount, TimeSpan.Zero, rewardGranted);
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

    public async Task<int> DeleteAllByAuthorAsync(long authorUserId, DateTimeOffset deletedAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var changed = await ExecuteInTransactionAsync(db, tx,
            "UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE AuthorUserId=$u AND IsDeleted=0", ct,
            ("$d", Dt(deletedAtUtc)), ("$u", authorUserId));
        await ExecuteInTransactionAsync(db, tx, """
            UPDATE AdminReportAlertOutbox SET Status='Cancelled'
            WHERE Status IN ('Pending','Sending','Failed') AND BottleId IN
              (SELECT Id FROM Bottles WHERE AuthorUserId=$u AND IsDeleted=1)
              AND (Source<>'story' OR NOT EXISTS(SELECT 1 FROM StorySegmentReports r
                WHERE r.BottleId=AdminReportAlertOutbox.BottleId AND r.Status='Pending' AND r.Reason IN ('minor','violence')))
            """, ct, ("$u", authorUserId));
        await tx.CommitAsync(ct);
        return changed;
    }
    public Task<int> DeleteExpiredAsync(DateTimeOffset expireBeforeUtc, DateTimeOffset deletedAtUtc, CancellationToken ct) => Execute("""
        UPDATE Bottles SET IsDeleted=1,DeletedAt=$d
        WHERE CreatedAt<$e AND IsDeleted=0 AND IsStoryBottle=0
          AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=Bottles.Id)
          AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords p WHERE p.BottleId=Bottles.Id AND p.Status<>'Published')
          AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=Bottles.Id AND r.Status='Pending')
          AND NOT EXISTS(SELECT 1 FROM MessageReports r JOIN Threads t ON t.Id=r.ThreadId WHERE t.BottleId=Bottles.Id AND r.Status='Pending')
        """, ct, ("$d", Dt(deletedAtUtc)), ("$e", Dt(expireBeforeUtc)));

    public Task<bool> HasPickedAsync(long pickerUserId, Guid bottleId, CancellationToken ct) => Exists("SELECT 1 FROM Pickups WHERE PickerUserId=$u AND BottleId=$b", ct, ("$u", pickerUserId), ("$b", Id(bottleId)));
    public async Task RecordPickupAsync(long pickerUserId, Guid bottleId, DateTimeOffset pickedAtUtc, CancellationToken ct) => await Execute("INSERT OR IGNORE INTO Pickups VALUES($u,$b,$t)", ct, ("$u", pickerUserId), ("$b", Id(bottleId)), ("$t", Dt(pickedAtUtc)));
    public Task<int> CountPickupsAsync(Guid bottleId, CancellationToken ct) => ScalarInt("SELECT COUNT(*) FROM Pickups WHERE BottleId=$b", ct, ("$b", Id(bottleId)));
    public Task<bool> HasLikedAsync(long userId, Guid bottleId, CancellationToken ct) => Exists("SELECT 1 FROM Likes WHERE UserId=$u AND BottleId=$b", ct, ("$u", userId), ("$b", Id(bottleId)));
    public async Task<bool> AddLikeAsync(long userId, Guid bottleId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var now = _transactionClock?.UtcNow ?? DateTimeOffset.UtcNow;
        var inserted = await ExecuteInTransactionAsync(db, tx, """
        INSERT OR IGNORE INTO Likes(UserId,BottleId)
        SELECT $u,b.Id FROM Bottles b
        WHERE b.Id=$b AND b.IsDeleted=0
          AND (b.IsNightSea=0 OR (SELECT COUNT(*) FROM NightSeaAdultConsents c WHERE c.UserId IN ($u,b.AuthorUserId) AND c.ConfirmedAtUtc<=$now)=2)
          AND EXISTS(SELECT 1 FROM Pickups p WHERE p.PickerUserId=$u AND p.BottleId=b.Id)
          AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
          AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
          AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords p WHERE p.BottleId=b.Id AND p.Status<>'Published')
          AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE (x.BlockerUserId=$u AND x.BlockedUserId=b.AuthorUserId) OR (x.BlockerUserId=b.AuthorUserId AND x.BlockedUserId=$u))
          AND NOT EXISTS(SELECT 1 FROM UserStates u WHERE NOT user_state_valid(u.Json,u.UserId) AND u.UserId IN
            (SELECT $u UNION SELECT b.AuthorUserId UNION SELECT s.AuthorUserId FROM StorySegments s WHERE s.BottleId=b.Id))
          AND NOT EXISTS(SELECT 1 FROM StorySegments s JOIN Blocks x
            ON (x.BlockerUserId=$u AND x.BlockedUserId=s.AuthorUserId) OR (x.BlockerUserId=s.AuthorUserId AND x.BlockedUserId=$u)
            WHERE s.BottleId=b.Id)
          AND NOT EXISTS(SELECT 1 FROM UserStates u,
            json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedUserIds') j
            WHERE u.UserId IN ($u,b.AuthorUserId) AND j.type='integer'
              AND j.value=CASE WHEN u.UserId=$u THEN b.AuthorUserId ELSE $u END)
          AND NOT EXISTS(SELECT 1 FROM StorySegments s JOIN UserStates u ON u.UserId IN ($u,s.AuthorUserId),
            json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedUserIds') j
            WHERE s.BottleId=b.Id AND s.AuthorUserId<>$u AND j.type='integer'
              AND j.value=CASE WHEN u.UserId=$u THEN s.AuthorUserId ELSE $u END)
          AND NOT EXISTS(SELECT 1 FROM StorySegments s JOIN Bans n ON n.UserId=s.AuthorUserId
            WHERE s.BottleId=b.Id AND n.UntilUtc>$now)
          AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId IN ($u,b.AuthorUserId) AND n.UntilUtc>$now)
        """, ct, ("$u", userId), ("$b", Id(bottleId)), ("$now", Dt(now)));
        if (inserted == 1)
            await RecordBottleEventInTransactionAsync(db, tx, userId, bottleId, "like", now, ct);
        await tx.CommitAsync(ct);
        return inserted == 1;
    }
    public Task<int> CountLikesAsync(Guid bottleId, CancellationToken ct) => ScalarInt("SELECT COUNT(*) FROM Likes WHERE BottleId=$b", ct, ("$b", Id(bottleId)));

    public async Task<UserState> GetAsync(long userId, CancellationToken ct)
    {
        var json = await ScalarText("SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        if (!TryReadParticipantState(json, userId, out var state))
            throw new InvalidOperationException("用户状态无法核实，请联系管理员。");
        return state ?? new UserState { UserId = userId };
    }

    private static async Task<bool> ClaimDraftMessageAsync(SqliteConnection db, SqliteTransaction tx,
        long userId, Guid draftId, int? messageId, DateTimeOffset now, CancellationToken ct)
    {
        if (messageId is null) return true;
        if (messageId <= 0) throw new InvalidOperationException("消息编号无效。");
        return await ExecuteInTransactionAsync(db, tx, """
            INSERT OR IGNORE INTO DraftMessageReceipts(UserId,MessageId,DraftId,CreatedAtUtc)
            VALUES($u,$m,$d,$at)
            """, ct, ("$u", userId), ("$m", messageId.Value), ("$d", Id(draftId)), ("$at", Dt(now))) == 1;
    }

    public Task<bool> HasProcessedTextAsync(long userId, int messageId, CancellationToken ct)
        => Exists("""
            SELECT 1 FROM DraftMessageReceipts WHERE UserId=$u AND MessageId=$m
            UNION ALL SELECT 1 FROM FeedbackMessageReceipts WHERE UserId=$u AND MessageId=$m LIMIT 1
            """, ct, ("$u", userId), ("$m", messageId));

    public async Task AppendComposeDraftAsync(long userId, Guid draftId, string line, int maxLength, int? messageId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var state = json is null ? null : JsonSerializer.Deserialize<UserState>(json, JsonOptions);
        if (state?.IsComposing != true || state.ComposeDraftId != draftId || state.IsReplying || state.IsContinuingStory || state.IsProvidingFeedback)
            throw new InvalidOperationException("瓶子草稿已失效，请重新开始。");
        var now = _transactionClock?.UtcNow ?? DateTimeOffset.UtcNow;
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Bans WHERE UserId=$u AND UntilUtc>$at", ct,
            ("$u", userId), ("$at", Dt(now))) != 0)
            throw new InvalidOperationException("封禁期间不能编辑瓶子。");
        if (state.IsNightSeaDraft && await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM NightSeaAdultConsents WHERE UserId=$u AND ConfirmedAtUtc<=$at", ct,
            ("$u", userId), ("$at", Dt(now))) == 0)
            throw new InvalidOperationException("成年声明已撤销，请取消夜海草稿或重新确认。");
        if (!await ClaimDraftMessageAsync(db, tx, userId, draftId, messageId, DateTimeOffset.UtcNow, ct)) return;
        var next = string.IsNullOrEmpty(state.Draft) ? line : state.Draft + "\n" + line;
        if (next.Length > maxLength) throw new InvalidOperationException($"瓶子内容最多 {maxLength} 字。当前已超出。");
        state.Draft = next;
        await ExecuteInTransactionAsync(db, tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
            ("$j", JsonSerializer.Serialize(state, JsonOptions)), ("$u", userId));
        await tx.CommitAsync(ct);
    }
    public async Task<bool> TryStartFeedbackAsync(long userId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var state = json is null ? new UserState { UserId = userId } : JsonSerializer.Deserialize<UserState>(json, JsonOptions)!;
        if (state.IsComposing || state.IsReplying || state.IsContinuingStory || state.IsProvidingFeedback) return false;
        state.IsProvidingFeedback = true;
        state.FeedbackDraftId = Guid.NewGuid();
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json", ct,
            ("$u", userId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> CancelFeedbackAsync(long userId, Guid draftId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var state = json is null ? null : JsonSerializer.Deserialize<UserState>(json, JsonOptions);
        if (state?.IsProvidingFeedback != true || (state.FeedbackDraftId ?? Guid.Empty) != draftId) return false;
        state.IsProvidingFeedback = false;
        state.FeedbackDraftId = null;
        await ExecuteInTransactionAsync(db, tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
            ("$j", JsonSerializer.Serialize(state, JsonOptions)), ("$u", userId));
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> CancelComposeAsync(long userId, Guid draftId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var state = json is null ? null : JsonSerializer.Deserialize<UserState>(json, JsonOptions);
        if (state?.IsComposing != true || (state.ComposeDraftId ?? Guid.Empty) != draftId) return false;
        state.IsComposing = false;
        state.ComposeDraftId = null;
        state.IsNightSeaDraft = false;
        state.IsStoryDraft = false;
        state.Draft = "";
        await ExecuteInTransactionAsync(db, tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
            ("$j", JsonSerializer.Serialize(state, JsonOptions)), ("$u", userId));
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> TryStartEditingAsync(UserState draft, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", draft.UserId));
        var current = json is null ? new UserState { UserId = draft.UserId } : JsonSerializer.Deserialize<UserState>(json, JsonOptions)!;
        if (draft.IsReplying && (draft.ReplyThreadId is not { } threadId ||
            !await CanEditReplyInTransactionAsync(db, tx, draft.UserId, threadId, _transactionClock?.UtcNow ?? DateTimeOffset.UtcNow, ct))) return false;
        if (draft.IsContinuingStory)
        {
            if (draft.StoryBottleId is not { } bottleId || draft.StoryDraftId is not { } draftId || draftId == Guid.Empty)
                return false;
            var now = _transactionClock?.UtcNow ?? DateTimeOffset.UtcNow;
            var eligible = await ScalarIntInTransaction(db, tx, """
                SELECT COUNT(*) FROM StoryBottles s JOIN Bottles b ON b.Id=s.BottleId
                WHERE s.BottleId=$b AND b.IsDeleted=0 AND s.IsClosed=0 AND s.LastSegmentAtUtc>$cutoff
                  AND EXISTS(SELECT 1 FROM Pickups p WHERE p.BottleId=b.Id AND p.PickerUserId=$u)
                  AND NOT EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=b.Id AND p.AuthorUserId=$u)
                  AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                  AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
                  AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UntilUtc>$now AND
                    (n.UserId=$u OR EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=b.Id AND p.AuthorUserId=n.UserId)))
                  AND NOT EXISTS(SELECT 1 FROM Blocks x JOIN StorySegments p ON
                    (x.BlockerUserId=$u AND x.BlockedUserId=p.AuthorUserId) OR
                    (x.BlockedUserId=$u AND x.BlockerUserId=p.AuthorUserId) WHERE p.BottleId=b.Id)
                """, ct, ("$b", Id(bottleId)), ("$u", draft.UserId), ("$now", Dt(now)), ("$cutoff", Dt(now.AddDays(-7))));
            if (eligible != 1) return false;
            if (await HasLegacyStoryBlockAsync(db, tx, bottleId, draft.UserId, ct)) return false;
            var count = await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM StorySegments WHERE BottleId=$b", ct, ("$b", Id(bottleId)));
            if (draft.StoryDraftSegmentCount != count) return false;
        }
        if (!current.TryBeginEditing(draft)) return false;
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json", ct,
            ("$u", draft.UserId), ("$j", JsonSerializer.Serialize(current, JsonOptions)));
        await tx.CommitAsync(ct);
        return true;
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
                state.BlockedUserIds ??= [];
                state.BlockedThreadIds ??= [];
                state.BlockedUserIds.UnionWith(current.BlockedUserIds ?? []);
                state.BlockedThreadIds.UnionWith(current.BlockedThreadIds ?? []);
            }
        }

        await using var save = db.CreateCommand();
        save.Transaction = tx;
        save.CommandText = "INSERT INTO UserStates VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
        Add(save, ("$u", state.UserId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
        await save.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    public Task AddBlockedUserAsync(long userId, long blockedUserId, CancellationToken ct)
        => UpdateUserStateAsync(userId, state => state.BlockedUserIds.Add(blockedUserId), ct);

    public Task AddBlockedThreadAsync(long userId, Guid threadId, CancellationToken ct)
        => UpdateUserStateAsync(userId, state => state.BlockedThreadIds.Add(threadId), ct);

    private async Task UpdateUserStateAsync(long userId, Action<UserState> update, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var state = json is null ? new UserState { UserId = userId } : JsonSerializer.Deserialize<UserState>(json, JsonOptions)!;
        state.BlockedUserIds ??= [];
        state.BlockedThreadIds ??= [];
        update(state);
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json", ct,
            ("$u", userId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
        await tx.CommitAsync(ct);
    }

    public async Task<bool> TryAcquireAsync(long userId, string action, DateTimeOffset nowUtc, int limit, TimeSpan window, CancellationToken ct)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(action) || limit < 1 || window <= TimeSpan.Zero || window > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(limit), "Rate limit parameters are invalid.");

        var now = Dt(nowUtc);
        var cutoff = Dt(nowUtc - window);
        return await Execute("INSERT INTO UserRateLimits(UserId,Action,WindowStartedAtUtc,EventCount) VALUES($u,$a,$now,1) ON CONFLICT(UserId,Action) DO UPDATE SET WindowStartedAtUtc=CASE WHEN UserRateLimits.WindowStartedAtUtc <= $cutoff THEN excluded.WindowStartedAtUtc ELSE UserRateLimits.WindowStartedAtUtc END,EventCount=CASE WHEN UserRateLimits.WindowStartedAtUtc <= $cutoff THEN 1 ELSE UserRateLimits.EventCount+1 END WHERE UserRateLimits.WindowStartedAtUtc <= $cutoff OR UserRateLimits.EventCount < $limit", ct,
            ("$u", userId), ("$a", action), ("$now", now), ("$cutoff", cutoff), ("$limit", limit)) > 0;
    }

    public Task<bool> AddReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId, DateTimeOffset reportedAtUtc, CancellationToken ct, string reason = "other", IReadOnlyCollection<long>? adminUserIds = null)
        => AddReportCoreAsync(reporterUserId, targetAuthorUserId, bottleId, reportedAtUtc, ct, reason, adminUserIds, false);

    public Task<bool> AddAuthorizedReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId, DateTimeOffset reportedAtUtc, CancellationToken ct, string reason, IReadOnlyCollection<long>? adminUserIds)
        => AddReportCoreAsync(reporterUserId, targetAuthorUserId, bottleId, reportedAtUtc, ct, reason, adminUserIds, true);

    private async Task<bool> AddReportCoreAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId, DateTimeOffset reportedAtUtc, CancellationToken ct, string reason, IReadOnlyCollection<long>? adminUserIds, bool requireAuthorization)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (requireAuthorization)
        {
            if (_transactionClock is not null) reportedAtUtc = _transactionClock.UtcNow;
            if (reporterUserId <= 0 || reporterUserId == targetAuthorUserId || reason is not ("minor" or "violence" or "harassment" or "other") ||
                await ScalarIntInTransaction(db, tx, """
                    SELECT COUNT(*) FROM Bottles b JOIN Pickups p ON p.BottleId=b.Id AND p.PickerUserId=$r
                    WHERE b.Id=$b AND b.AuthorUserId=$a AND b.IsDeleted=0
                      AND NOT EXISTS(SELECT 1 FROM Bans WHERE UserId=$r AND UntilUtc>$at)
                    """, ct, ("$r", reporterUserId), ("$a", targetAuthorUserId), ("$b", Id(bottleId)), ("$at", Dt(reportedAtUtc))) == 0)
                return false;
        }
        DateTimeOffset? reviewedAt = null;
        await using (var review = db.CreateCommand())
        {
            review.Transaction = (SqliteTransaction)tx;
            review.CommandText = "SELECT ReviewedAtUtc FROM ReportReviews WHERE BottleId=$b AND AuthorUserId=$a";
            Add(review, ("$b", Id(bottleId)), ("$a", targetAuthorUserId));
            if (await review.ExecuteScalarAsync(ct) is string reviewedAtText)
                reviewedAt = ParseDt(reviewedAtText);
        }
        DateTimeOffset? previousAt = null;
        await using (var previous = db.CreateCommand())
        {
            previous.Transaction = (SqliteTransaction)tx;
            previous.CommandText = "SELECT MAX(ReportedAt) FROM ReportEventsV2 WHERE ReporterUserId=$r AND BottleId=$b";
            Add(previous, ("$r", reporterUserId), ("$b", Id(bottleId)));
            if (await previous.ExecuteScalarAsync(ct) is string previousAtText)
                previousAt = ParseDt(previousAtText);
        }
        var upgrading = false;
        // A reviewed report remains evidence for this immutable bottle; a repeat
        // must not start a new moderation cycle merely because time advanced.
        if (previousAt is { } existing && reviewedAt is { } reviewed && existing <= reviewed)
            return false;
        if (previousAt is { } lastReport && (reviewedAt is null || lastReport > reviewedAt.Value))
        {
            if (reason is not ("minor" or "violence")) return false;
            await using var upgrade = db.CreateCommand();
            upgrade.Transaction = (SqliteTransaction)tx;
            upgrade.CommandText = "UPDATE ReportEventsV2 SET Reason=$reason WHERE ReporterUserId=$r AND BottleId=$b AND ReportedAt=$at AND COALESCE(Reason,'other') NOT IN ('minor','violence')";
            Add(upgrade, ("$reason", reason), ("$r", reporterUserId), ("$b", Id(bottleId)), ("$at", Dt(lastReport)));
            if (await upgrade.ExecuteNonQueryAsync(ct) != 1) return false;
            upgrading = true;
        }
        var effectiveReportedAt = reportedAtUtc;
        if (reviewedAt is { } lastReview && effectiveReportedAt <= lastReview) effectiveReportedAt = lastReview.AddTicks(1);
        if (previousAt is { } previousReport && effectiveReportedAt <= previousReport) effectiveReportedAt = previousReport.AddTicks(1);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = "INSERT OR IGNORE INTO ReportEventsV2(ReporterUserId,TargetAuthorUserId,BottleId,ReportedAt,Reason) VALUES($r,$a,$b,$t,$reason)";
        Add(cmd, ("$r", reporterUserId), ("$a", targetAuthorUserId), ("$b", Id(bottleId)), ("$t", Dt(effectiveReportedAt)), ("$reason", reason));
        var added = upgrading || await cmd.ExecuteNonQueryAsync(ct) > 0;
        if (added)
        {
            if (!upgrading)
                await ExecuteInTransactionAsync(db, (SqliteTransaction)tx,
                    "INSERT INTO ProductEvents(UserId,EventName,BottleId,OccurredAtUtc) VALUES($r,'report',$b,$at)", ct,
                    ("$r", reporterUserId), ("$b", Id(bottleId)), ("$at", Dt(effectiveReportedAt)));
            await using var hold = db.CreateCommand();
            hold.Transaction = (SqliteTransaction)tx;
            hold.CommandText = "INSERT INTO BottleModerationHolds(BottleId,CreatedAtUtc) VALUES($b,$t) ON CONFLICT(BottleId) DO UPDATE SET CreatedAtUtc=excluded.CreatedAtUtc";
            Add(hold, ("$b", Id(bottleId)), ("$t", Dt(effectiveReportedAt)));
            await hold.ExecuteNonQueryAsync(ct);
            if (reason is "minor" or "violence")
            {
                var distinctReporters = await ScalarIntInTransaction(db, (SqliteTransaction)tx,
                    "SELECT COUNT(DISTINCT r.ReporterUserId) FROM ReportEventsV2 r LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId WHERE r.BottleId=$b AND r.TargetAuthorUserId=$a AND (v.BottleId IS NULL OR r.ReportedAt>v.ReviewedAtUtc)",
                    ct, ("$b", Id(bottleId)), ("$a", targetAuthorUserId));
                await ExecuteInTransactionAsync(db, (SqliteTransaction)tx,
                    "UPDATE AdminReportAlertOutbox SET DistinctReporterCount=$count WHERE BottleId=$b AND Source='bottle' AND Status='Pending' AND CreatedAtUtc>COALESCE((SELECT ReviewedAtUtc FROM ReportReviews WHERE BottleId=$b AND AuthorUserId=$a),'')",
                    ct, ("$count", distinctReporters), ("$b", Id(bottleId)), ("$a", targetAuthorUserId));
                foreach (var adminId in (adminUserIds ?? []).Where(id => id > 0).Distinct())
                {
                    await ExecuteInTransactionAsync(db, (SqliteTransaction)tx,
                        "INSERT OR IGNORE INTO AdminReportAlertOutbox(ReporterUserId,AdminUserId,BottleId,Reason,DistinctReporterCount,CreatedAtUtc,AvailableAtUtc) VALUES($r,$admin,$b,$reason,$count,$at,$at)",
                        ct, ("$r", reporterUserId), ("$admin", adminId), ("$b", Id(bottleId)), ("$reason", reason), ("$count", distinctReporters), ("$at", Dt(effectiveReportedAt)));
                }
            }
        }
        await tx.CommitAsync(ct);
        return added;
    }
    public Task<int> CountDistinctReportersAsync(long targetAuthorUserId, CancellationToken ct) => ScalarInt("SELECT COUNT(DISTINCT ReporterUserId) FROM ReportEventsV2 WHERE TargetAuthorUserId=$u", ct, ("$u", targetAuthorUserId));
    public Task<int> CountDistinctReportersAsync(long targetAuthorUserId, Guid bottleId, CancellationToken ct) => ScalarInt("SELECT COUNT(DISTINCT r.ReporterUserId) FROM ReportEventsV2 r LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId WHERE r.TargetAuthorUserId=$u AND r.BottleId=$b AND (v.BottleId IS NULL OR r.ReportedAt > v.ReviewedAtUtc)", ct, ("$u", targetAuthorUserId), ("$b", Id(bottleId)));
    public async Task EnqueueAsync(long reporterUserId, Guid bottleId, string reason, int distinctReporterCount, IReadOnlyCollection<long> adminUserIds, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (reporterUserId <= 0 || bottleId == Guid.Empty || reason is not ("minor" or "violence") || distinctReporterCount < 1)
            throw new ArgumentException("Invalid severe report alert.");
        var admins = adminUserIds.Where(id => id > 0).Distinct().ToArray();
        if (admins.Length == 0) return;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        foreach (var adminId in admins)
        {
            await using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO AdminReportAlertOutbox(ReporterUserId,AdminUserId,BottleId,Reason,DistinctReporterCount,CreatedAtUtc,AvailableAtUtc) VALUES($r,$a,$b,$reason,$count,$now,$now)";
            Add(cmd, ("$r", reporterUserId), ("$a", adminId), ("$b", Id(bottleId)), ("$reason", reason), ("$count", distinctReporterCount), ("$now", Dt(nowUtc)));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }
    public async Task<IReadOnlyList<AdminReportAlert>> GetDueAsync(DateTimeOffset nowUtc, int take, CancellationToken ct)
    {
        var result = new List<AdminReportAlert>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,AdminUserId,BottleId,Reason,DistinctReporterCount FROM AdminReportAlertOutbox WHERE Status IN ('Pending','Sending') AND AvailableAtUtc <= $now ORDER BY AvailableAtUtc,Id LIMIT $take";
        Add(cmd, ("$now", Dt(nowUtc)), ("$take", Math.Clamp(take, 1, 100)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new AdminReportAlert(reader.GetInt64(0), reader.GetInt64(1), Guid.Parse(reader.GetString(2)), reader.GetString(3), reader.GetInt32(4)));
        return result;
    }
    public async Task<bool> TryClaimAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await Execute("UPDATE AdminReportAlertOutbox SET Status='Failed' WHERE Id=$id AND Status IN ('Pending','Sending') AND Attempts>=5 AND AvailableAtUtc<=$now", ct, ("$id", id), ("$now", Dt(nowUtc)));
        return await Execute("UPDATE AdminReportAlertOutbox SET Status='Sending',Attempts=Attempts+1,AvailableAtUtc=$lease WHERE Id=$id AND Status IN ('Pending','Sending') AND Attempts<5 AND AvailableAtUtc <= $now", ct, ("$id", id), ("$now", Dt(nowUtc)), ("$lease", Dt(nowUtc.AddMinutes(10)))) > 0;
    }
    public async Task<bool> CanDeliverAsync(long id, CancellationToken ct)
    {
        var eligible = await ScalarInt("""
            SELECT COUNT(*) FROM AdminReportAlertOutbox n JOIN Bottles b ON b.Id=n.BottleId
            WHERE n.Id=$id AND n.Status='Sending' AND (
              (n.Source='story' AND EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=n.BottleId
                AND r.ReporterUserId=n.ReporterUserId AND r.Reason=n.Reason AND r.Status='Pending')) OR
              (n.Source='bottle' AND b.IsDeleted=0 AND EXISTS(SELECT 1 FROM ReportEventsV2 r LEFT JOIN ReportReviews v
                ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId
                WHERE r.BottleId=n.BottleId AND r.ReporterUserId=n.ReporterUserId AND r.Reason=n.Reason
                  AND (v.BottleId IS NULL OR r.ReportedAt>v.ReviewedAtUtc))))
            """, ct, ("$id", id)) == 1;
        if (!eligible) await Execute("UPDATE AdminReportAlertOutbox SET Status='Cancelled' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));
        return eligible;
    }
    public async Task CompleteAsync(long id, DateTimeOffset sentAtUtc, CancellationToken ct)
    {
        await Execute("UPDATE AdminReportAlertOutbox SET Status='Sent',SentAtUtc=$at WHERE Id=$id AND Status='Sending'", ct, ("$at", Dt(sentAtUtc)), ("$id", id));
    }
    public async Task RetryAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var attempts = await ScalarInt("SELECT Attempts FROM AdminReportAlertOutbox WHERE Id=$id AND Status='Sending'", ct, ("$id", id));
        var delaySeconds = Math.Min(3600, 30 * Math.Pow(2, Math.Max(0, attempts - 1)));
        await Execute("UPDATE AdminReportAlertOutbox SET Status=CASE WHEN Attempts>=5 THEN 'Failed' ELSE 'Pending' END,AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct, ("$next", Dt(nowUtc.AddSeconds(delaySeconds))), ("$id", id));
    }
    public async Task<bool> AddBlockAsync(long blockerUserId, long blockedAuthorUserId, DateTimeOffset blockedAtUtc, CancellationToken ct)
    {
        if (blockerUserId <= 0 || blockedAuthorUserId <= 0 || blockerUserId == blockedAuthorUserId) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        blockedAtUtc = _transactionClock?.UtcNow ?? blockedAtUtc;
        var added = await ExecuteInTransactionAsync(db, tx, "INSERT OR IGNORE INTO Blocks VALUES($b,$u,$t)", ct,
            ("$b", blockerUserId), ("$u", blockedAuthorUserId), ("$t", Dt(blockedAtUtc))) == 1;
        if (added)
        {
            await ExecuteInTransactionAsync(db, tx, "INSERT INTO ProductEvents(UserId,EventName,OccurredAtUtc) VALUES($b,'block',$t)", ct,
                ("$b", blockerUserId), ("$t", Dt(blockedAtUtc)));
            await ExecuteInTransactionAsync(db, tx, """
                UPDATE StoryCompletionOutbox SET Status='Cancelled' WHERE Status IN ('Pending','Sending')
                  AND RecipientUserId IN ($b,$u)
                  AND EXISTS(SELECT 1 FROM StorySegments s WHERE s.BottleId=StoryId AND s.AuthorUserId=$b)
                  AND EXISTS(SELECT 1 FROM StorySegments s WHERE s.BottleId=StoryId AND s.AuthorUserId=$u)
                """, ct, ("$b", blockerUserId), ("$u", blockedAuthorUserId));
            await CloseIneligibleBlindExchangesAsync(db, tx, blockerUserId, blockedAuthorUserId, blockedAtUtc, ct);
        }
        await tx.CommitAsync(ct);
        return added;
    }
    public Task<bool> IsBlockedAsync(long blockerUserId, long blockedAuthorUserId, CancellationToken ct) => Exists("SELECT 1 FROM Blocks WHERE BlockerUserId=$b AND BlockedUserId=$u", ct, ("$b", blockerUserId), ("$u", blockedAuthorUserId));
    public Task<int> CountDistinctBlockersAsync(long blockedAuthorUserId, CancellationToken ct) => ScalarInt("SELECT COUNT(DISTINCT BlockerUserId) FROM Blocks WHERE BlockedUserId=$u", ct, ("$u", blockedAuthorUserId));

    public async Task<DateTimeOffset?> GetBannedUntilAsync(long userId, CancellationToken ct)
    {
        var text = await ScalarText("SELECT UntilUtc FROM Bans WHERE UserId=$u", ct, ("$u", userId));
        return text is null ? null : ParseDt(text);
    }
    public async Task BanAsync(long userId, DateTimeOffset untilUtc, string reason, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO Bans VALUES($u,$t,$r) ON CONFLICT(UserId) DO UPDATE SET UntilUtc=excluded.UntilUtc,Reason=excluded.Reason", ct, ("$u", userId), ("$t", Dt(untilUtc)), ("$r", reason));
        var now = _transactionClock?.UtcNow ?? DateTimeOffset.UtcNow;
        if (untilUtc > now) await CloseIneligibleBlindExchangesAsync(db, tx, userId, null, now, ct);
        await tx.CommitAsync(ct);
    }
    public async Task UnbanAsync(long userId, CancellationToken ct) => await Execute("DELETE FROM Bans WHERE UserId=$u", ct, ("$u", userId));

    public async Task SetBanWithAuditAsync(long userId, DateTimeOffset? until, string reason, long adminId, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (until is { } end)
            await ExecuteInTransactionAsync(db, tx,
                "INSERT INTO Bans(UserId,UntilUtc,Reason) VALUES($u,$t,$r) ON CONFLICT(UserId) DO UPDATE SET UntilUtc=excluded.UntilUtc,Reason=excluded.Reason",
                ct, ("$u", userId), ("$t", Dt(end)), ("$r", reason));
        else
            await ExecuteInTransactionAsync(db, tx, "DELETE FROM Bans WHERE UserId=$u", ct, ("$u", userId));
        if (until is { } banEnd && banEnd > at)
        {
            await CloseIneligibleBlindExchangesAsync(db, tx, userId, null, at, ct);
            await ExecuteInTransactionAsync(db, tx, """
                UPDATE BlindPairNotices SET Status='Cancelled' WHERE RecipientUserId=$u AND Status IN ('Pending','Sending');
                UPDATE BlindReviewNotices SET Status='Cancelled' WHERE RecipientUserId=$u AND Status IN ('Pending','Sending');
                """, ct, ("$u", userId));
        }
        await WriteAdminAuditInTransactionAsync(db, tx, adminId, until is null ? "user.unban" : "user.ban",
            userId.ToString(), until is null ? "管理员解除封禁" : $"封禁至 {Dt(until.Value)}；{reason}", at, ct);
        await tx.CommitAsync(ct);
    }

    public Task<bool> HasAdultConsentAsync(long userId, DateTimeOffset nowUtc, CancellationToken ct)
        => Exists("SELECT 1 FROM NightSeaAdultConsents WHERE UserId=$u AND ConfirmedAtUtc<=$at", ct, ("$u", userId), ("$at", Dt(nowUtc)));

    public async Task<Guid> CreateAgeChallengeAsync(long userId, DateTimeOffset now, CancellationToken ct)
    {
        var token = Guid.NewGuid();
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        now = _transactionClock?.UtcNow ?? now;
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO NightAgeChallenges(UserId,Token,ExpiresAtUtc) VALUES($u,$token,$expires) ON CONFLICT(UserId) DO UPDATE SET Token=excluded.Token,ExpiresAtUtc=excluded.ExpiresAtUtc", ct,
            ("$u", userId), ("$token", Id(token)), ("$expires", Dt(now.AddMinutes(10))));
        await tx.CommitAsync(ct);
        return token;
    }

    public async Task<bool> ConfirmAgeChallengeAsync(long userId, Guid token, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) now = _transactionClock.UtcNow;
        if (await ExecuteInTransactionAsync(db, tx, "DELETE FROM NightAgeChallenges WHERE UserId=$u AND Token=$token AND ExpiresAtUtc>$at", ct,
            ("$u", userId), ("$token", Id(token)), ("$at", Dt(now))) != 1) return false;
        await ExecuteInTransactionAsync(db, tx, "INSERT OR IGNORE INTO NightSeaAdultConsents(UserId,ConfirmedAtUtc) VALUES($u,$at)", ct,
            ("$u", userId), ("$at", Dt(now)));
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task RevokeAdultAsync(long userId, DateTimeOffset revokedAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        await ExecuteInTransactionAsync(db, tx, """
            DELETE FROM NightSeaAdultConsents WHERE UserId=$u;
            DELETE FROM NightAgeChallenges WHERE UserId=$u;
            UPDATE NightSeaSubscriptions SET IsEnabled=0,ChangedAtUtc=$at WHERE UserId=$u;
            UPDATE NotificationOutbox SET Status='Cancelled' WHERE RecipientUserId=$u
              AND NotificationType='night_open' AND Status IN ('Pending','Sending');
            """, ct, ("$u", userId), ("$at", Dt(revokedAtUtc)));
        await tx.CommitAsync(ct);
    }

    public async Task<NightComposeStart> TryStartNightComposeAsync(long userId, Guid draftId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (userId <= 0 || draftId == Guid.Empty) return new(false, false);
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        nowUtc = _transactionClock?.UtcNow ?? nowUtc;
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM NightSeaAdultConsents WHERE UserId=$u AND ConfirmedAtUtc<=$at", ct,
            ("$u", userId), ("$at", Dt(nowUtc))) == 0 ||
            await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Bans WHERE UserId=$u AND UntilUtc>$at", ct,
            ("$u", userId), ("$at", Dt(nowUtc))) != 0)
            throw new InvalidOperationException("请先确认成年，且封禁期间不能发瓶。");
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        if (!TryReadParticipantState(json, userId, out var savedState))
            throw new InvalidOperationException("用户状态无法核实，请联系管理员。");
        var state = savedState ?? new UserState { UserId = userId };
        var draft = new UserState { UserId = userId, IsComposing = true, IsNightSeaDraft = true, ComposeDraftId = draftId };
        if (!state.TryBeginEditing(draft)) return new(false, false);
        var reward = NightSeaPolicy.IsOpen(nowUtc) &&
            await GrantNightRewardInTransactionAsync(db, tx, userId, NightSeaPolicy.CycleDate(nowUtc), nowUtc, ct);
        if (reward) state.PickupQuota++;
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json", ct,
            ("$u", userId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
        await tx.CommitAsync(ct);
        return new(true, reward);
    }

    public async Task<bool> TryGrantParticipationRewardAsync(long userId, DateOnly cycleDate, DateTimeOffset grantedAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct); await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) grantedAtUtc = _transactionClock.UtcNow;
        if (!NightSeaPolicy.IsOpen(grantedAtUtc) || NightSeaPolicy.CycleDate(grantedAtUtc) != cycleDate ||
            await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM NightSeaAdultConsents WHERE UserId=$u AND ConfirmedAtUtc<=$at", ct,
                ("$u", userId), ("$at", Dt(grantedAtUtc))) == 0 ||
            await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Bans WHERE UserId=$u AND UntilUtc>$at", ct, ("$u", userId), ("$at", Dt(grantedAtUtc))) != 0)
            return false;
        if (!await GrantNightRewardInTransactionAsync(db, tx, userId, cycleDate, grantedAtUtc, ct))
            return false;
        string? json;
        await using (var read = db.CreateCommand())
        {
            read.Transaction = tx; read.CommandText = "SELECT Json FROM UserStates WHERE UserId=$u"; read.Parameters.AddWithValue("$u", userId);
            json = await read.ExecuteScalarAsync(ct) as string;
        }
        if (!TryReadParticipantState(json, userId, out var savedState))
            throw new InvalidOperationException("用户状态无法核实，请联系管理员。");
        var state = savedState ?? new UserState { UserId = userId };
        state.PickupQuota++;
        await using (var save = db.CreateCommand())
        {
            save.Transaction = tx; save.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
            Add(save, ("$u", userId), ("$j", JsonSerializer.Serialize(state, JsonOptions))); await save.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct); return true;
    }

    private static async Task<bool> GrantNightRewardInTransactionAsync(SqliteConnection db, SqliteTransaction tx,
        long userId, DateOnly cycleDate, DateTimeOffset now, CancellationToken ct)
        => await ExecuteInTransactionAsync(db, tx,
            "INSERT OR IGNORE INTO NightSeaRewards(UserId,CycleDate,GrantedAtUtc) VALUES($u,$d,$t)", ct,
            ("$u", userId), ("$d", cycleDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)), ("$t", Dt(now))) == 1;

    public Task<bool> ToggleReminderSubscriptionAsync(long userId, DateTimeOffset changedAtUtc, CancellationToken ct)
        => ChangeReminderSubscriptionAsync(userId, null, changedAtUtc, ct);

    public Task<bool> SetReminderSubscriptionAsync(long userId, bool enabled, DateTimeOffset changedAtUtc, CancellationToken ct, int? messageId = null)
        => ChangeReminderSubscriptionAsync(userId, enabled, changedAtUtc, ct, messageId);

    private async Task<bool> ChangeReminderSubscriptionAsync(long userId, bool? desired, DateTimeOffset changedAtUtc, CancellationToken ct, int? messageId = null)
    {
        await using var db = await Connected(ct); await using var tx = db.BeginTransaction(deferred: false);
        changedAtUtc = _transactionClock?.UtcNow ?? changedAtUtc;
        if (desired != false && await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM NightSeaAdultConsents WHERE UserId=$u AND ConfirmedAtUtc<=$at", ct,
            ("$u", userId), ("$at", Dt(changedAtUtc))) == 0)
            throw new InvalidOperationException("请先确认已满 18 周岁，才能订阅深夜海域提醒。");
        if (messageId is <= 0) throw new InvalidOperationException("消息编号无效。");
        var replay = messageId is { } incoming && await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM NightSubscriptionReceipts WHERE UserId=$u AND MessageId=$m", ct,
            ("$u", userId), ("$m", incoming)) != 0;
        bool enabled;
        await using (var find = db.CreateCommand())
        {
            find.Transaction = tx; find.CommandText = "SELECT IsEnabled FROM NightSeaSubscriptions WHERE UserId=$u"; find.Parameters.AddWithValue("$u", userId);
            var result = await find.ExecuteScalarAsync(ct);
            enabled = replay ? result is not null && Convert.ToInt32(result) != 0 : desired ?? (result is null || Convert.ToInt32(result) == 0);
        }
        if (replay) return enabled;
        if (enabled && await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Bans WHERE UserId=$u AND UntilUtc>$at", ct,
            ("$u", userId), ("$at", Dt(changedAtUtc))) != 0)
            throw new InvalidOperationException("封禁期间不能开启夜海提醒。");
        await using (var save = db.CreateCommand())
        {
            save.Transaction = tx; save.CommandText = "INSERT INTO NightSeaSubscriptions(UserId,IsEnabled,ChangedAtUtc) VALUES($u,$e,$t) ON CONFLICT(UserId) DO UPDATE SET IsEnabled=excluded.IsEnabled,ChangedAtUtc=excluded.ChangedAtUtc WHERE IsEnabled<>excluded.IsEnabled";
            Add(save, ("$u", userId), ("$e", enabled ? 1 : 0), ("$t", Dt(changedAtUtc))); await save.ExecuteNonQueryAsync(ct);
        }
        if (!enabled)
            await ExecuteInTransactionAsync(db, tx, """
                UPDATE NotificationOutbox SET Status='Cancelled' WHERE RecipientUserId=$u
                  AND NotificationType='night_open' AND Status IN ('Pending','Sending')
                """, ct, ("$u", userId));
        else if (NightSeaPolicy.IsOpen(changedAtUtc))
            await ExecuteInTransactionAsync(db, tx, """
                UPDATE NotificationOutbox SET Status='Pending',AvailableAtUtc=$at
                WHERE RecipientUserId=$u AND NotificationType='night_open' AND BucketStartUtc=$bucket
                  AND Status='Cancelled' AND Attempts=0 AND SentAtUtc IS NULL
                """, ct, ("$u", userId), ("$at", Dt(changedAtUtc)),
                ("$bucket", Dt(NightSeaPolicy.CycleStartUtc(NightSeaPolicy.CycleDate(changedAtUtc)))));
        if (messageId is { } receipt)
            await ExecuteInTransactionAsync(db, tx, "INSERT INTO NightSubscriptionReceipts(UserId,MessageId,CreatedAtUtc) VALUES($u,$m,$at)",
                ct, ("$u", userId), ("$m", receipt), ("$at", Dt(changedAtUtc)));
        await tx.CommitAsync(ct); return enabled;
    }

    public Task<bool> IsReminderActiveAsync(long userId, DateTimeOffset nowUtc, CancellationToken ct)
        => Exists("SELECT 1 FROM NightSeaSubscriptions s JOIN NightSeaAdultConsents c ON c.UserId=s.UserId WHERE s.UserId=$u AND s.IsEnabled=1 AND c.ConfirmedAtUtc<=$at AND NOT EXISTS(SELECT 1 FROM Bans b WHERE b.UserId=s.UserId AND b.UntilUtc>$at)", ct,
            ("$u", userId), ("$at", Dt(nowUtc)));

    public Task<bool> CanSendClaimedReminderAsync(long notificationId, long userId, DateTimeOffset cycleStartUtc, DateTimeOffset nowUtc, CancellationToken ct)
        => Exists("""
            SELECT 1 FROM NotificationOutbox n
            JOIN NightSeaSubscriptions s ON s.UserId=n.RecipientUserId AND s.IsEnabled=1
            JOIN NightSeaAdultConsents c ON c.UserId=s.UserId AND c.ConfirmedAtUtc<=$at
            WHERE n.Id=$id AND n.RecipientUserId=$u AND n.NotificationType='night_open'
              AND n.BucketStartUtc=$bucket AND n.Status='Sending'
              AND NOT EXISTS(SELECT 1 FROM Bans b WHERE b.UserId=s.UserId AND b.UntilUtc>$at)
            """, ct, ("$id", notificationId), ("$u", userId), ("$bucket", Dt(cycleStartUtc)), ("$at", Dt(nowUtc)));

    public async Task EnqueueOpenRemindersAsync(DateOnly cycleDate, DateTimeOffset availableAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        availableAtUtc = _transactionClock?.UtcNow ?? availableAtUtc;
        if (!NightSeaPolicy.IsOpen(availableAtUtc) || NightSeaPolicy.CycleDate(availableAtUtc) != cycleDate)
            return;
        var cycleStart = NightSeaPolicy.CycleStartUtc(cycleDate);
        await ExecuteInTransactionAsync(db, tx, "INSERT OR IGNORE INTO NotificationOutbox(RecipientUserId,NotificationType,BucketStartUtc,AvailableAtUtc) SELECT s.UserId,'night_open',$bucket,$available FROM NightSeaSubscriptions s JOIN NightSeaAdultConsents c ON c.UserId=s.UserId WHERE s.IsEnabled=1 AND c.ConfirmedAtUtc<=$available AND NOT EXISTS(SELECT 1 FROM Bans b WHERE b.UserId=s.UserId AND b.UntilUtc>$available)", ct,
            ("$bucket", Dt(cycleStart)), ("$available", Dt(availableAtUtc)));
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<AdminReport>> ListReportsAsync(int skip, int take, CancellationToken ct)
    {
        var items = new List<AdminReport>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT r.BottleId,b.BottleNo,r.TargetAuthorUserId,MIN(r.ReporterUserId),
              CASE WHEN b.IsStoryBottle=1 THEN b.Content || char(10) || COALESCE((SELECT group_concat('['||s.Sequence||'] '||s.Content,char(10)) FROM StorySegments s WHERE s.BottleId=b.Id AND s.Sequence>1),'') ELSE b.Content END,
              MAX(r.ReportedAt),COUNT(DISTINCT r.ReporterUserId),group_concat(DISTINCT r.Reason),
              (SELECT COALESCE(SUM(CASE WHEN x.Reason IN ('minor','violence') THEN 2 ELSE 1 END),0) FROM ReportEventsV2 x WHERE x.BottleId=b.Id)
            FROM ReportEventsV2 r JOIN Bottles b ON b.Id=r.BottleId
            LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId
            WHERE b.IsDeleted=0 AND (v.BottleId IS NULL OR r.ReportedAt > v.ReviewedAtUtc)
            GROUP BY r.BottleId,b.BottleNo,r.TargetAuthorUserId,b.Content,b.IsStoryBottle
            ORDER BY CASE WHEN COUNT(DISTINCT r.ReporterUserId)>=6 THEN 0 ELSE 1 END,MAX(r.ReportedAt) DESC LIMIT $take OFFSET $skip
            """;
        Add(cmd, ("$take", take), ("$skip", skip));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new AdminReport(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4), ParseDt(reader.GetString(5)), reader.GetInt32(6), reader.IsDBNull(7) ? "other" : reader.GetString(7),
                reader.GetInt32(8)));
        return items;
    }

    public async Task<bool> ReviewReportAsync(Guid bottleId, long authorUserId, long reviewerUserId, DateTimeOffset reviewedAtUtc, CancellationToken ct, int? expectedRevision = null)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) reviewedAtUtc = _transactionClock.UtcNow;
        if (expectedRevision is { } revision && revision != await ScalarIntInTransaction(db, tx,
            "SELECT COALESCE(SUM(CASE WHEN Reason IN ('minor','violence') THEN 2 ELSE 1 END),0) FROM ReportEventsV2 WHERE BottleId=$b",
            ct, ("$b", Id(bottleId)))) return false;
        var latestReport = await ScalarTextInTransaction(db, tx,
            "SELECT MAX(ReportedAt) FROM ReportEventsV2 WHERE BottleId=$b AND TargetAuthorUserId=$a", ct,
            ("$b", Id(bottleId)), ("$a", authorUserId));
        if (latestReport is not null && ParseDt(latestReport) > reviewedAtUtc)
            reviewedAtUtc = ParseDt(latestReport);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = "INSERT OR REPLACE INTO ReportReviews(BottleId,AuthorUserId,ReviewedBy,ReviewedAtUtc) SELECT $b,$a,$r,$t WHERE EXISTS(SELECT 1 FROM ReportEventsV2 r LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId WHERE r.BottleId=$b AND r.TargetAuthorUserId=$a AND (v.BottleId IS NULL OR r.ReportedAt > v.ReviewedAtUtc))";
        Add(cmd, ("$b", Id(bottleId)), ("$a", authorUserId), ("$r", reviewerUserId), ("$t", Dt(reviewedAtUtc)));
        var reviewed = await cmd.ExecuteNonQueryAsync(ct) > 0;
        if (reviewed)
        {
            await ExecuteInTransactionAsync(db, tx,
                "INSERT INTO BottleReportReviewHistory(BottleId,AuthorUserId,ReviewedBy,ReviewedAtUtc) VALUES($b,$a,$r,$t)",
                ct, ("$b", Id(bottleId)), ("$a", authorUserId), ("$r", reviewerUserId), ("$t", Dt(reviewedAtUtc)));
            await using var clear = db.CreateCommand();
            clear.Transaction = (SqliteTransaction)tx;
            clear.CommandText = """
                DELETE FROM BottleModerationHolds WHERE BottleId=$b AND NOT EXISTS(
                  SELECT 1 FROM ReportEventsV2 r LEFT JOIN ReportReviews v
                    ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId
                  WHERE r.BottleId=$b AND (v.BottleId IS NULL OR r.ReportedAt>v.ReviewedAtUtc))
                """;
            clear.Parameters.AddWithValue("$b", Id(bottleId));
            await clear.ExecuteNonQueryAsync(ct);
            await ExecuteInTransactionAsync(db, tx,
                """
                UPDATE AdminReportAlertOutbox SET Status='Cancelled' WHERE BottleId=$b AND Source='bottle'
                  AND Status IN ('Pending','Sending','Failed') AND NOT EXISTS(
                    SELECT 1 FROM ReportEventsV2 r LEFT JOIN ReportReviews v
                      ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId
                    WHERE r.BottleId=$b AND r.ReporterUserId=AdminReportAlertOutbox.ReporterUserId
                      AND r.Reason=AdminReportAlertOutbox.Reason AND r.Reason IN ('minor','violence')
                      AND (v.BottleId IS NULL OR r.ReportedAt>v.ReviewedAtUtc))
                """,
                ct, ("$b", Id(bottleId)));
            await WriteAdminAuditInTransactionAsync(db, tx, reviewerUserId, "report.review", Id(bottleId),
                "审核完成，保留瓶子", reviewedAtUtc, ct);
        }
        await tx.CommitAsync(ct);
        return reviewed;
    }

    public Task<bool> HasPhotoMessageAsync(long userId, int messageId, CancellationToken ct)
        => Exists("SELECT 1 FROM PhotoMessageReceipts WHERE UserId=$u AND MessageId=$m", ct, ("$u", userId), ("$m", messageId));

    public async Task<PhotoBottleResult> AddPhotoBottleAsync(Bottle bottle, string imageFileId, string sha256, IReadOnlyList<string> fingerprints, CancellationToken ct, Guid? expectedDraftId = null, int? messageId = null, string? expectedDraftText = null)
    {
        if (bottle is null || string.IsNullOrWhiteSpace(imageFileId) || imageFileId.Length > 512
            || string.IsNullOrWhiteSpace(sha256) || sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)
            || fingerprints is null || fingerprints.Count == 0
            || fingerprints.Any(x => x.Length != 22 || !x.All(Uri.IsHexDigit)))
            throw new ArgumentException("图片文件标识或指纹格式无效。");
        sha256 = sha256.ToUpperInvariant();
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) bottle = WithCreatedAt(bottle, _transactionClock.UtcNow);
        if (messageId is { } incoming)
        {
            if (incoming <= 0) throw new InvalidOperationException("消息编号无效。");
            await using var prior = db.CreateCommand();
            prior.Transaction = tx;
            prior.CommandText = """
                SELECT b.Id,b.BottleNo,p.Status FROM PhotoMessageReceipts r JOIN Bottles b ON b.Id=r.BottleId
                JOIN PhotoBottleRecords p ON p.BottleId=b.Id WHERE r.UserId=$u AND r.MessageId=$m
                """;
            Add(prior, ("$u", bottle.AuthorUserId), ("$m", incoming));
            await using var reader = await prior.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var priorStatus = Enum.Parse<PhotoBottleStatus>(reader.GetString(2));
                var id = Guid.Parse(reader.GetString(0));
                var number = reader.GetString(1);
                await reader.DisposeAsync();
                var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", bottle.AuthorUserId));
                if (!TryReadParticipantState(json, bottle.AuthorUserId, out var priorState))
                    throw new InvalidOperationException("用户状态无法核实，请联系管理员。");
                var currentQuota = priorState?.PickupQuota ?? 0;
                return new PhotoBottleResult(priorStatus, currentQuota, id, number);
            }
        }
        var status = "Published";
        await EnsurePublishEligibilityAsync(db, tx, bottle, bottle.CreatedAt, ct);
        var existingExact = false;
        var duplicateMatch = false;
        var quarantineMatch = false;
        await using (var exact = db.CreateCommand())
        {
            exact.Transaction = (SqliteTransaction)tx;
            exact.CommandText = "SELECT 1 FROM PhotoBottleRecords WHERE Sha256=$sha COLLATE NOCASE LIMIT 1";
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
            scan.CommandText = $"""
                SELECT p.FingerprintsJson,p.Status FROM PhotoBottleRecords p
                JOIN Bottles b ON b.Id=p.BottleId
                JOIN (SELECT DISTINCT f.BottleId FROM PhotoFingerprintBands f WHERE {string.Join(" OR ", predicates)}) candidates
                  ON candidates.BottleId=p.BottleId
                WHERE p.Status='Published' OR (p.Status='Quarantined' AND b.IsDeleted=0)
                """;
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
                            // Pending images are not a trusted duplicate source, but similar
                            // submissions must not bypass their review by being published.
                            duplicateMatch |= reader.GetString(1) == "Published" && distance <= 3 && colorDelta <= 15;
                            quarantineMatch |= distance <= 9 && colorDelta <= 30;
                        }
            }
        }
        if (existingExact || duplicateMatch) status = "Duplicate";
        else if (quarantineMatch) status = "Quarantined";

        await using (var add = db.CreateCommand())
        {
            add.Transaction = (SqliteTransaction)tx;
            add.CommandText = "INSERT INTO Bottles(Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,DeletedAt,IsNightSea,IsStoryBottle) VALUES($id,$no,$author,$content,$created,0,NULL,$night,$story)";
            Add(add, ("$id", Id(bottle.Id)), ("$no", bottle.BottleNo), ("$author", bottle.AuthorUserId), ("$content", bottle.Content), ("$created", Dt(bottle.CreatedAt)), ("$night", bottle.IsNightSea ? 1 : 0), ("$story", bottle.IsStoryBottle ? 1 : 0));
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
        if (!TryReadParticipantState(stateJson, bottle.AuthorUserId, out var savedState))
            throw new InvalidOperationException("用户状态无法核实，请联系管理员。");
        var state = savedState ?? new UserState { UserId = bottle.AuthorUserId };
        if (state.LastPublishAtUtc is { } last && bottle.CreatedAt - last < TimeSpan.FromMinutes(1))
            throw new InvalidOperationException("发布太频繁了，请稍后再试。");
        if (expectedDraftId is { } expected && (expected == Guid.Empty || !state.IsComposing || state.ComposeDraftId != expected
            || state.IsReplying || state.IsProvidingFeedback || state.IsContinuingStory || state.IsStoryDraft))
            throw new InvalidOperationException("图片草稿已变化，请重新提交。");
        if (expectedDraftText is not null && (state.Draft ?? "") != expectedDraftText)
            throw new InvalidOperationException("图片草稿内容已变化，请重新提交。");
        if (bottle.IsNightSea && (!state.IsComposing || !state.IsNightSeaDraft || state.IsStoryDraft)
            || !bottle.IsNightSea && state.IsNightSeaDraft)
            throw new InvalidOperationException("深夜图片草稿状态已变化，请重新编辑。");
        state.IsComposing = false;
        state.ComposeDraftId = null;
        state.Draft = "";
        state.IsNightSeaDraft = false;
        state.IsStoryDraft = false;
        state.LastPublishAtUtc = bottle.CreatedAt;
        if (status is "Published" or "Quarantined" && bottle.IsNightSea && NightSeaPolicy.IsOpen(bottle.CreatedAt) &&
            await GrantNightRewardInTransactionAsync(db, tx, bottle.AuthorUserId, NightSeaPolicy.CycleDate(bottle.CreatedAt), bottle.CreatedAt, ct))
            state.PickupQuota++;
        if (status == "Published")
        {
            state.PickupQuota++;
            await RecordBottleEventInTransactionAsync(db, tx, bottle.AuthorUserId, bottle.Id, "publish", bottle.CreatedAt, ct);
        }
        quota = state.PickupQuota;
        await using (var save = db.CreateCommand())
        {
            save.Transaction = (SqliteTransaction)tx;
            save.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
            Add(save, ("$u", bottle.AuthorUserId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
            await save.ExecuteNonQueryAsync(ct);
        }
        if (messageId is { } receipt)
            await ExecuteInTransactionAsync(db, tx, "INSERT INTO PhotoMessageReceipts(UserId,MessageId,BottleId,CreatedAtUtc) VALUES($u,$m,$b,$at)", ct,
                ("$u", bottle.AuthorUserId), ("$m", receipt), ("$b", Id(bottle.Id)), ("$at", Dt(bottle.CreatedAt)));
        await tx.CommitAsync(ct);
        return new PhotoBottleResult(Enum.Parse<PhotoBottleStatus>(status), quota, bottle.Id, bottle.BottleNo);
    }

    private static async Task EnsurePublishEligibilityAsync(SqliteConnection db, SqliteTransaction tx, Bottle bottle, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Bans WHERE UserId=$u AND UntilUtc>$now", ct,
            ("$u", bottle.AuthorUserId), ("$now", Dt(nowUtc))) > 0)
            throw new InvalidOperationException("封禁期间不能发布瓶子。");
        if (bottle.IsNightSea && await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM NightSeaAdultConsents WHERE UserId=$u AND ConfirmedAtUtc<=$now", ct,
            ("$u", bottle.AuthorUserId), ("$now", Dt(nowUtc))) == 0)
            throw new InvalidOperationException("请先确认已满 18 周岁，才能发布深夜瓶。");
        if (bottle.IsNightSea && bottle.IsStoryBottle)
            throw new InvalidOperationException("深夜海域暂不支持接龙瓶。");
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

    public async Task<PendingPhotoFile?> GetPendingPhotoFileAsync(Guid bottleId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT p.ImageFileId,p.Sha256 FROM PhotoBottleRecords p JOIN Bottles b ON b.Id=p.BottleId WHERE p.BottleId=$b AND p.Status<>'Published' AND b.IsDeleted=0";
        cmd.Parameters.AddWithValue("$b", Id(bottleId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetString(1)) : null;
    }

    private const string PublishedPhotoCandidatesSql = """
        WITH candidates(BottleId) AS (
          SELECT BottleId FROM PhotoBottleRecords WHERE Sha256=$sha COLLATE NOCASE
          UNION
          SELECT f.BottleId FROM PhotoFingerprintBands target
          CROSS JOIN PhotoFingerprintBands f INDEXED BY IX_PhotoFingerprintBands_Value
          WHERE target.BottleId=$id AND f.BandIndex=target.BandIndex AND f.BandValue=target.BandValue
        )
        SELECT p.Sha256,p.FingerprintsJson FROM candidates c
        JOIN PhotoBottleRecords p ON p.BottleId=c.BottleId
        WHERE p.BottleId<>$id AND p.Status='Published'
        """;

    private static async Task<bool> HasPublishedPhotoDuplicateAsync(SqliteConnection db, SqliteTransaction tx,
        Guid bottleId, string sha, IReadOnlyList<string> fingerprints, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = PublishedPhotoCandidatesSql;
        Add(cmd, ("$id", Id(bottleId)), ("$sha", sha.ToUpperInvariant()));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (string.Equals(reader.GetString(0), sha, StringComparison.OrdinalIgnoreCase)) return true;
            var prior = JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [];
            foreach (var left in fingerprints)
                foreach (var right in prior)
                    if (left.Length == 22 && right.Length == 22
                        && ulong.TryParse(left[..16], System.Globalization.NumberStyles.HexNumber, null, out var a)
                        && ulong.TryParse(right[..16], System.Globalization.NumberStyles.HexNumber, null, out var b)
                        && System.Numerics.BitOperations.PopCount(a ^ b) <= 3
                        && Enumerable.Range(0, 3).All(i => Math.Abs(
                            Convert.ToInt32(left.Substring(16 + 2 * i, 2), 16) -
                            Convert.ToInt32(right.Substring(16 + 2 * i, 2), 16)) <= 15))
                        return true;
        }
        return false;
    }

    public Task<bool> ResolvePhotoBottleAsync(Guid bottleId, bool publish, CancellationToken ct)
        => ResolvePhotoCoreAsync(bottleId, publish, null, DateTimeOffset.UtcNow, ct);

    public Task<bool> ResolvePhotoWithAuditAsync(Guid bottleId, bool publish, long adminId, DateTimeOffset at, CancellationToken ct)
        => ResolvePhotoCoreAsync(bottleId, publish, adminId, at, ct);

    private async Task<bool> ResolvePhotoCoreAsync(Guid bottleId, bool publish, long? adminId, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) at = _transactionClock.UtcNow;
        if (publish)
        {
            long? authorId = null;
            string? photoSha = null;
            string? photoFingerprints = null;
            await using (var find = db.CreateCommand())
            {
                find.Transaction = tx;
                find.CommandText = """
                    SELECT b.AuthorUserId,p.Sha256,p.FingerprintsJson FROM PhotoBottleRecords p JOIN Bottles b ON b.Id=p.BottleId
                    WHERE p.BottleId=$b AND p.Status='Quarantined' AND b.IsDeleted=0
                      AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId=b.AuthorUserId AND n.UntilUtc>$now)
                      AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                      AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
                      AND (b.IsNightSea=0 OR EXISTS(SELECT 1 FROM NightSeaAdultConsents c
                        WHERE c.UserId=b.AuthorUserId AND c.ConfirmedAtUtc<=$now))
                    """;
                find.Parameters.AddWithValue("$b", Id(bottleId));
                find.Parameters.AddWithValue("$now", Dt(at));
                await using var reader = await find.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    authorId = reader.GetInt64(0);
                    photoSha = reader.GetString(1);
                    photoFingerprints = reader.GetString(2);
                }
            }
            if (authorId is null) { await tx.CommitAsync(ct); return false; }
            // A different pending image may have been published since this one was submitted.
            if (await HasPublishedPhotoDuplicateAsync(db, tx, bottleId, photoSha!,
                JsonSerializer.Deserialize<string[]>(photoFingerprints!) ?? [], ct)) return false;
            await using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE PhotoBottleRecords SET Status='Published' WHERE BottleId=$b AND Status='Quarantined'";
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
            if (!TryReadParticipantState(json, authorId.Value, out var savedState))
                throw new InvalidOperationException("用户状态无法核实，请联系管理员。");
            var state = savedState ?? new UserState { UserId = authorId.Value };
            state.PickupQuota++;
            await using (var save = db.CreateCommand())
            {
                save.Transaction = tx;
                save.CommandText = "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json";
                Add(save, ("$u", authorId.Value), ("$j", JsonSerializer.Serialize(state, JsonOptions)));
                await save.ExecuteNonQueryAsync(ct);
            }
            await RecordBottleEventInTransactionAsync(db, tx, authorId.Value, bottleId, "publish", at, ct);
            if (adminId is { } reviewer)
                await WriteAdminAuditInTransactionAsync(db, tx, reviewer, "photo.release", Id(bottleId), "管理员审核后公开", at, ct);
            await tx.CommitAsync(ct);
            return true;
        }
        await using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = "UPDATE Bottles SET IsDeleted=1,DeletedAt=$now WHERE Id=$b AND IsDeleted=0 AND EXISTS(SELECT 1 FROM PhotoBottleRecords WHERE BottleId=$b AND Status<>'Published')";
            Add(cmd, ("$now", Dt(at)), ("$b", Id(bottleId)));
            var changed = await cmd.ExecuteNonQueryAsync(ct) > 0;
            if (changed && adminId is { } reviewer)
                await WriteAdminAuditInTransactionAsync(db, tx, reviewer, "photo.delete", Id(bottleId), "管理员删除隔离图片瓶", at, ct);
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
    {
        var pendingAlerts = await ScalarInt("SELECT COUNT(*) FROM (SELECT Id FROM AdminReportAlertOutbox WHERE Status IN ('Pending','Sending','Failed') UNION ALL SELECT Id FROM ConversationRiskAlerts WHERE Status IN ('Pending','Sending','Failed') UNION ALL SELECT Id FROM BlindRiskAlerts WHERE Status IN ('Pending','Sending','Failed'))", ct);
        var oldestText = await ScalarText("SELECT MIN(CreatedAtUtc) FROM (SELECT CreatedAtUtc FROM AdminReportAlertOutbox WHERE Status IN ('Pending','Sending','Failed') UNION ALL SELECT CreatedAtUtc FROM ConversationRiskAlerts WHERE Status IN ('Pending','Sending','Failed') UNION ALL SELECT CreatedAtUtc FROM BlindRiskAlerts WHERE Status IN ('Pending','Sending','Failed'))", ct);
        var pendingOutbox = await GetPendingOutboxDeliveriesAsync(ct);
        return new AdminDashboard(
            await ScalarInt("SELECT COUNT(*) FROM Bottles WHERE IsDeleted=0", ct),
            await ScalarInt("SELECT COUNT(*) FROM ReportEventsV2 r JOIN Bottles b ON b.Id=r.BottleId LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId WHERE b.IsDeleted=0 AND (v.BottleId IS NULL OR r.ReportedAt > v.ReviewedAtUtc)", ct),
            await ScalarInt("SELECT COUNT(*) FROM Bans WHERE UntilUtc>$now", ct, ("$now", Dt(nowUtc))),
            await ScalarInt("SELECT COUNT(*) FROM UserStates", ct),
            pendingAlerts,
            oldestText is null ? null : ParseDt(oldestText),
            pendingOutbox,
            await ScalarInt("SELECT COUNT(*) FROM ConversationMessageOutbox WHERE Status='Failed'", ct),
            await GetUncertainBlindExchangesAsync(ct),
            await ScalarInt("SELECT COUNT(*) FROM StoryCompletionOutbox WHERE Status='Failed'", ct),
            await ScalarInt("SELECT COUNT(*) FROM FeedbackNotificationOutbox WHERE Status='Failed'", ct),
            await ScalarInt("SELECT (SELECT COUNT(*) FROM BlindPairNotices WHERE Status='Failed') + (SELECT COUNT(*) FROM BlindReviewNotices WHERE Status='Failed')", ct));
    }

    public Task<int> GetUncertainBlindExchangesAsync(CancellationToken ct)
        => ScalarInt("SELECT COUNT(*) FROM BlindExchanges WHERE Status='DeliveryUncertain'", ct);

    public Task<int> GetFailedNotificationDeliveriesAsync(CancellationToken ct)
        => ScalarInt("""
            SELECT COUNT(*) FROM (
              SELECT Id FROM ConversationMessageOutbox WHERE Status='Failed'
              UNION ALL SELECT Id FROM NotificationOutbox WHERE Status='Failed'
              UNION ALL SELECT Id FROM StoryCompletionOutbox WHERE Status='Failed'
              UNION ALL SELECT Id FROM FeedbackNotificationOutbox WHERE Status='Failed'
              UNION ALL SELECT Id FROM BlindPairNotices WHERE Status='Failed'
              UNION ALL SELECT Id FROM BlindReviewNotices WHERE Status='Failed'
            )
            """, ct);

    public Task<int> GetFailedBlindPortalNoticesAsync(DateTimeOffset nowUtc, CancellationToken ct)
        => ScalarInt("""
            SELECT COUNT(*) FROM BlindExchangeOutbox o JOIN BlindExchanges e ON e.Id=o.ExchangeId
            WHERE o.Status='PortalFailed' AND e.Status='Revealed' AND e.ExpiresAtUtc>$at
            """, ct, ("$at", Dt(nowUtc)));

    public Task<int> GetModeratorBlindExchangesAsync(IReadOnlyCollection<long> moderatorIds, CancellationToken ct)
        => ScalarInt("""
            SELECT COUNT(DISTINCT e.Id) FROM BlindExchanges e JOIN BlindExchangeMembers m ON m.ExchangeId=e.Id
            WHERE e.Status IN ('WaitingPhotos','Review','Ready','Revealing','Revealed')
              AND m.UserId IN (SELECT value FROM json_each($moderators))
            """, ct, ("$moderators", JsonSerializer.Serialize(moderatorIds)));

    public Task<int> GetOverdueSevereReportAlertsAsync(DateTimeOffset cutoffUtc, CancellationToken ct)
        => ScalarInt("SELECT (SELECT COUNT(*) FROM AdminReportAlertOutbox WHERE Status='Failed' OR (Status IN ('Pending','Sending') AND CreatedAtUtc<=$cutoff)) + (SELECT COUNT(*) FROM ConversationRiskAlerts WHERE Status='Failed' OR (Status IN ('Pending','Sending') AND CreatedAtUtc<=$cutoff)) + (SELECT COUNT(*) FROM BlindRiskAlerts WHERE Status='Failed' OR (Status IN ('Pending','Sending') AND CreatedAtUtc<=$cutoff))", ct,
            ("$cutoff", Dt(cutoffUtc)));

    public async Task FailAsync(long id, CancellationToken ct)
        => await Execute("UPDATE AdminReportAlertOutbox SET Status='Failed' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));

    public async Task FailConversationAlertAsync(long id, CancellationToken ct)
        => await Execute("UPDATE ConversationRiskAlerts SET Status='Failed' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));

    public async Task FailRiskAlertAsync(long id, CancellationToken ct)
        => await Execute("UPDATE BlindRiskAlerts SET Status='Failed' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));

    public Task<int> GetPendingOutboxDeliveriesAsync(CancellationToken ct)
        => ScalarInt("""
            SELECT COUNT(*) FROM (
              SELECT Id FROM NotificationOutbox WHERE Status IN ('Pending','Sending')
              UNION ALL SELECT Id FROM ConversationMessageOutbox WHERE Status IN ('Pending','Sending')
              UNION ALL SELECT Id FROM StoryCompletionOutbox WHERE Status IN ('Pending','Sending')
              UNION ALL SELECT Id FROM BlindExchangeOutbox WHERE Status IN ('Pending','Sending','PortalPending','PortalSending')
              UNION ALL SELECT Id FROM BlindReviewNotices WHERE Status IN ('Pending','Sending')
              UNION ALL SELECT Id FROM BlindPairNotices WHERE Status IN ('Pending','Sending')
              UNION ALL SELECT Id FROM AdminReportAlertOutbox WHERE Status IN ('Pending','Sending')
              UNION ALL SELECT Id FROM ConversationRiskAlerts WHERE Status IN ('Pending','Sending')
              UNION ALL SELECT Id FROM BlindRiskAlerts WHERE Status IN ('Pending','Sending')
              UNION ALL SELECT Id FROM FeedbackNotificationOutbox WHERE Status IN ('Pending','Sending')
            )
            """, ct);

    public Task<int> GetDueOutboxDeliveriesAsync(DateTimeOffset nowUtc, CancellationToken ct)
        => ScalarInt($"""
            SELECT COUNT(*) FROM (
              SELECT Id FROM NotificationOutbox WHERE Status='Pending' AND AvailableAtUtc<=$now
              UNION ALL SELECT o.Id FROM ConversationMessageOutbox o JOIN Messages m ON m.Id=o.MessageId
                JOIN Threads t ON t.Id=m.ThreadId JOIN Bottles b ON b.Id=t.BottleId
                WHERE o.Status='Pending' AND o.AvailableAtUtc<=$now
                  AND (b.IsDeleted=1 OR m.IsDeleted=1 OR (
                    NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                    AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords f WHERE f.BottleId=b.Id AND f.Status<>'Published')
                    AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')))
                  AND NOT EXISTS(SELECT 1 FROM MessageReports r WHERE r.ThreadId=m.ThreadId
                    AND r.Status='Pending' AND r.Reason IN ('minor','violence'))
              UNION ALL SELECT o.Id FROM StoryCompletionOutbox o JOIN Bottles b ON b.Id=o.StoryId
                WHERE o.Status IN ('Pending','Sending') AND o.AvailableAtUtc<=$now
                  AND (b.IsDeleted=1 OR (NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                    AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
                    AND {StoryNotificationRecipientEligible}))
              UNION ALL SELECT Id FROM BlindExchangeOutbox WHERE Status='Pending' AND AvailableAtUtc<=$now
              UNION ALL SELECT Id FROM BlindReviewCopies WHERE DeleteAfterUtc<=$now
              UNION ALL SELECT n.Id FROM BlindReviewNotices n JOIN BlindExchanges e ON e.Id=n.ExchangeId
                WHERE n.Status='Pending' AND n.AvailableAtUtc<=$now
                  AND ((n.Ready=1 AND e.Status IN ('Ready','Revealing') AND e.ExpiresAtUtc>$now)
                    OR (n.Ready=0 AND e.Status='Rejected')) AND {BlindNoticeParticipantsEligible}
              UNION ALL SELECT n.Id FROM BlindPairNotices n JOIN BlindExchanges e ON e.Id=n.ExchangeId
                WHERE n.Status='Pending' AND n.AvailableAtUtc<=$now
                  AND e.Status IN ('WaitingPhotos','Review','Ready','Revealing') AND e.ExpiresAtUtc>$now
                  AND {BlindNoticeParticipantsEligible}
              UNION ALL SELECT Id FROM AdminReportAlertOutbox WHERE Status='Pending' AND AvailableAtUtc<=$now
              UNION ALL SELECT Id FROM BlindRiskAlerts WHERE Status='Pending' AND AvailableAtUtc<=$now
              UNION ALL SELECT Id FROM NotificationOutbox WHERE Status='Sending' AND AvailableAtUtc<=$now
              UNION ALL SELECT o.Id FROM ConversationMessageOutbox o JOIN Messages m ON m.Id=o.MessageId
                JOIN Threads t ON t.Id=m.ThreadId JOIN Bottles b ON b.Id=t.BottleId
                WHERE o.Status='Sending' AND o.AvailableAtUtc<=$now
                  AND (b.IsDeleted=1 OR m.IsDeleted=1 OR (
                    NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                    AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords f WHERE f.BottleId=b.Id AND f.Status<>'Published')
                    AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')))
                  AND NOT EXISTS(SELECT 1 FROM MessageReports r WHERE r.ThreadId=m.ThreadId
                    AND r.Status='Pending' AND r.Reason IN ('minor','violence'))
              UNION ALL SELECT Id FROM BlindExchangeOutbox WHERE Status IN ('Sending','PortalPending','PortalSending') AND AvailableAtUtc<=$now
              UNION ALL SELECT n.Id FROM BlindReviewNotices n JOIN BlindExchanges e ON e.Id=n.ExchangeId
                WHERE n.Status='Sending' AND n.AvailableAtUtc<=$now
                  AND ((n.Ready=1 AND e.Status IN ('Ready','Revealing') AND e.ExpiresAtUtc>$now)
                    OR (n.Ready=0 AND e.Status='Rejected')) AND {BlindNoticeParticipantsEligible}
              UNION ALL SELECT n.Id FROM BlindPairNotices n JOIN BlindExchanges e ON e.Id=n.ExchangeId
                WHERE n.Status='Sending' AND n.AvailableAtUtc<=$now
                  AND e.Status IN ('WaitingPhotos','Review','Ready','Revealing') AND e.ExpiresAtUtc>$now
                  AND {BlindNoticeParticipantsEligible}
              UNION ALL SELECT Id FROM AdminReportAlertOutbox WHERE Status='Sending' AND AvailableAtUtc<=$now
              UNION ALL SELECT Id FROM ConversationRiskAlerts WHERE Status IN ('Pending','Sending') AND AvailableAtUtc<=$now
              UNION ALL SELECT Id FROM BlindRiskAlerts WHERE Status='Sending' AND AvailableAtUtc<=$now
              UNION ALL SELECT Id FROM FeedbackNotificationOutbox WHERE Status IN ('Pending','Sending') AND AvailableAtUtc<=$now
            )
            """, ct, ("$now", Dt(nowUtc)));

    public async Task<bool> DeleteBottleAsync(Guid bottleId, DateTimeOffset deletedAtUtc, CancellationToken ct)
        => await Execute("UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE Id=$id AND IsDeleted=0", ct, ("$d", Dt(deletedAtUtc)), ("$id", Id(bottleId))) > 0;

    public async Task<bool> DeleteBottleWithAuditAsync(Guid bottleId, long adminId, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var changed = await ExecuteInTransactionAsync(db, tx,
            "UPDATE Bottles SET IsDeleted=1,DeletedAt=$at WHERE Id=$id AND IsDeleted=0", ct,
            ("$at", Dt(at)), ("$id", Id(bottleId)));
        if (changed != 1) return false;
        await CancelBottleAlertsInTransactionAsync(db, tx, Id(bottleId), ct);
        await WriteAdminAuditInTransactionAsync(db, tx, adminId, "bottle.delete", Id(bottleId), "管理员软删除瓶子", at, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private static Task<int> CancelBottleAlertsInTransactionAsync(SqliteConnection db, SqliteTransaction tx, string bottleId, CancellationToken ct)
        => ExecuteInTransactionAsync(db, tx,
            """
            UPDATE AdminReportAlertOutbox SET Status='Cancelled' WHERE BottleId=$b AND Status IN ('Pending','Sending','Failed')
              AND (Source<>'story' OR NOT EXISTS(SELECT 1 FROM StorySegmentReports r
                WHERE r.BottleId=$b AND r.Status='Pending' AND r.Reason IN ('minor','violence')))
            """,
            ct, ("$b", bottleId));

    private static Task<int> WriteAdminAuditInTransactionAsync(SqliteConnection db, SqliteTransaction tx,
        long adminId, string action, string target, string details, DateTimeOffset at, CancellationToken ct)
        => ExecuteInTransactionAsync(db, tx,
            "INSERT INTO AdminAudit(AdminUserId,Action,Target,Details,CreatedAtUtc) VALUES($u,$a,$target,$details,$at)", ct,
            ("$u", adminId), ("$a", action), ("$target", target), ("$details", details), ("$at", Dt(at)));

    public async Task AddAuditAsync(long adminUserId, string action, string target, string details, DateTimeOffset createdAtUtc, CancellationToken ct)
        => await Execute("INSERT INTO AdminAudit(AdminUserId,Action,Target,Details,CreatedAtUtc) VALUES($admin,$action,$target,$details,$created)", ct,
            ("$admin", adminUserId), ("$action", action), ("$target", target), ("$details", details), ("$created", Dt(createdAtUtc)));

    public async Task<IReadOnlyList<AdminAuditEntry>> ListAuditAsync(int take, CancellationToken ct)
    {
        var items = new List<AdminAuditEntry>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,AdminUserId,Action,Target,Details,CreatedAtUtc FROM AdminAudit WHERE Action<>'admin.keyring.probe' ORDER BY Id DESC LIMIT $take";
        cmd.Parameters.AddWithValue("$take", take);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new AdminAuditEntry(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), ParseDt(reader.GetString(5))));
        return items;
    }

    public Task<long> AddFeedbackAsync(long userId, string category, string content, DateTimeOffset createdAtUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null)
        => AddFeedbackCoreAsync(userId, category, content, createdAtUtc, ct, adminIds, null);

    public Task<long> SubmitFeedbackDraftAsync(long userId, string content, int messageId, DateTimeOffset createdAtUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds)
        => AddFeedbackCoreAsync(userId, "建议", content, createdAtUtc, ct, adminIds, messageId);

    private async Task<long> AddFeedbackCoreAsync(long userId, string category, string content, DateTimeOffset createdAtUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds, int? messageId)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        UserState? draft = null;
        if (messageId is { } message)
        {
            if (message <= 0) throw new InvalidOperationException("消息编号无效。");
            var existing = await ScalarTextInTransaction(db, tx,
                "SELECT FeedbackId FROM FeedbackMessageReceipts WHERE UserId=$u AND MessageId=$m", ct, ("$u", userId), ("$m", message));
            if (long.TryParse(existing, out var existingId)) return existingId;
            var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
            draft = json is null ? null : JsonSerializer.Deserialize<UserState>(json, JsonOptions);
            if (draft?.IsProvidingFeedback != true) throw new InvalidOperationException("反馈流程已结束。");
        }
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
        if (messageId is { } received && draft is not null)
        {
            draft.IsProvidingFeedback = false;
            draft.FeedbackDraftId = null;
            await ExecuteInTransactionAsync(db, tx, "INSERT INTO FeedbackMessageReceipts(UserId,MessageId,FeedbackId) VALUES($u,$m,$id); UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
                ("$u", userId), ("$m", received), ("$id", id), ("$j", JsonSerializer.Serialize(draft, JsonOptions)));
        }
        foreach (var adminId in (adminIds ?? []).Where(x => x > 0).Distinct())
        {
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx,
                """
                INSERT OR IGNORE INTO FeedbackNotificationOutbox(AdminUserId,FeedbackId,AvailableAtUtc)
                VALUES($admin,$id,MAX($now,COALESCE((SELECT strftime('%Y-%m-%dT%H:%M:%f0000+00:00',SentAtUtc,'+1 minute') FROM FeedbackNotificationOutbox WHERE AdminUserId=$admin AND Status='Sent' ORDER BY SentAtUtc DESC LIMIT 1),$now)))
                """, ct, ("$admin", adminId), ("$id", id), ("$now", Dt(createdAtUtc)));
        }
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task<IReadOnlyList<FeedbackNotification>> GetDueFeedbackNotificationsAsync(DateTimeOffset now, int take, CancellationToken ct)
    {
        var result = new List<FeedbackNotification>();
        await using var db = await Connected(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT o.Id,o.AdminUserId,o.FeedbackId FROM FeedbackNotificationOutbox o
            WHERE o.Status IN ('Pending','Sending') AND o.AvailableAtUtc<=$now
              AND EXISTS(SELECT 1 FROM Feedback f WHERE f.Id=o.FeedbackId AND f.IsResolved=0)
              AND NOT EXISTS(SELECT 1 FROM FeedbackNotificationOutbox p WHERE p.AdminUserId=o.AdminUserId
                AND p.Id<>o.Id AND ((p.Status='Sent' AND p.SentAtUtc>$cutoff)
                  OR (p.Status='Sending' AND p.AvailableAtUtc>$now)))
              AND NOT EXISTS(SELECT 1 FROM FeedbackNotificationOutbox p JOIN Feedback f ON f.Id=p.FeedbackId
                WHERE p.AdminUserId=o.AdminUserId AND p.Id<o.Id AND p.Status IN ('Pending','Sending')
                  AND p.AvailableAtUtc<=$now AND f.IsResolved=0)
            ORDER BY o.Id LIMIT $take
            """;
        Add(cmd, ("$now", Dt(now)), ("$cutoff", Dt(now.AddMinutes(-1))), ("$take", Math.Clamp(take, 1, 100)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        return result;
    }
    public async Task<bool> TryClaimFeedbackNotificationAsync(long id, DateTimeOffset now, CancellationToken ct)
    {
        await Execute("""
            UPDATE FeedbackNotificationOutbox SET Status='Failed'
            WHERE Id=$id AND Status IN ('Pending','Sending') AND Attempts>=5 AND AvailableAtUtc<=$now
            """, ct, ("$id", id), ("$now", Dt(now)));
        return await Execute("""
            UPDATE FeedbackNotificationOutbox AS o SET Status='Sending',Attempts=Attempts+1,AvailableAtUtc=$lease
            WHERE o.Id=$id AND o.Status IN ('Pending','Sending') AND o.Attempts<5 AND o.AvailableAtUtc<=$now
              AND EXISTS(SELECT 1 FROM Feedback f WHERE f.Id=o.FeedbackId AND f.IsResolved=0)
              AND NOT EXISTS(SELECT 1 FROM FeedbackNotificationOutbox p WHERE p.AdminUserId=o.AdminUserId
                AND p.Id<>o.Id AND ((p.Status='Sent' AND p.SentAtUtc>$cutoff)
                  OR (p.Status='Sending' AND p.AvailableAtUtc>$now)))
              AND NOT EXISTS(SELECT 1 FROM FeedbackNotificationOutbox p JOIN Feedback f ON f.Id=p.FeedbackId
                WHERE p.AdminUserId=o.AdminUserId AND p.Id<o.Id AND p.Status IN ('Pending','Sending')
                  AND p.AvailableAtUtc<=$now AND f.IsResolved=0)
            """, ct, ("$id", id), ("$now", Dt(now)), ("$cutoff", Dt(now.AddMinutes(-1))),
            ("$lease", Dt(now.AddMinutes(10)))) > 0;
    }
    public async Task CompleteFeedbackNotificationAsync(long id, CancellationToken ct)
        => await Execute("UPDATE FeedbackNotificationOutbox SET Status='Sent',SentAtUtc=$now WHERE Id=$id AND Status='Sending'", ct,
            ("$id", id), ("$now", Dt(DateTimeOffset.UtcNow)));
    public async Task FailFeedbackNotificationAsync(long id, CancellationToken ct)
        => await Execute("UPDATE FeedbackNotificationOutbox SET Status='Failed' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));
    public async Task RetryFeedbackNotificationAsync(long id, DateTimeOffset now, CancellationToken ct)
        => await Execute("UPDATE FeedbackNotificationOutbox SET Status=CASE WHEN Attempts>=5 THEN 'Failed' ELSE 'Pending' END,AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct,
            ("$id", id), ("$next", Dt(now.AddMinutes(5))));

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

    public async Task<bool> ResolveFeedbackWithAuditAsync(long feedbackId, long adminId, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var changed = await ExecuteInTransactionAsync(db, tx,
            "UPDATE Feedback SET IsResolved=1,ResolvedBy=$u,ResolvedAtUtc=$at WHERE Id=$id AND IsResolved=0", ct,
            ("$u", adminId), ("$at", Dt(at)), ("$id", feedbackId));
        if (changed != 1) return false;
        await ExecuteInTransactionAsync(db, tx, """
            UPDATE FeedbackNotificationOutbox SET Status='Cancelled'
            WHERE FeedbackId=$id AND Status IN ('Pending','Sending','Failed')
            """, ct, ("$id", feedbackId));
        await WriteAdminAuditInTransactionAsync(db, tx, adminId, "feedback.resolve", feedbackId.ToString(), "标记反馈已处理", at, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> AddConversationReportAsync(long reporterUserId, Guid messageId, string reason, DateTimeOffset reportedAtUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null)
    {
        if (reporterUserId <= 0 || messageId == Guid.Empty || reason is not ("minor" or "violence" or "harassment" or "other")) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        reportedAtUtc = _transactionClock?.UtcNow ?? reportedAtUtc;
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Bans WHERE UserId=$u AND UntilUtc>$at", ct,
            ("$u", reporterUserId), ("$at", Dt(reportedAtUtc))) != 0) return false;
        if (await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM MessageReports WHERE MessageId=$id AND ReporterUserId=$u
              AND Status NOT IN ('Pending','Superseded')
            """, ct, ("$id", Id(messageId)), ("$u", reporterUserId)) != 0) return false;
        var inserted = await ExecuteInTransactionAsync(db, tx, """
            INSERT OR IGNORE INTO MessageReports(MessageId,ThreadId,ReporterUserId,Reason,ReportedAtUtc)
            SELECT m.Id,m.ThreadId,$u,$r,$t FROM Messages m WHERE m.Id=$id AND m.ToUserId=$u AND m.IsDeleted=0
            """, ct, ("$u", reporterUserId), ("$r", reason), ("$t", Dt(reportedAtUtc)), ("$id", Id(messageId)));
        var firstReport = inserted == 1;
        if (inserted == 0 && reason is "minor" or "violence")
        {
            var superseded = await ExecuteInTransactionAsync(db, tx, """
                UPDATE MessageReports SET Status='Superseded'
                WHERE MessageId=$id AND ReporterUserId=$u AND Status='Pending' AND Reason NOT IN ('minor','violence')
                  AND EXISTS(SELECT 1 FROM Messages m WHERE m.Id=$id AND m.ToUserId=$u AND m.IsDeleted=0)
                """, ct, ("$u", reporterUserId), ("$id", Id(messageId)));
            if (superseded == 1)
            {
                await ExecuteInTransactionAsync(db, tx, """
                    UPDATE ConversationRiskAlerts SET Status='Cancelled' WHERE Status IN ('Pending','Sending','Failed')
                      AND ReportId IN (SELECT Id FROM MessageReports WHERE MessageId=$id AND ReporterUserId=$u AND Status='Superseded')
                    """, ct, ("$id", Id(messageId)), ("$u", reporterUserId));
                inserted = await ExecuteInTransactionAsync(db, tx, """
                    INSERT INTO MessageReports(MessageId,ThreadId,ReporterUserId,Reason,ReportedAtUtc)
                    SELECT Id,ThreadId,$u,$r,$t FROM Messages WHERE Id=$id AND ToUserId=$u AND IsDeleted=0
                    """, ct, ("$u", reporterUserId), ("$r", reason), ("$t", Dt(reportedAtUtc)), ("$id", Id(messageId)));
            }
        }
        if (firstReport)
            await ExecuteInTransactionAsync(db, tx, """
                INSERT INTO ProductEvents(UserId,EventName,BottleId,OccurredAtUtc)
                SELECT $u,'report',t.BottleId,$at FROM Messages m JOIN Threads t ON t.Id=m.ThreadId WHERE m.Id=$id
                """, ct, ("$u", reporterUserId), ("$at", Dt(reportedAtUtc)), ("$id", Id(messageId)));
        if (inserted == 1 && reason is "minor" or "violence")
            foreach (var adminId in (adminIds ?? []).Where(id => id > 0).Distinct())
                await ExecuteInTransactionAsync(db, tx, """
                    INSERT OR IGNORE INTO ConversationRiskAlerts(ReportId,MessageId,AdminUserId,Reason,CreatedAtUtc,AvailableAtUtc)
                    SELECT Id,MessageId,$admin,Reason,$at,$at FROM MessageReports
                    WHERE MessageId=$message AND ReporterUserId=$reporter AND Status='Pending' AND Reason=$reason
                    """, ct, ("$message", Id(messageId)), ("$reporter", reporterUserId), ("$admin", adminId), ("$reason", reason), ("$at", Dt(reportedAtUtc)));
        await tx.CommitAsync(ct);
        return inserted == 1;
    }

    public async Task<IReadOnlyList<ConversationRiskAlert>> GetDueConversationAlertsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var result = new List<ConversationRiskAlert>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,AdminUserId,MessageId,Reason FROM ConversationRiskAlerts WHERE Status IN ('Pending','Sending') AND AvailableAtUtc<=$now ORDER BY AvailableAtUtc,Id LIMIT 50";
        Add(cmd, ("$now", Dt(now)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), reader.GetInt64(1), Guid.Parse(reader.GetString(2)), reader.GetString(3)));
        return result;
    }

    public async Task<bool> TryClaimConversationAlertAsync(long id, DateTimeOffset now, CancellationToken ct)
    {
        await Execute("UPDATE ConversationRiskAlerts SET Status='Failed' WHERE Id=$id AND Status IN ('Pending','Sending') AND Attempts>=5 AND AvailableAtUtc<=$now", ct, ("$id", id), ("$now", Dt(now)));
        return await Execute("UPDATE ConversationRiskAlerts SET Status='Sending',Attempts=Attempts+1,AvailableAtUtc=$lease WHERE Id=$id AND Status IN ('Pending','Sending') AND Attempts<5 AND AvailableAtUtc<=$now AND EXISTS(SELECT 1 FROM MessageReports r WHERE r.Id=ConversationRiskAlerts.ReportId AND r.Status='Pending')", ct,
            ("$id", id), ("$now", Dt(now)), ("$lease", Dt(now.AddMinutes(5)))) == 1;
    }

    public async Task<bool> CanDeliverConversationAlertAsync(long id, CancellationToken ct)
        => await ScalarInt("""
            SELECT COUNT(*) FROM ConversationRiskAlerts a JOIN MessageReports r ON r.Id=a.ReportId
            WHERE a.Id=$id AND a.Status='Sending' AND r.Status='Pending' AND r.Reason=a.Reason
            """, ct, ("$id", id)) == 1;

    public async Task CompleteConversationAlertAsync(long id, CancellationToken ct)
        => await Execute("UPDATE ConversationRiskAlerts SET Status='Sent' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));

    public async Task RetryConversationAlertAsync(long id, DateTimeOffset now, CancellationToken ct)
        => await Execute("UPDATE ConversationRiskAlerts SET Status=CASE WHEN Attempts>=5 THEN 'Failed' ELSE 'Pending' END,AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct,
            ("$id", id), ("$next", Dt(now.AddMinutes(5))));

    public async Task<IReadOnlyList<AdminConversationReport>> ListConversationReportsAsync(int skip, int take, CancellationToken ct)
    {
        var items = new List<AdminConversationReport>();
        await using var db = await Connected(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT r.Id,m.Id,m.ThreadId,b.BottleNo,m.FromUserId,r.ReporterUserId,r.Reason,m.Content,r.ReportedAtUtc FROM MessageReports r JOIN Messages m ON m.Id=r.MessageId JOIN Threads t ON t.Id=m.ThreadId JOIN Bottles b ON b.Id=t.BottleId WHERE r.Status='Pending' ORDER BY r.Id LIMIT $take OFFSET $skip";
        Add(cmd, ("$take", take), ("$skip", skip)); await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new AdminConversationReport(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)), reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetString(6), reader.GetString(7), ParseDt(reader.GetString(8))));
        return items;
    }

    public async Task<bool> ResolveConversationReportAsync(long reportId, long reviewerUserId, bool deleteMessage, DateTimeOffset reviewedAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct); await using var tx = db.BeginTransaction(deferred: false);
        string? messageId = null;
        await using (var find = db.CreateCommand())
        {
            find.Transaction = tx; find.CommandText = "SELECT MessageId FROM MessageReports WHERE Id=$id AND Status='Pending'"; find.Parameters.AddWithValue("$id", reportId);
            messageId = await find.ExecuteScalarAsync(ct) as string;
        }
        if (messageId is null) { await tx.RollbackAsync(ct); return false; }
        if (deleteMessage)
        {
            await using var redact = db.CreateCommand(); redact.Transaction = tx;
            redact.CommandText = "UPDATE Messages SET Content='[内容已被管理员删除]',IsDeleted=1 WHERE Id=$id"; redact.Parameters.AddWithValue("$id", messageId); await redact.ExecuteNonQueryAsync(ct);
            await ExecuteInTransactionAsync(db, tx, "UPDATE ConversationMessageOutbox SET Status='Cancelled' WHERE MessageId=$id AND Status IN ('Pending','Sending')", ct, ("$id", messageId));
        }
        await using (var resolve = db.CreateCommand())
        {
            resolve.Transaction = tx; resolve.CommandText = "UPDATE MessageReports SET Status=$s,ReviewedBy=$u,ReviewedAtUtc=$t WHERE MessageId=$m AND Status='Pending' AND ($delete=1 OR Id=$id)";
            Add(resolve, ("$s", deleteMessage ? "Deleted" : "Retained"), ("$u", reviewerUserId), ("$t", Dt(reviewedAtUtc)), ("$m", messageId), ("$delete", deleteMessage ? 1 : 0), ("$id", reportId)); await resolve.ExecuteNonQueryAsync(ct);
        }
        await ExecuteInTransactionAsync(db, tx, """
            UPDATE ConversationRiskAlerts SET Status='Cancelled' WHERE MessageId=$id AND Status IN ('Pending','Sending','Failed')
              AND NOT EXISTS(SELECT 1 FROM MessageReports r WHERE r.Id=ConversationRiskAlerts.ReportId AND r.Status='Pending')
            """, ct, ("$id", messageId));
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO AdminAudit(AdminUserId,Action,Target,Details,CreatedAtUtc) VALUES($u,$a,$target,$details,$at)", ct,
            ("$u", reviewerUserId), ("$a", deleteMessage ? "message.delete" : "message.retain"), ("$target", reportId.ToString()),
            ("$details", "审核匿名会话消息举报"), ("$at", Dt(reviewedAtUtc)));
        await tx.CommitAsync(ct); return true;
    }

    public async Task<IReadOnlyList<CompletedStoryEntry>> ListCompletedAsync(long userId, DateTimeOffset nowUtc, int take, int skip, CancellationToken ct)
    {
        var result = new List<CompletedStoryEntry>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT s.BottleId,b.BottleNo,s.SegmentCount,s.LastSegmentAtUtc
            FROM StoryBottles s JOIN Bottles b ON b.Id=s.BottleId
            WHERE b.IsDeleted=0 AND b.CreatedAt<=$now AND (s.IsClosed=1 OR s.LastSegmentAtUtc<=$cutoff)
              AND EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=s.BottleId AND p.AuthorUserId=$u)
              AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=s.BottleId)
              AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=s.BottleId AND r.Status='Pending')
              AND NOT EXISTS(SELECT 1 FROM StorySegments p JOIN Blocks x
                ON (x.BlockerUserId=$u AND x.BlockedUserId=p.AuthorUserId)
                OR (x.BlockedUserId=$u AND x.BlockerUserId=p.AuthorUserId) WHERE p.BottleId=s.BottleId)
              AND NOT EXISTS(SELECT 1 FROM StorySegments p JOIN UserStates u ON u.UserId IN ($u,p.AuthorUserId)
                WHERE p.BottleId=s.BottleId AND NOT user_state_valid(u.Json,u.UserId))
              AND NOT EXISTS(SELECT 1 FROM StorySegments p JOIN UserStates u ON u.UserId IN ($u,p.AuthorUserId),
                json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedUserIds') j
                WHERE p.BottleId=s.BottleId AND j.type='integer'
                  AND j.value=CASE WHEN u.UserId=$u THEN p.AuthorUserId ELSE $u END AND p.AuthorUserId<>$u)
              AND NOT EXISTS(SELECT 1 FROM StorySegments p JOIN Bans n ON n.UserId=p.AuthorUserId
                WHERE p.BottleId=s.BottleId AND n.UntilUtc>$now)
            ORDER BY s.LastSegmentAtUtc DESC,s.BottleId LIMIT $take OFFSET $skip
            """;
        Add(cmd, ("$u", userId), ("$now", Dt(nowUtc)), ("$cutoff", Dt(nowUtc.AddDays(-7))),
            ("$take", Math.Clamp(take, 1, 6)), ("$skip", Math.Clamp(skip, 0, 50_000)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new CompletedStoryEntry(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetInt32(2), ParseDt(reader.GetString(3))));
        return result;
    }

    public async Task<StorySnapshot?> GetAuthorizedAsync(Guid bottleId, long userId, bool completedOnly, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (userId <= 0) return null;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        nowUtc = _transactionClock?.UtcNow ?? nowUtc;
        await EnqueueExpiredStoryCompletionsAsync(db, tx, nowUtc, bottleId, ct);
        var authorized = await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM StoryBottles s JOIN Bottles b ON b.Id=s.BottleId
            WHERE s.BottleId=$b AND b.IsDeleted=0 AND ($completed=0 OR s.IsClosed=1)
              AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
              AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
              AND (EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=b.Id AND p.AuthorUserId=$u)
                OR (s.IsClosed=0 AND EXISTS(SELECT 1 FROM Pickups p WHERE p.BottleId=b.Id AND p.PickerUserId=$u)))
              AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UntilUtc>$now AND
                (n.UserId=$u OR EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=b.Id AND p.AuthorUserId=n.UserId)))
              AND NOT EXISTS(SELECT 1 FROM Blocks x JOIN StorySegments p ON
                (x.BlockerUserId=$u AND x.BlockedUserId=p.AuthorUserId) OR
                (x.BlockedUserId=$u AND x.BlockerUserId=p.AuthorUserId) WHERE p.BottleId=b.Id)
              AND NOT EXISTS(SELECT 1 FROM StorySegments p JOIN UserStates u ON u.UserId IN ($u,p.AuthorUserId)
                WHERE p.BottleId=b.Id AND NOT user_state_valid(u.Json,u.UserId))
              AND NOT EXISTS(SELECT 1 FROM StorySegments p JOIN UserStates u ON u.UserId IN ($u,p.AuthorUserId),
                json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedUserIds') j
                WHERE p.BottleId=b.Id AND j.type='integer'
                  AND j.value=CASE WHEN u.UserId=$u THEN p.AuthorUserId ELSE $u END AND p.AuthorUserId<>$u)
            """, ct, ("$b", Id(bottleId)), ("$u", userId), ("$completed", completedOnly ? 1 : 0), ("$now", Dt(nowUtc))) == 1;
        var story = authorized ? await ReadStoryAsync(db, tx, bottleId, ct) : null;
        await tx.CommitAsync(ct);
        return story;
    }

    public async Task<StorySnapshot?> GetAsync(Guid bottleId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        await EnqueueExpiredStoryCompletionsAsync(db, (SqliteTransaction)tx, nowUtc, bottleId, ct);
        await using (var expire = db.CreateCommand())
        {
            expire.Transaction = tx;
            expire.CommandText = "UPDATE StoryBottles SET IsClosed=1 WHERE BottleId=$b AND IsClosed=0 AND LastSegmentAtUtc <= $cutoff";
            Add(expire, ("$b", Id(bottleId)), ("$cutoff", Dt(nowUtc.AddDays(-7))));
            await expire.ExecuteNonQueryAsync(ct);
        }
        var snapshot = await ReadStoryAsync(db, (SqliteTransaction)tx, bottleId, ct);
        await tx.CommitAsync(ct);
        return snapshot;
    }

    public async Task AppendDraftAsync(Guid bottleId, long userId, string line, DateTimeOffset nowUtc, CancellationToken ct, Guid? draftId = null, int? messageId = null)
    {
        var addition = (line ?? "").Trim();
        if (addition.Length == 0) throw new InvalidOperationException("续写内容不能为空。");
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Bans WHERE UserId=$u AND UntilUtc>$at", ct, ("$u", userId), ("$at", Dt(nowUtc))) != 0)
            throw new InvalidOperationException("封禁期间不能续写接龙。");
        await EnqueueExpiredStoryCompletionsAsync(db, tx, nowUtc, bottleId, ct);
        var authorText = await ScalarTextInTransaction(db, tx,
            "SELECT s.AuthorUserId FROM StoryBottles s JOIN Bottles b ON b.Id=s.BottleId WHERE s.BottleId=$b AND s.IsClosed=0 AND s.LastSegmentAtUtc>$cutoff AND b.IsDeleted=0 AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id) AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')",
            ct, ("$b", Id(bottleId)), ("$cutoff", Dt(nowUtc.AddDays(-7))));
        if (!long.TryParse(authorText, out var authorId) || authorId <= 0) throw new InvalidOperationException("接龙已结束或故事不存在。");
        if (await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM Pickups WHERE PickerUserId=$u AND BottleId=$b
              AND NOT EXISTS(SELECT 1 FROM StorySegments s WHERE s.BottleId=$b AND s.AuthorUserId=$u)
            """, ct, ("$u", userId), ("$b", Id(bottleId))) != 1)
            throw new InvalidOperationException("请先捞到接龙，且每人只能参与一次。");
        var blocked = await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM Blocks WHERE (BlockerUserId=$u AND BlockedUserId=$a) OR (BlockerUserId=$a AND BlockedUserId=$u)", ct,
            ("$u", userId), ("$a", authorId));
        if (blocked > 0) throw new InvalidOperationException("你与接龙作者之间存在拉黑关系，不能参与续写。");
        var participantBlocks = await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM StorySegments s JOIN Blocks b ON (b.BlockerUserId=$u AND b.BlockedUserId=s.AuthorUserId) OR (b.BlockedUserId=$u AND b.BlockerUserId=s.AuthorUserId) WHERE s.BottleId=$b", ct,
            ("$u", userId), ("$b", Id(bottleId)));
        if (participantBlocks > 0) throw new InvalidOperationException("你与接龙参与者之间存在拉黑关系，不能继续操作。");
        if (await HasLegacyStoryBlockAsync(db, tx, bottleId, userId, ct))
            throw new InvalidOperationException("你与接龙参与者之间存在拉黑关系，不能继续操作。");
        await EnsureStoryParticipantsNotBannedAsync(db, tx, bottleId, nowUtc, ct);

        var stateJson = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var state = stateJson is null ? null : JsonSerializer.Deserialize<UserState>(stateJson, JsonOptions);
        if (state is null || !state.IsContinuingStory || state.StoryBottleId != bottleId)
            throw new InvalidOperationException("当前没有待续写的接龙。");
        if (draftId is { } expected && state.StoryDraftId != expected)
            throw new InvalidOperationException("此接龙草稿已失效。");
        if (state.StoryDraftId is null) throw new InvalidOperationException("接龙草稿已失效。");
        if (!await ClaimDraftMessageAsync(db, tx, userId, state.StoryDraftId.Value, messageId, nowUtc, ct)) return;
        var next = string.IsNullOrWhiteSpace(state.StoryDraft) ? addition : state.StoryDraft + "\n" + addition;
        if (next.Length > 500) throw new InvalidOperationException("每段接龙最多 500 字。");
        state.StoryDraft = next;
        await ExecuteInTransactionAsync(db, tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
            ("$j", JsonSerializer.Serialize(state, JsonOptions)), ("$u", userId));
        await tx.CommitAsync(ct);
    }

    private static async Task EnsureStoryParticipantsNotBannedAsync(SqliteConnection db, SqliteTransaction tx, Guid bottleId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var count = await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM StorySegments s JOIN Bans n ON n.UserId=s.AuthorUserId WHERE s.BottleId=$b AND n.UntilUtc>$at",
            ct, ("$b", Id(bottleId)), ("$at", Dt(nowUtc)));
        if (count > 0) throw new InvalidOperationException("接龙暂不可用。");
    }

    private static async Task EnsureStoryNotHeldAsync(SqliteConnection db, SqliteTransaction tx, Guid bottleId, CancellationToken ct)
    {
        var held = await ScalarIntInTransaction(db, tx, """
            SELECT (SELECT COUNT(*) FROM BottleModerationHolds WHERE BottleId=$b) +
                   (SELECT COUNT(*) FROM StorySegmentReports WHERE BottleId=$b AND Status='Pending') +
                   (SELECT COUNT(*) FROM Bottles WHERE Id=$b AND IsDeleted<>0)
            """, ct, ("$b", Id(bottleId)));
        if (held != 0) throw new InvalidOperationException("接龙正在审核或已删除，暂不能续写。");
    }

    private static async Task<bool> HasLegacyStoryBlockAsync(SqliteConnection db, SqliteTransaction tx, Guid bottleId, long userId, CancellationToken ct)
        => await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM StorySegments p JOIN UserStates u ON u.UserId IN ($u,p.AuthorUserId)
            WHERE p.BottleId=$b AND
              (NOT user_state_valid(u.Json,u.UserId) OR EXISTS(
                SELECT 1 FROM json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedUserIds') j
                WHERE p.AuthorUserId<>$u AND j.type='integer'
                  AND j.value=CASE WHEN u.UserId=$u THEN p.AuthorUserId ELSE $u END))
            """, ct, ("$b", Id(bottleId)), ("$u", userId)) != 0;

    public Task<StorySnapshot> SubmitDraftAsync(Guid bottleId, long userId, Guid draftId, string content, DateTimeOffset nowUtc, CancellationToken ct)
        => AppendStoryAsync(bottleId, userId, content, nowUtc, ct, draftId);

    public async Task<Guid?> FindSubmittedDraftAsync(long userId, Guid draftId, CancellationToken ct)
    {
        var id = await ScalarText("SELECT BottleId FROM StorySubmissionReceipts WHERE UserId=$u AND DraftId=$d", ct,
            ("$u", userId), ("$d", Id(draftId)));
        return id is null ? null : Guid.Parse(id);
    }

    public async Task<bool> RebaseDraftAsync(long userId, Guid draftId, int expectedSegmentCount, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (userId <= 0 || draftId == Guid.Empty || expectedSegmentCount is < 1 or >= 5) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var state = json is null ? null : JsonSerializer.Deserialize<UserState>(json, JsonOptions);
        if (state?.IsContinuingStory != true || state.StoryDraftId != draftId || state.StoryBottleId is not { } bottleId) return false;
        if (await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM Bottles b WHERE b.Id=$b AND b.IsDeleted=0
              AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
              AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
            """, ct, ("$b", Id(bottleId))) != 1) return false;
        var story = await ReadStoryAsync(db, tx, bottleId, ct);
        if (story is null || story.IsClosed || story.Segments.Count != expectedSegmentCount ||
            story.LastSegmentAtUtc <= nowUtc.AddDays(-7) || story.ParticipantIds.Contains(userId)) return false;
        var eligible = await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM Pickups WHERE PickerUserId=$u AND BottleId=$b
            AND NOT EXISTS(SELECT 1 FROM Bans WHERE UserId=$u AND UntilUtc>$at)
            AND NOT EXISTS(SELECT 1 FROM StorySegments s JOIN Bans n ON n.UserId=s.AuthorUserId
                WHERE s.BottleId=$b AND n.UntilUtc>$at)
            AND NOT EXISTS(SELECT 1 FROM StorySegments s JOIN Blocks x ON
                (x.BlockerUserId=$u AND x.BlockedUserId=s.AuthorUserId) OR
                (x.BlockedUserId=$u AND x.BlockerUserId=s.AuthorUserId) WHERE s.BottleId=$b)
            """, ct, ("$u", userId), ("$b", Id(bottleId)), ("$at", Dt(nowUtc)));
        if (eligible == 0) return false;
        if (await HasLegacyStoryBlockAsync(db, tx, bottleId, userId, ct)) return false;
        state.StoryDraftSegmentCount = expectedSegmentCount;
        await ExecuteInTransactionAsync(db, tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
            ("$j", JsonSerializer.Serialize(state, JsonOptions)), ("$u", userId));
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> CancelDraftAsync(long userId, Guid draftId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var state = json is null ? null : JsonSerializer.Deserialize<UserState>(json, JsonOptions);
        if (state?.IsContinuingStory != true || (state.StoryDraftId ?? Guid.Empty) != draftId) return false;
        state.IsContinuingStory = false;
        state.StoryBottleId = null;
        state.StoryDraftId = null;
        state.StoryDraftSegmentCount = null;
        state.StoryDraft = "";
        await ExecuteInTransactionAsync(db, tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
            ("$j", JsonSerializer.Serialize(state, JsonOptions)), ("$u", userId));
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<StorySnapshot> AppendStoryAsync(Guid bottleId, long userId, string content, DateTimeOffset nowUtc, CancellationToken ct, Guid expectedDraftId)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        await EnsureStoryNotHeldAsync(db, tx, bottleId, ct);
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM Bans WHERE UserId=$u AND UntilUtc>$at", ct, ("$u", userId), ("$at", Dt(nowUtc))) != 0)
            throw new InvalidOperationException("封禁期间不能续写接龙。");
        var stateJson = await ScalarTextInTransaction(db, (SqliteTransaction)tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var draftState = stateJson is null ? null : JsonSerializer.Deserialize<UserState>(stateJson, JsonOptions);
        if (draftState is null || !draftState.IsContinuingStory || draftState.StoryBottleId != bottleId || draftState.StoryDraft.Trim() != content.Trim())
            throw new InvalidOperationException("接龙草稿已变化或已提交，请重新打开后再试。");
        if (expectedDraftId == Guid.Empty || draftState.StoryDraftId != expectedDraftId)
            throw new InvalidOperationException("此接龙草稿已失效。");
        await EnqueueExpiredStoryCompletionsAsync(db, (SqliteTransaction)tx, nowUtc, bottleId, ct);
        await using (var expire = db.CreateCommand())
        {
            expire.Transaction = (SqliteTransaction)tx;
            expire.CommandText = "UPDATE StoryBottles SET IsClosed=1 WHERE BottleId=$b AND IsClosed=0 AND LastSegmentAtUtc <= $cutoff";
            Add(expire, ("$b", Id(bottleId)), ("$cutoff", Dt(nowUtc.AddDays(-7))));
            await expire.ExecuteNonQueryAsync(ct);
        }

        var current = await ReadStoryAsync(db, (SqliteTransaction)tx, bottleId, ct)
            ?? throw new InvalidOperationException("接龙故事不存在。");
        if (current.IsClosed) throw new InvalidOperationException("这条接龙已结束，不能再续写。");
        if (draftState.StoryDraftSegmentCount != current.Segments.Count)
            throw new InvalidOperationException("故事版本已变化，草稿未提交。请在草稿按钮中查看最新故事并确认版本。");
        if (nowUtc < current.LastSegmentAtUtc)
            throw new InvalidOperationException("服务器时间早于上一段续写时间，请稍后重试。");
        if (current.OriginalAuthorUserId == userId) throw new InvalidOperationException("接龙瓶作者不能续写自己的故事。");
        if (current.ParticipantIds.Contains(userId)) throw new InvalidOperationException("你已经参与过这条接龙，每人只能续写一次。");
        var recentContinuations = await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM StorySegments WHERE AuthorUserId=$u AND Sequence>1 AND CreatedAtUtc>$since AND CreatedAtUtc<=$now",
            ct, ("$u", userId), ("$since", Dt(nowUtc.AddHours(-1))), ("$now", Dt(nowUtc)));
        if (recentContinuations >= 5) throw new InvalidOperationException("每小时最多提交 5 次接龙续写，请稍后再试。");
        await using (var eligibility = db.CreateCommand())
        {
            eligibility.Transaction = (SqliteTransaction)tx;
            eligibility.CommandText = "SELECT 1 FROM Pickups WHERE PickerUserId=$u AND BottleId=$b";
            Add(eligibility, ("$u", userId), ("$b", Id(bottleId)));
            if (await eligibility.ExecuteScalarAsync(ct) is null) throw new InvalidOperationException("请先捞到这条接龙，再参与续写。");
        }
        var blocked = await ScalarIntInTransaction(db, (SqliteTransaction)tx,
            "SELECT COUNT(*) FROM Blocks WHERE (BlockerUserId=$u AND BlockedUserId=$a) OR (BlockerUserId=$a AND BlockedUserId=$u)", ct,
            ("$u", userId), ("$a", current.OriginalAuthorUserId));
        if (blocked > 0) throw new InvalidOperationException("你与接龙作者之间存在拉黑关系，不能参与续写。");
        var participantBlocks = await ScalarIntInTransaction(db, (SqliteTransaction)tx,
            "SELECT COUNT(*) FROM StorySegments s JOIN Blocks b ON (b.BlockerUserId=$u AND b.BlockedUserId=s.AuthorUserId) OR (b.BlockedUserId=$u AND b.BlockerUserId=s.AuthorUserId) WHERE s.BottleId=$b", ct,
            ("$u", userId), ("$b", Id(bottleId)));
        if (participantBlocks > 0) throw new InvalidOperationException("你与接龙参与者之间存在拉黑关系，不能继续操作。");
        if (await HasLegacyStoryBlockAsync(db, tx, bottleId, userId, ct))
            throw new InvalidOperationException("你与接龙参与者之间存在拉黑关系，不能继续操作。");
        await EnsureStoryParticipantsNotBannedAsync(db, (SqliteTransaction)tx, bottleId, nowUtc, ct);
        if (string.IsNullOrWhiteSpace(content) || content.Trim().Length > 500)
            throw new InvalidOperationException("每段接龙必须为 1–500 字。");

        var sequence = current.Segments.Count + 1;
        await using (var add = db.CreateCommand())
        {
            add.Transaction = (SqliteTransaction)tx;
            add.CommandText = "INSERT INTO StorySegments(BottleId,Sequence,AuthorUserId,Content,CreatedAtUtc) VALUES($b,$s,$u,$c,$t)";
            Add(add, ("$b", Id(bottleId)), ("$s", sequence), ("$u", userId), ("$c", content.Trim()), ("$t", Dt(nowUtc)));
            await add.ExecuteNonQueryAsync(ct);
        }
        await using (var update = db.CreateCommand())
        {
            update.Transaction = (SqliteTransaction)tx;
            update.CommandText = "UPDATE StoryBottles SET SegmentCount=$s,LastSegmentAtUtc=$t,IsClosed=CASE WHEN $s>=5 THEN 1 ELSE 0 END WHERE BottleId=$b AND IsClosed=0";
            Add(update, ("$s", sequence), ("$t", Dt(nowUtc)), ("$b", Id(bottleId)));
            if (await update.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("接龙状态已变化，请重新打开故事后再试。");
        }
        await using (var evt = db.CreateCommand())
        {
            evt.Transaction = (SqliteTransaction)tx;
            evt.CommandText = "INSERT INTO ProductEvents(UserId,EventName,BottleId,OccurredAtUtc) VALUES($u,'story_continue',$b,$at)";
            Add(evt, ("$u", userId), ("$b", Id(bottleId)), ("$at", Dt(nowUtc)));
            await evt.ExecuteNonQueryAsync(ct);
        }
        if (sequence >= 5) await EnqueueStoryCompletionAsync(db, (SqliteTransaction)tx, bottleId, nowUtc, ct);
        if (draftState is not null)
        {
            await ExecuteInTransactionAsync(db, tx, "INSERT INTO StorySubmissionReceipts(UserId,DraftId,BottleId,CreatedAtUtc) VALUES($u,$d,$b,$at)", ct,
                ("$u", userId), ("$d", Id(expectedDraftId)), ("$b", Id(bottleId)), ("$at", Dt(nowUtc)));
            draftState.IsContinuingStory = false;
            draftState.StoryBottleId = null;
            draftState.StoryDraftId = null;
            draftState.StoryDraftSegmentCount = null;
            draftState.StoryDraft = "";
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
                ("$j", JsonSerializer.Serialize(draftState, JsonOptions)), ("$u", userId));
        }
        var result = await ReadStoryAsync(db, (SqliteTransaction)tx, bottleId, ct)
            ?? throw new InvalidOperationException("接龙保存失败。");
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task CloseExpiredAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        await EnqueueExpiredStoryCompletionsAsync(db, (SqliteTransaction)tx, nowUtc, null, ct);
        await ExecuteInTransactionAsync(db, tx, """
            DELETE FROM UserRateLimits WHERE rowid IN (
              SELECT rowid FROM UserRateLimits WHERE WindowStartedAtUtc<$rateCutoff ORDER BY WindowStartedAtUtc LIMIT 1000
            );
            DELETE FROM DraftMessageReceipts WHERE rowid IN (
              SELECT rowid FROM DraftMessageReceipts WHERE CreatedAtUtc<$cutoff ORDER BY CreatedAtUtc LIMIT 1000);
            DELETE FROM PickupMessageReceipts WHERE rowid IN (
              SELECT rowid FROM PickupMessageReceipts WHERE CreatedAtUtc<$cutoff ORDER BY CreatedAtUtc LIMIT 1000);
            DELETE FROM EmptyPickupMessageReceipts WHERE rowid IN (
              SELECT rowid FROM EmptyPickupMessageReceipts WHERE CreatedAtUtc<$cutoff ORDER BY CreatedAtUtc LIMIT 1000);
            DELETE FROM CooldownPickupMessageReceipts WHERE rowid IN (
              SELECT rowid FROM CooldownPickupMessageReceipts WHERE CreatedAtUtc<$cutoff ORDER BY CreatedAtUtc LIMIT 1000);
            DELETE FROM PhotoMessageReceipts WHERE rowid IN (
              SELECT rowid FROM PhotoMessageReceipts WHERE CreatedAtUtc<$cutoff ORDER BY CreatedAtUtc LIMIT 1000);
            DELETE FROM NightSubscriptionReceipts WHERE rowid IN (
              SELECT rowid FROM NightSubscriptionReceipts WHERE CreatedAtUtc<$cutoff ORDER BY CreatedAtUtc LIMIT 1000);
            DELETE FROM NightAgeChallenges WHERE ExpiresAtUtc<=$now;
            DELETE FROM FeedbackMessageReceipts WHERE rowid IN (
              SELECT r.rowid FROM FeedbackMessageReceipts r JOIN Feedback f ON f.Id=r.FeedbackId
              WHERE f.CreatedAtUtc<$cutoff ORDER BY f.CreatedAtUtc LIMIT 1000);
            DELETE FROM ReplyDraftReceipts WHERE rowid IN (
              SELECT rowid FROM ReplyDraftReceipts WHERE CreatedAtUtc<$cutoff ORDER BY CreatedAtUtc LIMIT 1000);
            DELETE FROM PublishedDraftReceipts WHERE rowid IN (
              SELECT rowid FROM PublishedDraftReceipts WHERE CreatedAtUtc<$cutoff ORDER BY CreatedAtUtc LIMIT 1000);
            DELETE FROM StorySubmissionReceipts WHERE rowid IN (
              SELECT rowid FROM StorySubmissionReceipts WHERE CreatedAtUtc<$cutoff ORDER BY CreatedAtUtc LIMIT 1000);
            """, ct, ("$cutoff", Dt(nowUtc.AddDays(-30))), ("$rateCutoff", Dt(nowUtc.AddDays(-7))), ("$now", Dt(nowUtc)));
        await tx.CommitAsync(ct);
    }

    private const string StoryNotificationLegacyUnblocked = """
        NOT EXISTS(SELECT 1 FROM StorySegments s JOIN UserStates u ON u.UserId IN (o.RecipientUserId,s.AuthorUserId),
          json_each(CASE WHEN json_valid(u.Json) THEN u.Json ELSE '{}' END,'$.blockedUserIds') j
          WHERE s.BottleId=o.StoryId AND s.AuthorUserId<>o.RecipientUserId AND j.type='integer'
            AND j.value=CASE WHEN u.UserId=o.RecipientUserId THEN s.AuthorUserId ELSE o.RecipientUserId END)
        """;

    private const string StoryNotificationRecipientEligible = $"""
        NOT EXISTS(SELECT 1 FROM Bans n JOIN StorySegments s ON s.AuthorUserId=n.UserId
          WHERE s.BottleId=o.StoryId AND n.UntilUtc>$now)
        AND NOT EXISTS(SELECT 1 FROM Blocks x JOIN StorySegments s ON
          (x.BlockerUserId=o.RecipientUserId AND x.BlockedUserId=s.AuthorUserId) OR
          (x.BlockedUserId=o.RecipientUserId AND x.BlockerUserId=s.AuthorUserId) WHERE s.BottleId=o.StoryId)
        AND {StoryNotificationLegacyUnblocked}
        """;

    public async Task<IReadOnlyList<StoryCompletionNotification>> GetDueCompletionNotificationsAsync(DateTimeOffset nowUtc, int take, CancellationToken ct)
    {
        var rows = new List<StoryCompletionNotification>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT o.Id,o.StoryId,o.RecipientUserId FROM StoryCompletionOutbox o
            JOIN Bottles b ON b.Id=o.StoryId
            WHERE o.Status IN ('Pending','Sending') AND o.AvailableAtUtc <= $now
              AND (b.IsDeleted=1 OR (NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
                AND {StoryNotificationRecipientEligible}))
            ORDER BY o.Id LIMIT $take
            """;
        Add(cmd, ("$now", Dt(nowUtc)), ("$take", Math.Clamp(take, 1, 100)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(new StoryCompletionNotification(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetInt64(2)));
        return rows;
    }

    public async Task<bool> TryClaimStoryNotificationAsync(long notificationId, DateTimeOffset claimedAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        await ExecuteInTransactionAsync(db, tx, """
            UPDATE StoryCompletionOutbox SET Status='Cancelled' WHERE Id=$id AND Status IN ('Pending','Sending')
              AND EXISTS(SELECT 1 FROM Bottles b WHERE b.Id=StoryId AND b.IsDeleted=1)
            """, ct, ("$id", notificationId));
        await ExecuteInTransactionAsync(db, tx, """
            UPDATE StoryCompletionOutbox SET Status='Failed' WHERE Id=$id AND Status IN ('Pending','Sending')
              AND AvailableAtUtc<=$now AND Attempts>=5
            """, ct, ("$id", notificationId), ("$now", Dt(claimedAtUtc)));
        var claimed = await ExecuteInTransactionAsync(db, tx, $"""
            UPDATE StoryCompletionOutbox AS o SET Status='Sending',Attempts=Attempts+1,AvailableAtUtc=$lease
            WHERE Id=$id AND Status IN ('Pending','Sending') AND AvailableAtUtc <= $now AND Attempts<5
              AND EXISTS(SELECT 1 FROM Bottles b WHERE b.Id=StoryId AND b.IsDeleted=0
                AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending'))
              AND {StoryNotificationRecipientEligible}
            """, ct, ("$lease", Dt(claimedAtUtc.AddMinutes(2))), ("$id", notificationId), ("$now", Dt(claimedAtUtc))) == 1;
        await tx.CommitAsync(ct);
        return claimed;
    }

    public async Task<bool> CanDeliverStoryNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        nowUtc = _transactionClock?.UtcNow ?? nowUtc;
        await ExecuteInTransactionAsync(db, tx, $"""
            UPDATE StoryCompletionOutbox AS o SET Status='Cancelled' WHERE Id=$id AND Status='Sending'
              AND (EXISTS(SELECT 1 FROM Bottles b WHERE b.Id=o.StoryId AND b.IsDeleted=1)
                OR EXISTS(SELECT 1 FROM Blocks x JOIN StorySegments s ON
                  (x.BlockerUserId=o.RecipientUserId AND x.BlockedUserId=s.AuthorUserId) OR
                  (x.BlockedUserId=o.RecipientUserId AND x.BlockerUserId=s.AuthorUserId) WHERE s.BottleId=o.StoryId)
                OR NOT ({StoryNotificationLegacyUnblocked}))
            """, ct, ("$id", notificationId), ("$now", Dt(nowUtc)));
        var eligible = await ScalarIntInTransaction(db, tx, $"""
            SELECT COUNT(*) FROM StoryCompletionOutbox o JOIN Bottles b ON b.Id=o.StoryId
            WHERE o.Id=$id AND o.Status='Sending' AND o.AvailableAtUtc>$now AND b.IsDeleted=0
              AND EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=b.Id AND s.IsClosed=1)
              AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
              AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
              AND {StoryNotificationRecipientEligible}
            """, ct, ("$id", notificationId), ("$now", Dt(nowUtc))) == 1;
        await tx.CommitAsync(ct);
        return eligible;
    }

    public async Task CompleteStoryNotificationAsync(long notificationId, DateTimeOffset sentAtUtc, CancellationToken ct)
        => await Execute("UPDATE StoryCompletionOutbox SET Status='Sent',SentAtUtc=$at WHERE Id=$id AND Status='Sending'", ct, ("$at", Dt(sentAtUtc)), ("$id", notificationId));

    public async Task RetryStoryNotificationAsync(long notificationId, DateTimeOffset nowUtc, CancellationToken ct)
        => await Execute("UPDATE StoryCompletionOutbox SET Status=CASE WHEN Attempts>=5 THEN 'Failed' ELSE 'Pending' END,AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct, ("$next", Dt(nowUtc.AddMinutes(5))), ("$id", notificationId));

    public async Task FailStoryNotificationAsync(long notificationId, CancellationToken ct)
        => await Execute("UPDATE StoryCompletionOutbox SET Status='Failed' WHERE Id=$id AND Status='Sending'", ct, ("$id", notificationId));

    private static async Task EnqueueExpiredStoryCompletionsAsync(SqliteConnection db, SqliteTransaction tx, DateTimeOffset nowUtc, Guid? onlyBottleId, CancellationToken ct)
    {
        var expired = new List<Guid>();
        await using (var find = db.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = "SELECT BottleId FROM StoryBottles WHERE IsClosed=0 AND LastSegmentAtUtc <= $cutoff" +
                (onlyBottleId is null ? " ORDER BY LastSegmentAtUtc,BottleId LIMIT 100" : " AND BottleId=$b");
            find.Parameters.AddWithValue("$cutoff", Dt(nowUtc.AddDays(-7)));
            if (onlyBottleId is { } id) find.Parameters.AddWithValue("$b", Id(id));
            await using var reader = await find.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) expired.Add(Guid.Parse(reader.GetString(0)));
        }
        foreach (var id in expired)
        {
            await using var close = db.CreateCommand();
            close.Transaction = tx;
            close.CommandText = "UPDATE StoryBottles SET IsClosed=1 WHERE BottleId=$b AND IsClosed=0";
            close.Parameters.AddWithValue("$b", Id(id));
            await close.ExecuteNonQueryAsync(ct);
            await EnqueueStoryCompletionAsync(db, tx, id, nowUtc, ct);
        }
    }

    private static async Task EnqueueStoryCompletionAsync(SqliteConnection db, SqliteTransaction tx, Guid bottleId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var enqueue = db.CreateCommand();
        enqueue.Transaction = tx;
        enqueue.CommandText = "INSERT OR IGNORE INTO StoryCompletionOutbox(StoryId,RecipientUserId,AvailableAtUtc) SELECT $b,AuthorUserId,$at FROM StoryBottles WHERE BottleId=$b UNION SELECT $b,AuthorUserId,$at FROM StorySegments WHERE BottleId=$b";
        Add(enqueue, ("$b", Id(bottleId)), ("$at", Dt(nowUtc)));
        await enqueue.ExecuteNonQueryAsync(ct);
    }

    private static async Task<StorySnapshot?> ReadStoryAsync(SqliteConnection db, SqliteTransaction tx, Guid bottleId, CancellationToken ct)
    {
        long authorId;
        bool isClosed;
        DateTimeOffset lastAt;
        await using (var meta = db.CreateCommand())
        {
            meta.Transaction = tx;
            meta.CommandText = "SELECT s.AuthorUserId,s.IsClosed,s.LastSegmentAtUtc FROM StoryBottles s JOIN Bottles b ON b.Id=s.BottleId WHERE s.BottleId=$b AND b.IsDeleted=0 AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id) AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')";
            meta.Parameters.AddWithValue("$b", Id(bottleId));
            await using var reader = await meta.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            authorId = reader.GetInt64(0);
            isClosed = reader.GetInt64(1) != 0;
            lastAt = ParseDt(reader.GetString(2));
        }

        var segments = new List<StorySegment>();
        await using (var list = db.CreateCommand())
        {
            list.Transaction = tx;
            list.CommandText = "SELECT Sequence,AuthorUserId,Content,CreatedAtUtc FROM StorySegments WHERE BottleId=$b ORDER BY Sequence";
            list.Parameters.AddWithValue("$b", Id(bottleId));
            await using var reader = await list.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) segments.Add(new StorySegment(reader.GetInt32(0), reader.GetInt64(1), reader.GetString(2), ParseDt(reader.GetString(3))));
        }
        return new StorySnapshot(bottleId, authorId, isClosed, lastAt, segments);
    }

    public async Task<int> GetReportableSegmentCountAsync(Guid bottleId, long userId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (userId <= 0) return 0;
        return await ScalarInt("""
            SELECT COUNT(*) FROM StorySegments s JOIN Bottles b ON b.Id=s.BottleId
            WHERE b.Id=$b AND b.IsDeleted=0 AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId=$u AND n.UntilUtc>$at)
              AND (b.AuthorUserId=$u OR EXISTS(SELECT 1 FROM Pickups p WHERE p.BottleId=b.Id AND p.PickerUserId=$u)
                OR EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=b.Id AND p.AuthorUserId=$u))
            """, ct, ("$b", Id(bottleId)), ("$u", userId), ("$at", Dt(_transactionClock?.UtcNow ?? nowUtc)));
    }

    public async Task<bool> ReportSegmentAsync(Guid bottleId, int sequence, long reporterId, string reason, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null)
    {
        if (reporterId <= 0 || sequence is < 1 or > 5 || reason is not ("minor" or "violence" or "harassment" or "other")) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        // Published story segments are immutable; reviewed reports cannot reopen them.
        if (await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM StorySegmentReports WHERE BottleId=$b AND Sequence=$seq
              AND ReporterUserId=$u AND Status NOT IN ('Pending','Superseded')
            """, ct, ("$b", Id(bottleId)), ("$seq", sequence), ("$u", reporterId)) != 0)
            return false;
        var inserted = await ExecuteInTransactionAsync(db, tx, """
            INSERT OR IGNORE INTO StorySegmentReports(BottleId,Sequence,ReporterUserId,Reason,CreatedAtUtc)
            SELECT s.BottleId,s.Sequence,$u,$reason,$at FROM StorySegments s JOIN Bottles b ON b.Id=s.BottleId
            WHERE s.BottleId=$b AND s.Sequence=$seq AND s.AuthorUserId<>$u AND b.IsDeleted=0
              AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId=$u AND n.UntilUtc>$at)
              AND (b.AuthorUserId=$u OR EXISTS(SELECT 1 FROM Pickups p WHERE p.BottleId=$b AND p.PickerUserId=$u)
                OR EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=$b AND p.AuthorUserId=$u))
            """, ct, ("$b", Id(bottleId)), ("$seq", sequence), ("$u", reporterId), ("$reason", reason), ("$at", Dt(nowUtc)));
        var firstReport = inserted == 1;
        if (inserted == 0 && reason is "minor" or "violence")
        {
            var superseded = await ExecuteInTransactionAsync(db, tx, """
                UPDATE StorySegmentReports SET Status='Superseded'
                WHERE BottleId=$b AND Sequence=$seq AND ReporterUserId=$u AND Status='Pending'
                  AND Reason NOT IN ('minor','violence')
                  AND EXISTS (
                    SELECT 1 FROM StorySegments s JOIN Bottles b ON b.Id=s.BottleId
                    WHERE s.BottleId=$b AND s.Sequence=$seq AND s.AuthorUserId<>$u AND b.IsDeleted=0
                      AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId=$u AND n.UntilUtc>$at)
                      AND (b.AuthorUserId=$u OR EXISTS(SELECT 1 FROM Pickups p WHERE p.BottleId=$b AND p.PickerUserId=$u)
                        OR EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=$b AND p.AuthorUserId=$u)))
                """, ct, ("$b", Id(bottleId)), ("$seq", sequence), ("$u", reporterId), ("$at", Dt(nowUtc)));
            if (superseded == 1)
                inserted = await ExecuteInTransactionAsync(db, tx, """
                    INSERT INTO StorySegmentReports(BottleId,Sequence,ReporterUserId,Reason,CreatedAtUtc)
                    VALUES($b,$seq,$u,$reason,$at)
                    """, ct, ("$b", Id(bottleId)), ("$seq", sequence), ("$u", reporterId), ("$reason", reason), ("$at", Dt(nowUtc)));
        }
        if (firstReport)
            await ExecuteInTransactionAsync(db, tx,
                "INSERT INTO ProductEvents(UserId,EventName,BottleId,OccurredAtUtc) VALUES($u,'report',$b,$at)", ct,
                ("$u", reporterId), ("$b", Id(bottleId)), ("$at", Dt(nowUtc)));
        if (inserted == 1 && reason is "minor" or "violence")
        {
            foreach (var admin in (adminIds ?? []).Where(id => id > 0).Distinct())
                await ExecuteInTransactionAsync(db, tx,
                    "INSERT OR IGNORE INTO AdminReportAlertOutbox(ReporterUserId,AdminUserId,BottleId,Reason,DistinctReporterCount,CreatedAtUtc,AvailableAtUtc,Source) VALUES($r,$a,$b,$reason,1,$at,$at,'story')",
                    ct, ("$r", reporterId), ("$a", admin), ("$b", Id(bottleId)), ("$reason", reason), ("$at", Dt(nowUtc)));
        }
        await tx.CommitAsync(ct);
        return inserted == 1;
    }

    public async Task<IReadOnlyList<StorySegmentReport>> ListSegmentReportsAsync(int take, CancellationToken ct, int skip = 0)
    {
        var result = new List<StorySegmentReport>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT r.Id,r.BottleId,r.Sequence,s.AuthorUserId,r.ReporterUserId,r.Reason,s.Content,
              printf('%X.%X.%X', b.SegmentCount,
                (SELECT MAX(Id) FROM StorySegmentReports WHERE BottleId=r.BottleId AND Status='Pending'),
                (SELECT COUNT(*) FROM StorySegmentReports WHERE BottleId=r.BottleId AND Status='Pending')),
              (SELECT group_concat(line, char(10) || char(10)) FROM
                (SELECT printf('第 %d 段：%s', Sequence, Content) AS line FROM StorySegments
                 WHERE BottleId=r.BottleId ORDER BY Sequence))
            FROM StorySegmentReports r JOIN StorySegments s ON s.BottleId=r.BottleId AND s.Sequence=r.Sequence
            JOIN StoryBottles b ON b.BottleId=r.BottleId
            WHERE r.Status='Pending' ORDER BY r.Id LIMIT $take OFFSET $skip
            """;
        Add(cmd, ("$take", Math.Clamp(take, 1, 100)), ("$skip", Math.Clamp(skip, 0, 999_999)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetInt32(2),
            reader.GetInt64(3), reader.GetInt64(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8)));
        return result;
    }

    public async Task<bool> ResolveSegmentReportAsync(long reportId, long adminId, bool deleteStory, DateTimeOffset nowUtc, CancellationToken ct, string? revision = null)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var bottle = await ScalarTextInTransaction(db, tx, "SELECT BottleId FROM StorySegmentReports WHERE Id=$id AND Status='Pending'", ct, ("$id", reportId));
        if (bottle is null) return false;
        if (deleteStory)
        {
            var currentRevision = await ScalarTextInTransaction(db, tx, """
                SELECT printf('%X.%X.%X', b.SegmentCount,
                  (SELECT MAX(Id) FROM StorySegmentReports WHERE BottleId=b.BottleId AND Status='Pending'),
                  (SELECT COUNT(*) FROM StorySegmentReports WHERE BottleId=b.BottleId AND Status='Pending'))
                FROM StoryBottles b WHERE b.BottleId=$b
                """, ct, ("$b", bottle));
            if (revision is null || revision != currentRevision) return false;
            await ExecuteInTransactionAsync(db, tx, """
                UPDATE Bottles SET IsDeleted=1,DeletedAt=COALESCE(DeletedAt,$at) WHERE Id=$b;
                UPDATE StorySegmentReports SET Status='Deleted',ReviewedBy=$admin,ReviewedAtUtc=$at
                  WHERE BottleId=$b AND Status='Pending'
                """, ct, ("$b", bottle), ("$at", Dt(nowUtc)), ("$admin", adminId));
            await CancelBottleAlertsInTransactionAsync(db, tx, bottle, ct);
        }
        else
            await ExecuteInTransactionAsync(db, tx, "UPDATE StorySegmentReports SET Status='Retained',ReviewedBy=$admin,ReviewedAtUtc=$at WHERE Id=$id", ct,
                ("$id", reportId), ("$at", Dt(nowUtc)), ("$admin", adminId));
        await ExecuteInTransactionAsync(db, tx, """
            UPDATE AdminReportAlertOutbox SET Status='Cancelled' WHERE BottleId=$b AND Source='story'
              AND Status IN ('Pending','Sending','Failed') AND NOT EXISTS(
                SELECT 1 FROM StorySegmentReports WHERE BottleId=$b AND Status='Pending' AND Reason IN ('minor','violence'))
            """, ct, ("$b", bottle));
        await WriteAdminAuditInTransactionAsync(db, tx, adminId, deleteStory ? "story.report.delete" : "story.report.retain",
            reportId.ToString(), "接龙段落举报审核；瓶子 " + bottle, nowUtc, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> ReportAsync(Guid exchangeId, long reporterUserId, string reason, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long>? adminIds = null)
    {
        if (reason is not ("consent" or "minor" or "other")) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var inserted = await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, """
            INSERT OR IGNORE INTO BlindExchangeReports(ExchangeId,ReporterUserId,Reason,CreatedAtUtc)
            SELECT $e,$u,$reason,$at WHERE EXISTS(
              SELECT 1 FROM BlindExchangeMembers m JOIN BlindExchanges e ON e.Id=m.ExchangeId
              WHERE m.ExchangeId=$e AND m.UserId=$u)
            """, ct, ("$e", Id(exchangeId)), ("$u", reporterUserId), ("$reason", reason), ("$at", Dt(nowUtc)));
        var escalated = false;
        if (inserted == 0 && reason is "minor" or "consent")
            escalated = await ExecuteInTransactionAsync(db, tx, """
                UPDATE BlindExchangeReports SET Reason=$reason,Status='Pending',ResolvedBy=NULL,ResolvedAtUtc=NULL
                WHERE ExchangeId=$e AND ReporterUserId=$u AND
                  (Reason='other' OR (Reason='consent' AND $reason='minor'))
                  AND EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.ExchangeId=$e AND m.UserId=$u)
                """, ct, ("$reason", reason), ("$e", Id(exchangeId)), ("$u", reporterUserId)) == 1;
        if (inserted == 1 || escalated)
        {
            await ExecuteInTransactionAsync(db, tx, """
                INSERT OR IGNORE INTO BlindRiskPairExclusions(UserLow,UserHigh,ExchangeId,CreatedAtUtc)
                SELECT MIN(a.UserId,b.UserId),MAX(a.UserId,b.UserId),a.ExchangeId,$at
                FROM BlindExchangeMembers a JOIN BlindExchangeMembers b ON b.ExchangeId=a.ExchangeId AND a.UserId<b.UserId
                WHERE a.ExchangeId=$e
                """, ct, ("$e", Id(exchangeId)), ("$at", Dt(nowUtc)));
            await ExecuteInTransactionAsync(db, tx, """
                UPDATE BlindRiskAlerts SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending','Failed')
                  AND NOT EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=$e
                    AND r.Reason=BlindRiskAlerts.Reason AND r.Status='Pending')
                """, ct, ("$e", Id(exchangeId)));
            foreach (var adminId in (adminIds ?? []).Where(id => id > 0).Distinct())
                await ExecuteInTransactionAsync(db, (SqliteTransaction)tx,
                    """
                    INSERT OR IGNORE INTO BlindRiskAlerts(ExchangeId,AdminUserId,Reason,AvailableAtUtc,CreatedAtUtc)
                    VALUES($e,$admin,$reason,$at,$at)
                    """, ct,
                    ("$e", Id(exchangeId)), ("$admin", adminId), ("$reason", reason), ("$at", Dt(nowUtc)));
            await AddBlindAuditAsync(db, (SqliteTransaction)tx, exchangeId, reporterUserId, "reported:" + reason, nowUtc, ct);
            var inFlight = await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM BlindExchangeOutbox WHERE ExchangeId=$e AND (Status='Sending' OR (Status='Pending' AND Attempts>0) OR (Status='Sent' AND EXISTS(SELECT 1 FROM BlindExchangeOutbox p WHERE p.ExchangeId=$e AND p.Status NOT IN ('Sent','PortalNotified','PortalPending','PortalFailed','PortalSending'))))", ct, ("$e", Id(exchangeId)));
            if (inFlight > 0) await MarkBlindExchangeUncertainAsync(db, tx, Id(exchangeId), nowUtc, ct);
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindExchanges SET Status='Reported' WHERE Id=$e AND Status<>'DeliveryUncertain'; DELETE FROM BlindExchangeOutbox WHERE ExchangeId=$e AND $inflight=0; DELETE FROM BlindExchangePhotos WHERE ExchangeId=$e; UPDATE BlindReviewNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending')", ct, ("$e", Id(exchangeId)), ("$inflight", inFlight));
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindPairNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending','Failed')", ct, ("$e", Id(exchangeId)));
        }
        await tx.CommitAsync(ct);
        return inserted == 1 || escalated;
    }

    public async Task<IReadOnlyList<BlindRiskAlert>> GetDueRiskAlertsAsync(DateTimeOffset nowUtc, int take, CancellationToken ct)
    {
        var result = new List<BlindRiskAlert>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,ExchangeId,AdminUserId,Reason FROM BlindRiskAlerts WHERE Status IN ('Pending','Sending') AND AvailableAtUtc<=$at ORDER BY Id LIMIT $take";
        Add(cmd, ("$at", Dt(nowUtc)), ("$take", Math.Clamp(take, 1, 100)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetInt64(2), reader.GetString(3)));
        return result;
    }

    public async Task<bool> TryClaimRiskAlertAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await Execute("""
            UPDATE BlindRiskAlerts SET Status='Failed'
            WHERE Id=$id AND Status IN ('Pending','Sending') AND Attempts>=5 AND AvailableAtUtc<=$at
            """, ct, ("$id", id), ("$at", Dt(nowUtc)));
        return await Execute("""
            UPDATE BlindRiskAlerts SET Status='Sending',Attempts=Attempts+1,AvailableAtUtc=$lease
            WHERE Id=$id AND Status IN ('Pending','Sending') AND Attempts<5 AND AvailableAtUtc<=$at
            """, ct, ("$id", id), ("$at", Dt(nowUtc)), ("$lease", Dt(nowUtc.AddMinutes(2)))) == 1;
    }

    public async Task<bool> CanDeliverRiskAlertAsync(long id, CancellationToken ct)
    {
        var eligible = await ScalarInt("""
            SELECT COUNT(*) FROM BlindRiskAlerts a WHERE a.Id=$id AND a.Status='Sending'
              AND EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=a.ExchangeId
                AND r.Reason=a.Reason AND r.Status='Pending')
            """, ct, ("$id", id)) == 1;
        if (!eligible) await Execute("UPDATE BlindRiskAlerts SET Status='Cancelled' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));
        return eligible;
    }

    public async Task CompleteRiskAlertAsync(long id, CancellationToken ct)
        => await Execute("UPDATE BlindRiskAlerts SET Status='Sent' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));

    public async Task RetryRiskAlertAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
        => await Execute("UPDATE BlindRiskAlerts SET Status=CASE WHEN Attempts>=5 THEN 'Failed' ELSE 'Pending' END,AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct,
            ("$id", id), ("$next", Dt(nowUtc.AddMinutes(5))));

    public async Task<IReadOnlyList<BlindExchangeReport>> ListReportsAsync(int take, CancellationToken ct, int skip = 0)
    {
        var result = new List<BlindExchangeReport>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,ExchangeId,ReporterUserId,Reason,Status,CreatedAtUtc FROM BlindExchangeReports WHERE Status='Pending' ORDER BY Id LIMIT $take OFFSET $skip";
        cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 100));
        cmd.Parameters.AddWithValue("$skip", Math.Clamp(skip, 0, 999_999));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), ParseDt(reader.GetString(5))));
        return result;
    }

    public async Task<bool> ResolveReportAsync(long reportId, long adminUserId, DateTimeOffset nowUtc, CancellationToken ct, string expectedReason)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var exchange = await ScalarTextInTransaction(db, (SqliteTransaction)tx, "SELECT ExchangeId FROM BlindExchangeReports WHERE Id=$id AND Status='Pending' AND Reason=$reason", ct, ("$id", reportId), ("$reason", expectedReason));
        if (exchange is null) return false;
        await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindExchangeReports SET Status='Reviewed',ResolvedBy=$admin,ResolvedAtUtc=$at WHERE Id=$id", ct, ("$admin", adminUserId), ("$at", Dt(nowUtc)), ("$id", reportId));
        await ExecuteInTransactionAsync(db, tx, """
            UPDATE BlindRiskAlerts SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending','Failed')
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=$e
                AND r.Reason=BlindRiskAlerts.Reason AND r.Status='Pending')
            """, ct, ("$e", exchange));
        await AddBlindAuditAsync(db, (SqliteTransaction)tx, Guid.Parse(exchange), adminUserId, "report_reviewed:" + reportId, nowUtc, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public Task<int> CountInvitesAsync(CancellationToken ct)
        => ScalarInt("SELECT COUNT(*) FROM BlindExchangeInvites", ct);

    public async Task<IReadOnlyList<BlindInviteInfo>> ListInvitesAsync(CancellationToken ct)
    {
        var result = new List<BlindInviteInfo>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT UserId,RevokedAtUtc FROM BlindExchangeInvites ORDER BY InvitedAtUtc DESC,UserId LIMIT 50";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetInt64(0), reader.IsDBNull(1) ? null : ParseDt(reader.GetString(1))));
        return result;
    }

    public async Task<bool> RevokeInviteAsync(long adminId, long userId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (adminId == 0 || userId <= 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        var changed = await ExecuteInTransactionAsync(db, tx,
            "UPDATE BlindExchangeInvites SET RevokedAtUtc=$at,AcceptedAtUtc=NULL,ConsentVersion=NULL WHERE UserId=$u AND RevokedAtUtc IS NULL",
            ct, ("$at", Dt(nowUtc)), ("$u", userId));
        if (changed != 1) return false;
        var exchange = await ScalarTextInTransaction(db, tx, """
            SELECT e.Id FROM BlindExchanges e JOIN BlindExchangeMembers m ON m.ExchangeId=e.Id
            WHERE m.UserId=$u AND e.Status IN ('WaitingPhotos','Review','Ready','Revealing','Revealed')
            """, ct, ("$u", userId));
        if (exchange is not null)
        {
            var inFlight = await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM BlindExchangeOutbox WHERE ExchangeId=$e AND (Status='Sending' OR (Status='Pending' AND Attempts>0) OR (Status='Sent' AND EXISTS(SELECT 1 FROM BlindExchangeOutbox p WHERE p.ExchangeId=$e AND p.Status NOT IN ('Sent','PortalNotified','PortalPending','PortalFailed','PortalSending'))))", ct, ("$e", exchange));
            if (inFlight > 0)
                await MarkBlindExchangeUncertainAsync(db, tx, exchange, nowUtc, ct);
            await ExecuteInTransactionAsync(db, tx, """
                UPDATE BlindExchanges SET Status='Withdrawn' WHERE Id=$e AND Status<>'DeliveryUncertain';
                DELETE FROM BlindExchangePhotos WHERE ExchangeId=$e;
                DELETE FROM BlindExchangeOutbox WHERE ExchangeId=$e AND $inflight=0;
                UPDATE BlindPairNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending');
                UPDATE BlindReviewNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending');
                """, ct, ("$e", exchange), ("$inflight", inFlight));
            await AddBlindAuditAsync(db, tx, Guid.Parse(exchange), adminId, "invite_revoked:" + userId, nowUtc, ct);
        }
        else await AddBlindAuditAsync(db, tx, Guid.Empty, adminId, "invite_revoked:" + userId, nowUtc, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<BlindClosedExchange>> ListResettableExchangesAsync(CancellationToken ct)
    {
        var result = new List<BlindClosedExchange>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT e.Id,e.Status,e.ExpiresAtUtc FROM BlindExchanges e
            WHERE NOT EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=e.Id AND r.Status='Pending')
              AND (e.Status IN ('Withdrawn','Expired','Rejected','DeliveryUncertain') OR
              (e.Status='Reported' AND EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=e.Id)
                AND NOT EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=e.Id AND r.Status='Pending')))
              AND (SELECT COUNT(*) FROM BlindExchangeMembers m WHERE m.ExchangeId=e.Id)=2
            ORDER BY e.ExpiresAtUtc DESC LIMIT 50
            """;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), ParseDt(reader.GetString(2))));
        return result;
    }

    public async Task<bool> ResetClosedExchangeAsync(Guid exchangeId, long adminId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (adminId == 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var count = await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM BlindExchangeMembers m JOIN BlindExchanges e ON e.Id=m.ExchangeId
            WHERE e.Id=$e AND NOT EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=e.Id AND r.Status='Pending')
              AND (e.Status IN ('Withdrawn','Expired','Rejected','DeliveryUncertain') OR
              (e.Status='Reported' AND EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=e.Id)
                AND NOT EXISTS(SELECT 1 FROM BlindExchangeReports r WHERE r.ExchangeId=e.Id AND r.Status='Pending')))
            """, ct, ("$e", Id(exchangeId)));
        if (count != 2) return false;
        await ExecuteInTransactionAsync(db, tx, """
            UPDATE BlindExchangeInvites SET AcceptedAtUtc=NULL,ConsentVersion=NULL,InviteToken=lower(hex(randomblob(16)))
              WHERE UserId IN (SELECT UserId FROM BlindExchangeMembers WHERE ExchangeId=$e);
            DELETE FROM BlindExchangeMembers WHERE ExchangeId=$e;
            DELETE FROM BlindExchangePhotos WHERE ExchangeId=$e;
            DELETE FROM BlindExchangeOutbox WHERE ExchangeId=$e;
            DELETE FROM BlindReviewChallenges WHERE ExchangeId=$e;
            UPDATE BlindPairNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending','Failed');
            UPDATE BlindReviewNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending','Failed');
            UPDATE BlindExchanges SET Status='ReviewedClosed' WHERE Id=$e;
            """, ct, ("$e", Id(exchangeId)));
        await AddBlindAuditAsync(db, tx, exchangeId, adminId, "closed_exchange_reset", nowUtc, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> HasUnacceptedInviteAsync(long userId, CancellationToken ct)
        => await ScalarInt("SELECT COUNT(*) FROM BlindExchangeInvites WHERE UserId=$u AND AcceptedAtUtc IS NULL AND RevokedAtUtc IS NULL", ct, ("$u", userId)) > 0;

    public async Task<bool> HasWaitingInviteAsync(long userId, CancellationToken ct)
        => await ScalarInt("""
            SELECT COUNT(*) FROM BlindExchangeInvites i WHERE i.UserId=$u
              AND i.AcceptedAtUtc IS NOT NULL AND i.ConsentVersion='blind-own-photo-consent-v2'
              AND i.RevokedAtUtc IS NULL
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.UserId=i.UserId)
            """, ct, ("$u", userId)) > 0;

    public async Task<bool> CancelWaitingConsentAsync(long userId, string inviteToken, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (userId <= 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        var changed = await ExecuteInTransactionAsync(db, tx, """
            UPDATE BlindExchangeInvites SET RevokedAtUtc=$at,AcceptedAtUtc=NULL,ConsentVersion=NULL
            WHERE UserId=$u AND InviteToken=$token AND RevokedAtUtc IS NULL AND AcceptedAtUtc IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.UserId=$u)
            """, ct, ("$u", userId), ("$at", Dt(nowUtc)), ("$token", inviteToken));
        if (changed != 1) return false;
        await AddBlindAuditAsync(db, tx, Guid.Empty, userId, "waiting_consent_withdrawn", nowUtc, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task InviteAsync(long adminUserId, long invitedUserId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (adminUserId == 0 || invitedUserId <= 0 || invitedUserId == adminUserId)
            throw new InvalidOperationException("邀请用户或管理员无效。");
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        var reinstated = await ExecuteInTransactionAsync(db, tx, """
            UPDATE BlindExchangeInvites SET RevokedAtUtc=NULL,AcceptedAtUtc=NULL,ConsentVersion=NULL,
              InvitedBy=$a,InvitedAtUtc=$at,InviteToken=lower(hex(randomblob(16)))
            WHERE UserId=$u AND RevokedAtUtc IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.UserId=$u)
            """, ct, ("$u", invitedUserId), ("$a", adminUserId), ("$at", Dt(nowUtc)));
        if (reinstated == 1)
        {
            await AddBlindAuditAsync(db, tx, Guid.Empty, adminUserId, "reinvite:" + invitedUserId, nowUtc, ct);
            await tx.CommitAsync(ct);
            return;
        }
        var count = await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM BlindExchangeInvites", ct);
        if (count >= 50) throw new InvalidOperationException("盲盒交换邀请名额已满（50 人）。");
        await using var invite = db.CreateCommand();
        invite.Transaction = (SqliteTransaction)tx;
        invite.CommandText = "INSERT OR IGNORE INTO BlindExchangeInvites(UserId,InvitedBy,InvitedAtUtc,InviteToken) VALUES($u,$a,$at,lower(hex(randomblob(16))))";
        Add(invite, ("$u", invitedUserId), ("$a", adminUserId), ("$at", Dt(nowUtc)));
        if (await invite.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("该用户已被邀请。");
        await AddBlindAuditAsync(db, (SqliteTransaction)tx, Guid.Empty, adminUserId, "invite:" + invitedUserId, nowUtc, ct);
        await tx.CommitAsync(ct);
    }

    public Task<string?> GetInviteTokenAsync(long userId, CancellationToken ct)
        => ScalarText("SELECT InviteToken FROM BlindExchangeInvites WHERE UserId=$u AND RevokedAtUtc IS NULL", ct, ("$u", userId));

    public async Task<Guid?> AcceptInviteAsync(long userId, string consentVersion, DateTimeOffset nowUtc, CancellationToken ct, string inviteToken, IReadOnlyCollection<long>? moderatorIds = null)
    {
        if (moderatorIds?.Contains(userId) == true)
            throw new InvalidOperationException("审核管理员不能参加盲盒交换。");
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        if (consentVersion != "blind-own-photo-consent-v2")
            throw new InvalidOperationException("盲盒同意版本已失效，请重新确认。");
        if (string.IsNullOrEmpty(inviteToken) || await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM BlindExchangeInvites WHERE UserId=$u AND InviteToken=$token AND RevokedAtUtc IS NULL", ct,
            ("$u", userId), ("$token", inviteToken)) != 1)
            throw new InvalidOperationException("邀请确认已失效，请重新发送 /start。");
        if (await ScalarIntInTransaction(db, (SqliteTransaction)tx, "SELECT COUNT(*) FROM Bans WHERE UserId=$u AND UntilUtc>$at", ct, ("$u", userId), ("$at", Dt(nowUtc))) != 0)
            throw new InvalidOperationException("封禁期间不能参加盲盒交换。");
        var priorConsent = await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM BlindExchangeInvites WHERE UserId=$u AND ConsentVersion=$cv
              AND AcceptedAtUtc IS NOT NULL AND AcceptedAtUtc<=$at AND RevokedAtUtc IS NULL
            """, ct, ("$u", userId), ("$cv", consentVersion), ("$at", Dt(nowUtc)));
        await using (var accept = db.CreateCommand())
        {
            accept.Transaction = (SqliteTransaction)tx;
            accept.CommandText = "UPDATE BlindExchangeInvites SET AcceptedAtUtc=CASE WHEN ConsentVersion=$cv THEN COALESCE(AcceptedAtUtc,$at) ELSE $at END,ConsentVersion=$cv WHERE UserId=$u AND RevokedAtUtc IS NULL AND InvitedAtUtc<=$at";
            Add(accept, ("$u", userId), ("$at", Dt(nowUtc)), ("$cv", consentVersion));
            if (await accept.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("你不在本次邀请名单中。");
        }
        if (priorConsent == 0)
            await AddBlindAuditAsync(db, (SqliteTransaction)tx, Guid.Empty, userId, $"consent:{consentVersion}", nowUtc, ct);
        var currentId = await ScalarTextInTransaction(db, (SqliteTransaction)tx, "SELECT ExchangeId FROM BlindExchangeMembers WHERE UserId=$u", ct, ("$u", userId));
        if (currentId is not null)
        {
            await tx.CommitAsync(ct);
            return Guid.Parse(currentId);
        }

        var waitingUsers = new List<long>();
        await using (var select = db.CreateCommand())
        {
            select.Transaction = (SqliteTransaction)tx;
            select.CommandText = """
                SELECT i.UserId,j.UserId FROM BlindExchangeInvites i
                JOIN BlindExchangeInvites j ON (j.AcceptedAtUtc>i.AcceptedAtUtc OR (j.AcceptedAtUtc=i.AcceptedAtUtc AND j.UserId>i.UserId))
                WHERE i.AcceptedAtUtc IS NOT NULL AND j.AcceptedAtUtc IS NOT NULL
                  AND i.AcceptedAtUtc<=$at AND j.AcceptedAtUtc<=$at AND i.InvitedAtUtc<=$at AND j.InvitedAtUtc<=$at
                  AND i.ConsentVersion='blind-own-photo-consent-v2' AND j.ConsentVersion='blind-own-photo-consent-v2'
                  AND i.RevokedAtUtc IS NULL AND j.RevokedAtUtc IS NULL
                  AND i.UserId NOT IN (SELECT value FROM json_each($moderators))
                  AND j.UserId NOT IN (SELECT value FROM json_each($moderators))
                  AND $user IN (i.UserId,j.UserId)
                  AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.UserId IN (i.UserId,j.UserId))
                  AND NOT EXISTS(SELECT 1 FROM BlindRiskPairExclusions x
                    WHERE x.UserLow=MIN(i.UserId,j.UserId) AND x.UserHigh=MAX(i.UserId,j.UserId))
                  AND NOT EXISTS(SELECT 1 FROM Blocks b WHERE (b.BlockerUserId=i.UserId AND b.BlockedUserId=j.UserId) OR (b.BlockerUserId=j.UserId AND b.BlockedUserId=i.UserId))
                  AND NOT EXISTS(SELECT 1 FROM UserStates s WHERE s.UserId IN (i.UserId,j.UserId)
                    AND NOT user_state_valid(s.Json,s.UserId))
                  AND NOT EXISTS(SELECT 1 FROM UserStates s,
                    json_each(CASE WHEN json_valid(s.Json) THEN s.Json ELSE '{}' END,'$.blockedUserIds') x
                    WHERE s.UserId IN (i.UserId,j.UserId) AND x.type='integer' AND ((s.UserId=i.UserId AND x.value=j.UserId) OR (s.UserId=j.UserId AND x.value=i.UserId)))
                  AND NOT EXISTS(SELECT 1 FROM Bans b WHERE b.UserId IN (i.UserId,j.UserId) AND b.UntilUtc>$at)
                ORDER BY i.AcceptedAtUtc,i.UserId,j.AcceptedAtUtc,j.UserId LIMIT 1
                """;
            select.Parameters.AddWithValue("$at", Dt(nowUtc));
            select.Parameters.AddWithValue("$user", userId);
            select.Parameters.AddWithValue("$moderators", JsonSerializer.Serialize(moderatorIds ?? []));
            await using var reader = await select.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) { waitingUsers.Add(reader.GetInt64(0)); waitingUsers.Add(reader.GetInt64(1)); }
        }
        Guid? exchangeId = null;
        if (waitingUsers.Count == 2)
        {
            exchangeId = Guid.NewGuid();
            await using (var create = db.CreateCommand())
            {
                create.Transaction = (SqliteTransaction)tx;
                create.CommandText = "INSERT INTO BlindExchanges(Id,Status,CreatedAtUtc,ExpiresAtUtc) VALUES($id,'WaitingPhotos',$at,$expires); INSERT INTO BlindExchangeMembers(UserId,ExchangeId,Role) VALUES($a,$id,'A'),($b,$id,'B')";
                Add(create, ("$id", Id(exchangeId.Value)), ("$at", Dt(nowUtc)), ("$expires", Dt(nowUtc.AddHours(48))), ("$a", waitingUsers[0]), ("$b", waitingUsers[1]));
                await create.ExecuteNonQueryAsync(ct);
            }
            await AddBlindAuditAsync(db, (SqliteTransaction)tx, exchangeId.Value, userId, "paired", nowUtc, ct);
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx,
                "INSERT INTO BlindPairNotices(ExchangeId,RecipientUserId,AvailableAtUtc) SELECT ExchangeId,UserId,$at FROM BlindExchangeMembers WHERE ExchangeId=$e", ct,
                ("$at", Dt(nowUtc)), ("$e", Id(exchangeId.Value)));
        }
        await tx.CommitAsync(ct);
        return exchangeId;
    }

    public async Task<BlindExchangeSession?> GetCurrentAsync(long userId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await CloseExpiredExchangesAsync(nowUtc, ct);
        await using var db = await Connected(ct);
        // Read the entire session from one SQLite snapshot, including concurrent withdrawals.
        await using var find = db.CreateCommand();
        find.CommandText = """
            SELECT e.Id,e.Status,e.ExpiresAtUtc,p.UserId,
                (SELECT Status FROM BlindExchangePhotos WHERE ExchangeId=e.Id AND UserId=m.UserId),
                (SELECT Status FROM BlindExchangePhotos WHERE ExchangeId=e.Id AND UserId=p.UserId),
                CASE m.Role WHEN 'A' THEN e.UserAReveal ELSE e.UserBReveal END,
                CASE m.Role WHEN 'A' THEN e.UserBReveal ELSE e.UserAReveal END,
                EXISTS(SELECT 1 FROM BlindExchangeOutbox WHERE ExchangeId=e.Id AND RecipientUserId=m.UserId AND Status IN ('Sent','PortalNotified')),
                EXISTS(SELECT 1 FROM BlindExchangeOutbox WHERE ExchangeId=e.Id AND
                    (Status IN ('Sending','Sent') OR (Attempts>0 AND Status NOT IN ('PortalNotified','PortalPending','PortalFailed','PortalSending'))))
            FROM BlindExchangeMembers m
            JOIN BlindExchanges e ON e.Id=m.ExchangeId
            JOIN BlindExchangeMembers p ON p.ExchangeId=e.Id AND p.UserId<>m.UserId
            WHERE m.UserId=$u AND e.Status IN ('WaitingPhotos','Review','Ready','Revealing','Revealed')
              AND m.Role IN ('A','B') AND p.Role IN ('A','B') AND m.Role<>p.Role
            ORDER BY e.CreatedAtUtc DESC LIMIT 1
            """;
        find.Parameters.AddWithValue("$u", userId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var status = reader.GetString(1);
        var canWithdraw = status is "WaitingPhotos" or "Review" or "Ready" or "Revealing" ||
            (status == "Revealed" && reader.GetInt64(9) == 0);
        return new BlindExchangeSession(Guid.Parse(reader.GetString(0)), userId, reader.GetInt64(3), status,
            ParseDt(reader.GetString(2)), reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetInt64(6) != 0,
            reader.GetInt64(7) != 0, reader.GetInt64(8) != 0, canWithdraw);
    }

    private const string BlindNoticeParticipantsEligible = $"""
        {BlindNoLegacyBlocks}
        AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers a JOIN BlindExchangeMembers b
          ON a.ExchangeId=b.ExchangeId AND a.UserId<>b.UserId
          WHERE a.ExchangeId=e.Id AND
            (EXISTS(SELECT 1 FROM Blocks x WHERE x.BlockerUserId=a.UserId AND x.BlockedUserId=b.UserId)
             OR EXISTS(SELECT 1 FROM Bans x WHERE x.UserId=a.UserId AND x.UntilUtc>$now)))
        """;

    private const string BlindNoLegacyBlocks = """
        NOT EXISTS(SELECT 1 FROM BlindExchangeMembers a JOIN UserStates s ON s.UserId=a.UserId
          WHERE a.ExchangeId=e.Id AND NOT user_state_valid(s.Json,s.UserId))
        AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers a
          JOIN BlindExchangeMembers b ON b.ExchangeId=a.ExchangeId AND b.UserId<>a.UserId
          JOIN UserStates s ON s.UserId=a.UserId,
          json_each(CASE WHEN json_valid(s.Json) THEN s.Json ELSE '{}' END,'$.blockedUserIds') j
          WHERE a.ExchangeId=e.Id AND j.type='integer' AND j.value=b.UserId)
        """;

    private const string BlindPhotoSubmissionEligibility = $"""
        SELECT e.Status FROM BlindExchanges e JOIN BlindExchangeMembers m ON m.ExchangeId=e.Id
        JOIN BlindExchangeMembers p ON p.ExchangeId=e.Id AND p.UserId<>m.UserId
        WHERE e.Id=$e AND m.UserId=$u AND e.ExpiresAtUtc>$at
          AND e.Status IN ('WaitingPhotos','Review')
          AND EXISTS(SELECT 1 FROM BlindExchangeInvites i WHERE i.UserId=m.UserId AND i.ConsentVersion='blind-own-photo-consent-v2' AND i.AcceptedAtUtc IS NOT NULL AND i.AcceptedAtUtc<=$at AND i.RevokedAtUtc IS NULL)
          AND EXISTS(SELECT 1 FROM BlindExchangeInvites i WHERE i.UserId=p.UserId AND i.ConsentVersion='blind-own-photo-consent-v2' AND i.AcceptedAtUtc IS NOT NULL AND i.AcceptedAtUtc<=$at AND i.RevokedAtUtc IS NULL)
          AND NOT EXISTS(SELECT 1 FROM BlindExchangePhotos f WHERE f.ExchangeId=e.Id AND f.UserId=m.UserId)
          AND NOT EXISTS(SELECT 1 FROM Blocks b WHERE (b.BlockerUserId=m.UserId AND b.BlockedUserId=p.UserId) OR (b.BlockerUserId=p.UserId AND b.BlockedUserId=m.UserId))
          AND {BlindNoLegacyBlocks}
          AND NOT EXISTS(SELECT 1 FROM Bans b WHERE b.UserId IN (m.UserId,p.UserId) AND b.UntilUtc>$at)
        """;

    public Task<int> GetExpiredBlindReviewCopiesAsync(DateTimeOffset nowUtc, CancellationToken ct)
        => ScalarInt("SELECT COUNT(*) FROM BlindReviewCopies WHERE DeleteAfterUtc<=$at", ct, ("$at", Dt(nowUtc)));

    public Task<int> GetStalledBlindReviewCopiesAsync(DateTimeOffset nowUtc, CancellationToken ct)
        => ScalarInt("""
            SELECT COUNT(*) FROM BlindReviewCopies c WHERE c.DeleteAfterUtc>$now
              AND c.DeleteAfterUtc<=$age AND NOT EXISTS(
                SELECT 1 FROM BlindExchangePhotos p WHERE p.ExchangeId=c.ExchangeId
                  AND p.UserId=c.UserId AND p.Status='Pending')
            """, ct, ("$now", Dt(nowUtc)), ("$age", Dt(nowUtc.AddHours(46).AddMinutes(-10))));

    public Task<int> GetOverdueBlindUploadAttemptsAsync(DateTimeOffset cutoffUtc, CancellationToken ct)
        => ScalarInt("SELECT COUNT(*) FROM BlindUploadAttempts WHERE StartedAtUtc<=$at", ct, ("$at", Dt(cutoffUtc)));

    public async Task<IReadOnlyList<ExpiredBlindReviewCopy>> ListExpiredReviewCopiesAsync(DateTimeOffset nowUtc, CancellationToken ct, int skip = 0)
    {
        var rows = new List<ExpiredBlindReviewCopy>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,ChatId,MessageId,DeleteAfterUtc FROM BlindReviewCopies WHERE DeleteAfterUtc<=$at ORDER BY Id LIMIT 50 OFFSET $skip";
        Add(cmd, ("$at", Dt(nowUtc)), ("$skip", Math.Clamp(skip, 0, 999_999)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), ParseDt(reader.GetString(3))));
        return rows;
    }

    public async Task<bool> AcknowledgeReviewCopyCleanupAsync(long id, long adminId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var removed = await ExecuteInTransactionAsync(db, tx, "DELETE FROM BlindReviewCopies WHERE Id=$id AND DeleteAfterUtc<=$at AND (LeaseUntilUtc IS NULL OR LeaseUntilUtc<=$at)", ct,
            ("$id", id), ("$at", Dt(nowUtc)));
        if (removed != 1) return false;
        await WriteAdminAuditInTransactionAsync(db, tx, adminId, "blind.review_copy.manual_cleanup", id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "管理员确认已人工清理审核副本", nowUtc, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> CancelForbiddenReviewPreviewAsync(long attemptId, CancellationToken ct)
        => await Execute("DELETE FROM BlindUploadAttempts WHERE Id=$id", ct, ("$id", attemptId)) == 1;

    public async Task<long?> BeginReviewPreviewAsync(Guid exchangeId, long userId, long reviewerId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (reviewerId <= 0) return null;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        nowUtc = _transactionClock?.UtcNow ?? nowUtc;
        var eligible = await ScalarIntInTransaction(db, tx, $"""
            SELECT COUNT(*) FROM BlindExchangePhotos p JOIN BlindExchanges e ON e.Id=p.ExchangeId
            WHERE e.Id=$e AND p.UserId=$u AND p.Status='Pending' AND e.Status IN ('WaitingPhotos','Review')
              AND e.ExpiresAtUtc>$now AND {BlindReviewEligible}
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.ExchangeId=e.Id AND m.UserId=$r)
            """, ct, ("$e", Id(exchangeId)), ("$u", userId), ("$r", reviewerId), ("$now", Dt(nowUtc)));
        if (eligible != 1) return null;
        await using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT OR IGNORE INTO BlindUploadAttempts(ExchangeId,UserId,ReviewerId,StartedAtUtc) VALUES($e,$u,$r,$at) RETURNING Id";
        Add(insert, ("$e", Id(exchangeId)), ("$u", userId), ("$r", reviewerId), ("$at", Dt(nowUtc)));
        var result = await insert.ExecuteScalarAsync(ct);
        await tx.CommitAsync(ct);
        return result is null ? null : Convert.ToInt64(result);
    }

    public async Task FinishReviewPreviewAsync(long attemptId, int messageId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (messageId <= 0) throw new ArgumentOutOfRangeException(nameof(messageId));
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var inserted = await ExecuteInTransactionAsync(db, tx, """
            INSERT INTO BlindReviewCopies(ExchangeId,UserId,ChatId,MessageId,DeleteAfterUtc,AvailableAtUtc)
            SELECT ExchangeId,UserId,ReviewerId,$msg,$deadline,$available FROM BlindUploadAttempts WHERE Id=$id
            """, ct, ("$msg", messageId), ("$deadline", Dt(nowUtc.AddHours(46))),
            ("$available", Dt(nowUtc.AddMinutes(2))), ("$id", attemptId));
        if (inserted != 1) throw new InvalidOperationException("审核预览发送登记不存在。");
        await ExecuteInTransactionAsync(db, tx, "DELETE FROM BlindUploadAttempts WHERE Id=$id", ct, ("$id", attemptId));
        await tx.CommitAsync(ct);
    }

    public async Task<long?> BeginReviewUploadAsync(Guid exchangeId, long userId, long reviewerId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (reviewerId <= 0 || reviewerId == userId) return null;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        if (await ScalarTextInTransaction(db, tx, BlindPhotoSubmissionEligibility, ct,
            ("$e", Id(exchangeId)), ("$u", userId), ("$at", Dt(nowUtc))) is null) return null;
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM BlindExchangeMembers WHERE ExchangeId=$e AND UserId=$r", ct,
            ("$e", Id(exchangeId)), ("$r", reviewerId)) != 0) return null;
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM BlindReviewCopies WHERE ExchangeId=$e AND UserId=$u", ct,
            ("$e", Id(exchangeId)), ("$u", userId)) != 0) return null;
        await using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT OR IGNORE INTO BlindUploadAttempts(ExchangeId,UserId,ReviewerId,StartedAtUtc) VALUES($e,$u,$r,$at) RETURNING Id";
        Add(insert, ("$e", Id(exchangeId)), ("$u", userId), ("$r", reviewerId), ("$at", Dt(nowUtc)));
        var result = await insert.ExecuteScalarAsync(ct);
        await tx.CommitAsync(ct);
        return result is null ? null : Convert.ToInt64(result);
    }

    public async Task<bool> CancelForbiddenReviewUploadAsync(long attemptId, CancellationToken ct)
        => await Execute("""
            DELETE FROM BlindUploadAttempts WHERE Id=$id AND NOT EXISTS(
              SELECT 1 FROM BlindReviewCopies c WHERE c.ExchangeId=BlindUploadAttempts.ExchangeId
                AND c.UserId=BlindUploadAttempts.UserId)
            """, ct, ("$id", attemptId)) == 1;

    public async Task FinishReviewUploadAsync(long attemptId, int messageId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (messageId <= 0) throw new ArgumentOutOfRangeException(nameof(messageId));
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var inserted = await ExecuteInTransactionAsync(db, tx, """
            INSERT INTO BlindReviewCopies(ExchangeId,UserId,ChatId,MessageId,DeleteAfterUtc,AvailableAtUtc)
            SELECT ExchangeId,UserId,ReviewerId,$msg,$deadline,$available FROM BlindUploadAttempts WHERE Id=$id
            """, ct, ("$msg", messageId), ("$deadline", Dt(nowUtc.AddHours(46))),
            ("$available", Dt(nowUtc.AddMinutes(2))), ("$id", attemptId));
        if (inserted != 1) throw new InvalidOperationException("审核发送登记不存在。");
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<BlindUploadAttempt>> ListReviewUploadAttemptsAsync(CancellationToken ct, int skip = 0)
    {
        var rows = new List<BlindUploadAttempt>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,ExchangeId,UserId,ReviewerId,StartedAtUtc FROM BlindUploadAttempts ORDER BY Id LIMIT 50 OFFSET $skip";
        cmd.Parameters.AddWithValue("$skip", Math.Clamp(skip, 0, 999_999));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetInt64(2), reader.GetInt64(3), ParseDt(reader.GetString(4))));
        return rows;
    }

    public async Task CompleteReviewUploadCleanupAsync(long attemptId, int messageId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        await ExecuteInTransactionAsync(db, tx, """
            DELETE FROM BlindReviewCopies WHERE MessageId=$msg AND ChatId=(SELECT ReviewerId FROM BlindUploadAttempts WHERE Id=$id);
            DELETE FROM BlindUploadAttempts WHERE Id=$id;
            """, ct, ("$msg", messageId), ("$id", attemptId));
        await tx.CommitAsync(ct);
    }

    public async Task<bool> ResolveReviewUploadAttemptAsync(long id, long adminId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (adminId == 0) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var exchange = await ScalarTextInTransaction(db, tx, "SELECT ExchangeId FROM BlindUploadAttempts WHERE Id=$id AND StartedAtUtc<=$cutoff", ct,
            ("$id", id), ("$cutoff", Dt(nowUtc.AddMinutes(-5))));
        if (exchange is null) return false;
        await ExecuteInTransactionAsync(db, tx, "DELETE FROM BlindUploadAttempts WHERE Id=$id", ct, ("$id", id));
        await AddBlindAuditAsync(db, tx, Guid.Parse(exchange), adminId, $"upload_reconciled:{id}", nowUtc, ct);
        await WriteAdminAuditInTransactionAsync(db, tx, adminId, "blind.upload.reconciled", id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "管理员确认已核查审核发送副本，交换 " + exchange, nowUtc, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task RecordReviewCopyAsync(Guid exchangeId, long userId, long chatId, int messageId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (chatId <= 0 || messageId <= 0) throw new ArgumentOutOfRangeException(nameof(messageId));
        await Execute("""
            INSERT OR IGNORE INTO BlindReviewCopies(ExchangeId,UserId,ChatId,MessageId,DeleteAfterUtc,AvailableAtUtc)
            VALUES($e,$u,$chat,$msg,$deadline,$available)
            """, ct, ("$e", Id(exchangeId)), ("$u", userId), ("$chat", chatId), ("$msg", messageId),
            ("$deadline", Dt(nowUtc.AddHours(46))), ("$available", Dt(nowUtc.AddMinutes(2))));
    }

    public async Task<IReadOnlyList<BlindReviewCopy>> GetDueReviewCopiesAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        var rows = new List<BlindReviewCopy>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT c.Id,c.ChatId,c.MessageId FROM BlindReviewCopies c
            WHERE c.AvailableAtUtc<=$at AND (c.DeleteAfterUtc<=$at OR NOT EXISTS(
              SELECT 1 FROM BlindExchangePhotos p WHERE p.ExchangeId=c.ExchangeId AND p.UserId=c.UserId AND p.Status='Pending'))
            ORDER BY c.Id LIMIT 50
            """;
        Add(cmd, ("$at", Dt(nowUtc)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2)));
        return rows;
    }

    public async Task<bool> TryClaimReviewCopyAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
        => await Execute("UPDATE BlindReviewCopies SET AvailableAtUtc=$lease,LeaseUntilUtc=$lease WHERE Id=$id AND AvailableAtUtc<=$at", ct,
            ("$id", id), ("$at", Dt(nowUtc)), ("$lease", Dt(nowUtc.AddMinutes(2)))) == 1;

    public async Task FinishReviewCopyAsync(long id, bool deleted, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (deleted) await Execute("DELETE FROM BlindReviewCopies WHERE Id=$id", ct, ("$id", id));
        else await Execute("UPDATE BlindReviewCopies SET AvailableAtUtc=$next,LeaseUntilUtc=NULL WHERE Id=$id", ct,
            ("$id", id), ("$next", Dt(nowUtc.AddMinutes(5))));
    }

    public async Task<bool> CanSubmitPhotoAsync(Guid exchangeId, long userId, DateTimeOffset nowUtc, CancellationToken ct)
        => await ScalarText(BlindPhotoSubmissionEligibility, ct, ("$e", Id(exchangeId)), ("$u", userId), ("$at", Dt(nowUtc))) is not null;

    public async Task<bool> IsDuplicatePhotoAsync(Guid exchangeId, string sha256, CancellationToken ct)
        => await ScalarInt("SELECT COUNT(*) FROM BlindExchangePhotos WHERE ExchangeId=$e AND upper(Sha256)=upper($sha)",
            ct, ("$e", Id(exchangeId)), ("$sha", sha256)) > 0;

    public async Task SubmitPhotoAsync(Guid exchangeId, long userId, string sanitizedFileId, string sha256, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        var status = await ScalarTextInTransaction(db, (SqliteTransaction)tx, BlindPhotoSubmissionEligibility,
            ct, ("$e", Id(exchangeId)), ("$u", userId), ("$at", Dt(nowUtc)));
        if (status is not ("WaitingPhotos" or "Review")) throw new InvalidOperationException("交换已结束、过期，或你不在此交换中。");
        if (await ScalarIntInTransaction(db, (SqliteTransaction)tx,
            "SELECT COUNT(*) FROM BlindExchangePhotos WHERE ExchangeId=$e AND (upper(Sha256)=upper($sha) OR ImageFileId=$file)", ct,
            ("$e", Id(exchangeId)), ("$sha", sha256), ("$file", sanitizedFileId)) > 0)
            throw new InvalidOperationException("本次交换不能使用重复照片。");
        await using (var add = db.CreateCommand())
        {
            add.Transaction = (SqliteTransaction)tx;
            add.CommandText = "INSERT INTO BlindExchangePhotos(ExchangeId,UserId,ImageFileId,Sha256,Status,SubmittedAtUtc) VALUES($e,$u,$f,$s,'Pending',$at)";
            Add(add, ("$e", Id(exchangeId)), ("$u", userId), ("$f", sanitizedFileId), ("$s", sha256), ("$at", Dt(nowUtc)));
            await add.ExecuteNonQueryAsync(ct);
        }
        var count = await ScalarIntInTransaction(db, (SqliteTransaction)tx, "SELECT COUNT(*) FROM BlindExchangePhotos WHERE ExchangeId=$e", ct, ("$e", Id(exchangeId)));
        if (count == 2) await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindExchanges SET Status='Review' WHERE Id=$e AND Status='WaitingPhotos'", ct, ("$e", Id(exchangeId)));
        await AddBlindAuditAsync(db, (SqliteTransaction)tx, exchangeId, userId, "photo_submitted", nowUtc, ct);
        await ExecuteInTransactionAsync(db, tx, "DELETE FROM BlindUploadAttempts WHERE ExchangeId=$e AND UserId=$u", ct,
            ("$e", Id(exchangeId)), ("$u", userId));
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<BlindExchangeReviewItem>> ListReviewQueueAsync(int take, CancellationToken ct, long? excludeParticipantId = null, int skip = 0)
    {
        var items = new List<BlindExchangeReviewItem>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.ExchangeId,p.UserId,partner.UserId,p.ImageFileId,p.SubmittedAtUtc FROM BlindExchangePhotos p
            JOIN BlindExchanges e ON e.Id=p.ExchangeId
            JOIN BlindExchangeMembers partner ON partner.ExchangeId=p.ExchangeId AND partner.UserId<>p.UserId
            WHERE p.Status='Pending' AND e.Status IN ('WaitingPhotos','Review') AND e.ExpiresAtUtc>$now
              AND ($exclude=0 OR (p.UserId<>$exclude AND partner.UserId<>$exclude)) AND {BlindReviewEligible}
            ORDER BY p.SubmittedAtUtc,p.ExchangeId,p.UserId LIMIT $take OFFSET $skip
            """;
        Add(cmd, ("$now", Dt(_transactionClock?.UtcNow ?? DateTimeOffset.UtcNow)), ("$take", Math.Clamp(take, 1, 50)), ("$exclude", excludeParticipantId ?? 0), ("$skip", Math.Clamp(skip, 0, 999_999)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new BlindExchangeReviewItem(Guid.Parse(reader.GetString(0)), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3), ParseDt(reader.GetString(4))));
        return items;
    }

    public Task<string?> GetReviewPhotoFileIdAsync(Guid exchangeId, long userId, CancellationToken ct, long? excludeParticipantId = null)
        => ScalarText($"SELECT p.ImageFileId FROM BlindExchangePhotos p JOIN BlindExchanges e ON e.Id=p.ExchangeId WHERE p.ExchangeId=$e AND p.UserId=$u AND p.Status='Pending' AND e.Status IN ('WaitingPhotos','Review') AND e.ExpiresAtUtc>$now AND ($exclude=0 OR NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.ExchangeId=e.Id AND m.UserId=$exclude)) AND {BlindReviewEligible}", ct, ("$e", Id(exchangeId)), ("$u", userId), ("$now", Dt(_transactionClock?.UtcNow ?? DateTimeOffset.UtcNow)), ("$exclude", excludeParticipantId ?? 0));

    public async Task<BlindAuthorizedPhoto?> GetReviewPhotoAsync(Guid exchangeId, long userId, CancellationToken ct, long reviewerId, DateTimeOffset? nowUtc = null)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.ImageFileId,p.Sha256 FROM BlindExchangePhotos p JOIN BlindExchanges e ON e.Id=p.ExchangeId
            WHERE p.ExchangeId=$e AND p.UserId=$u AND p.Status='Pending' AND e.Status IN ('WaitingPhotos','Review')
              AND e.ExpiresAtUtc>$now AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.ExchangeId=e.Id AND m.UserId=$exclude)
              AND {BlindReviewEligible}
            """;
        Add(cmd, ("$e", Id(exchangeId)), ("$u", userId), ("$now", Dt(_transactionClock?.UtcNow ?? nowUtc ?? DateTimeOffset.UtcNow)), ("$exclude", reviewerId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetString(1)) : null;
    }

    private const string BlindReviewEligible = $"""
        (SELECT COUNT(*) FROM BlindExchangeMembers m JOIN BlindExchangeInvites i ON i.UserId=m.UserId
          WHERE m.ExchangeId=e.Id AND i.RevokedAtUtc IS NULL AND i.ConsentVersion='blind-own-photo-consent-v2'
            AND i.AcceptedAtUtc IS NOT NULL AND i.AcceptedAtUtc<=$now) = 2
        AND (SELECT COUNT(*) FROM BlindExchangeMembers m WHERE m.ExchangeId=e.Id) = 2
        AND NOT EXISTS(SELECT 1 FROM Bans b JOIN BlindExchangeMembers m ON m.UserId=b.UserId
          WHERE m.ExchangeId=e.Id AND b.UntilUtc>$now)
        AND NOT EXISTS(SELECT 1 FROM Blocks b JOIN BlindExchangeMembers m ON m.UserId=b.BlockerUserId
          JOIN BlindExchangeMembers p ON p.ExchangeId=m.ExchangeId AND p.UserId=b.BlockedUserId WHERE m.ExchangeId=e.Id)
        AND {BlindNoLegacyBlocks}
        """;

    public async Task<IReadOnlyList<BlindPairNotice>> GetDuePairNoticesAsync(DateTimeOffset nowUtc, int take, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null)
    {
        var result = new List<BlindPairNotice>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT n.Id,n.ExchangeId,n.RecipientUserId FROM BlindPairNotices n
            JOIN BlindExchanges e ON e.Id=n.ExchangeId
            WHERE n.Status IN ('Pending','Sending') AND n.AvailableAtUtc<=$at
              AND e.Status IN ('WaitingPhotos','Review','Ready','Revealing') AND e.ExpiresAtUtc>$at
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.ExchangeId=n.ExchangeId AND m.UserId IN (SELECT value FROM json_each($moderators)))
              AND {BlindNoLegacyBlocks}
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers a JOIN BlindExchangeMembers b
                ON a.ExchangeId=b.ExchangeId AND a.UserId<>b.UserId
                WHERE a.ExchangeId=n.ExchangeId AND
                  (EXISTS(SELECT 1 FROM Blocks x WHERE x.BlockerUserId=a.UserId AND x.BlockedUserId=b.UserId)
                   OR EXISTS(SELECT 1 FROM Bans x WHERE x.UserId=a.UserId AND x.UntilUtc>$at)))
            ORDER BY n.Id LIMIT $take
            """;
        Add(cmd, ("$at", Dt(nowUtc)), ("$take", Math.Clamp(take, 1, 100)), ("$moderators", JsonSerializer.Serialize(moderatorIds ?? [])));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetInt64(2)));
        return result;
    }

    public Task<bool> TryClaimPairNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null)
        => ClaimBlindNoticeAsync(id, nowUtc, false, ct, moderatorIds);

    private async Task<bool> ClaimBlindNoticeAsync(long id, DateTimeOffset now, bool review, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) now = _transactionClock.UtcNow;
        var table = review ? "BlindReviewNotices" : "BlindPairNotices";
        var eligible = review
            ? "((n.Ready=1 AND e.Status IN ('Ready','Revealing') AND e.ExpiresAtUtc>$at) OR (n.Ready=0 AND e.Status='Rejected'))"
            : "e.Status IN ('WaitingPhotos','Review','Ready','Revealing') AND e.ExpiresAtUtc>$at";
        await ExecuteInTransactionAsync(db, tx, $"""
            UPDATE {table} SET Status='Failed' WHERE Id=$id AND Status IN ('Pending','Sending')
              AND Attempts>=5 AND AvailableAtUtc<=$at
            """, ct, ("$id", id), ("$at", Dt(now)));
        var changed = await ExecuteInTransactionAsync(db, tx, $"""
            UPDATE {table} AS n SET Status='Sending',Attempts=Attempts+1,AvailableAtUtc=$lease
            WHERE n.Id=$id AND n.Status IN ('Pending','Sending') AND n.Attempts<5 AND n.AvailableAtUtc<=$at
              AND EXISTS(SELECT 1 FROM BlindExchanges e WHERE e.Id=n.ExchangeId AND {eligible} AND {BlindNoLegacyBlocks})
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.ExchangeId=n.ExchangeId AND m.UserId IN (SELECT value FROM json_each($moderators)))
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers a JOIN BlindExchangeMembers b
                ON a.ExchangeId=b.ExchangeId AND a.UserId<>b.UserId
                WHERE a.ExchangeId=n.ExchangeId AND
                  (EXISTS(SELECT 1 FROM Blocks x WHERE x.BlockerUserId=a.UserId AND x.BlockedUserId=b.UserId)
                   OR EXISTS(SELECT 1 FROM Bans x WHERE x.UserId=a.UserId AND x.UntilUtc>$at)))
            """, ct, ("$id", id), ("$at", Dt(now)), ("$lease", Dt(now.AddMinutes(2))), ("$moderators", JsonSerializer.Serialize(moderatorIds ?? [])));
        await tx.CommitAsync(ct);
        return changed == 1;
    }

    public async Task CompletePairNoticeAsync(long id, CancellationToken ct)
        => await Execute("UPDATE BlindPairNotices SET Status='Sent' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));

    public async Task FailPairNoticeAsync(long id, CancellationToken ct)
        => await Execute("UPDATE BlindPairNotices SET Status='Failed' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));

    public async Task RetryPairNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
        => await Execute("UPDATE BlindPairNotices SET Status=CASE WHEN Attempts>=5 THEN 'Failed' ELSE 'Pending' END,AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct,
            ("$id", id), ("$next", Dt(nowUtc.AddMinutes(5))));

    public async Task<IReadOnlyList<BlindReviewNotice>> GetDueReviewNoticesAsync(DateTimeOffset nowUtc, int take, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null)
    {
        var rows = new List<BlindReviewNotice>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT n.Id,n.ExchangeId,n.RecipientUserId,n.Ready FROM BlindReviewNotices n
            JOIN BlindExchanges e ON e.Id=n.ExchangeId
            WHERE n.Status IN ('Pending','Sending') AND n.AvailableAtUtc<=$at
              AND ((n.Ready=1 AND e.Status IN ('Ready','Revealing') AND e.ExpiresAtUtc>$at)
                OR (n.Ready=0 AND e.Status='Rejected'))
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.ExchangeId=n.ExchangeId AND m.UserId IN (SELECT value FROM json_each($moderators)))
              AND {BlindNoLegacyBlocks}
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers a JOIN BlindExchangeMembers b
                ON a.ExchangeId=b.ExchangeId AND a.UserId<>b.UserId
                WHERE a.ExchangeId=n.ExchangeId AND
                  (EXISTS(SELECT 1 FROM Blocks x WHERE x.BlockerUserId=a.UserId AND x.BlockedUserId=b.UserId)
                   OR EXISTS(SELECT 1 FROM Bans x WHERE x.UserId=a.UserId AND x.UntilUtc>$at)))
            ORDER BY n.Id LIMIT $take
            """;
        Add(cmd, ("$at", Dt(nowUtc)), ("$take", Math.Clamp(take, 1, 100)), ("$moderators", JsonSerializer.Serialize(moderatorIds ?? [])));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetInt64(2), reader.GetInt32(3) == 1));
        return rows;
    }

    public Task<bool> TryClaimReviewNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null)
        => ClaimBlindNoticeAsync(id, nowUtc, true, ct, moderatorIds);

    public async Task CompleteReviewNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
        => await Execute("UPDATE BlindReviewNotices SET Status='Sent' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));

    public async Task FailReviewNoticeAsync(long id, CancellationToken ct)
        => await Execute("UPDATE BlindReviewNotices SET Status='Failed' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));

    public async Task RetryReviewNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
        => await Execute("UPDATE BlindReviewNotices SET Status=CASE WHEN Attempts>=5 THEN 'Failed' ELSE 'Pending' END,AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct, ("$id", id), ("$next", Dt(nowUtc.AddMinutes(5))));

    public async Task<string?> IssueReviewApprovalAsync(long adminId, Guid exchangeId, long userId, DateTimeOffset nowUtc, CancellationToken ct, string reviewedSha256)
    {
        if (adminId == 0) return null;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        nowUtc = _transactionClock?.UtcNow ?? nowUtc;
        var eligible = await ScalarIntInTransaction(db, tx, $"""
            SELECT COUNT(*) FROM BlindExchangePhotos p JOIN BlindExchanges e ON e.Id=p.ExchangeId
            WHERE e.Id=$e AND p.UserId=$u AND p.Status='Pending' AND upper(p.Sha256)=upper($sha) AND e.Status IN ('WaitingPhotos','Review')
              AND e.ExpiresAtUtc>$now AND {BlindReviewEligible}
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.ExchangeId=e.Id AND m.UserId=$admin)
            """, ct, ("$e", Id(exchangeId)), ("$u", userId), ("$now", Dt(nowUtc)), ("$admin", adminId), ("$sha", reviewedSha256));
        if (eligible != 1) return null;
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20));
        await ExecuteInTransactionAsync(db, tx, """
            DELETE FROM BlindReviewChallenges WHERE ExpiresAtUtc<=$at OR (AdminId=$a AND ExchangeId=$e AND UserId=$u);
            INSERT INTO BlindReviewChallenges(Token,AdminId,ExchangeId,UserId,ExpiresAtUtc,PhotoSha256)
            SELECT $token,$a,$e,$u,$expires,Sha256 FROM BlindExchangePhotos WHERE ExchangeId=$e AND UserId=$u AND Status='Pending'
            """, ct, ("$at", Dt(nowUtc)), ("$a", adminId), ("$e", Id(exchangeId)), ("$u", userId),
            ("$token", token), ("$expires", Dt(nowUtc.AddMinutes(5))));
        await tx.CommitAsync(ct);
        return token;
    }

    public Task<string?> GetReviewApprovalAsync(long adminId, Guid exchangeId, long userId, DateTimeOffset nowUtc, CancellationToken ct)
        => ScalarText("""
            SELECT c.Token FROM BlindReviewChallenges c JOIN BlindExchangePhotos p ON p.ExchangeId=c.ExchangeId AND p.UserId=c.UserId
              AND p.Status='Pending' AND upper(p.Sha256)=upper(c.PhotoSha256)
            WHERE c.AdminId=$a AND c.ExchangeId=$e AND c.UserId=$u AND c.ExpiresAtUtc>$at
            """,
            ct, ("$a", adminId), ("$e", Id(exchangeId)), ("$u", userId), ("$at", Dt(nowUtc)));

    public async Task<BlindReviewChecks?> RecordReviewCheckAsync(long adminId, string token, BlindReviewChecks check, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (adminId <= 0 || token.Length != 40 || check is not (BlindReviewChecks.Ordinary or BlindReviewChecks.OwnPhoto or BlindReviewChecks.Adult or BlindReviewChecks.VoluntaryConsent)) return null;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        nowUtc = _transactionClock?.UtcNow ?? nowUtc;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            UPDATE BlindReviewChallenges SET Checks=Checks | $check
            WHERE Token=$token AND AdminId=$admin AND ExpiresAtUtc>$at
              AND (Checks & $prior)=$prior AND EXISTS(
              SELECT 1 FROM BlindExchanges e JOIN BlindExchangePhotos p ON p.ExchangeId=e.Id
              WHERE e.Id=BlindReviewChallenges.ExchangeId AND p.UserId=BlindReviewChallenges.UserId
                AND p.Status='Pending' AND upper(p.Sha256)=upper(BlindReviewChallenges.PhotoSha256)
                AND e.Status IN ('WaitingPhotos','Review') AND e.ExpiresAtUtc>$at AND {BlindReviewEligible})
            RETURNING Checks
            """;
        Add(cmd, ("$check", (int)check), ("$prior", (int)check - 1), ("$token", token), ("$admin", adminId), ("$at", Dt(nowUtc)), ("$now", Dt(nowUtc)));
        var result = await cmd.ExecuteScalarAsync(ct);
        await tx.CommitAsync(ct);
        return result is null ? null : (BlindReviewChecks)Convert.ToInt32(result);
    }

    public async Task<bool> ApproveWithTokenAsync(long adminId, string token, DateTimeOffset nowUtc, CancellationToken ct, BlindReviewChecks checks = BlindReviewChecks.None)
    {
        if (adminId <= 0 || token.Length != 40) return false;
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT ExchangeId,UserId FROM BlindReviewChallenges WHERE Token=$t AND AdminId=$a";
        Add(cmd, ("$t", token), ("$a", adminId));
        Guid exchange; long user;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return false;
            exchange = Guid.Parse(reader.GetString(0)); user = reader.GetInt64(1);
        }
        return await ReviewPhotoAsync(adminId, exchange, user, true, nowUtc, ct, approvalToken: token, checks: checks);
    }

    public async Task<bool> ReviewPhotoAsync(long adminUserId, Guid exchangeId, long userId, bool approve, DateTimeOffset nowUtc, CancellationToken ct, long? reviewerTelegramId = null, string? approvalToken = null, BlindReviewChecks checks = BlindReviewChecks.None)
    {
        if (adminUserId == 0 || (approve && (string.IsNullOrEmpty(approvalToken) || checks != BlindReviewChecks.Required))) return false;
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        if (approvalToken is not null && await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM BlindReviewChallenges c JOIN BlindExchangePhotos p ON p.ExchangeId=c.ExchangeId AND p.UserId=c.UserId
              AND p.Status='Pending' AND upper(p.Sha256)=upper(c.PhotoSha256)
            WHERE c.Token=$t AND c.AdminId=$a AND c.ExchangeId=$e AND c.UserId=$u AND c.ExpiresAtUtc>$at
              AND ($a<0 OR c.Checks=$required)
            """, ct, ("$t", approvalToken), ("$a", adminUserId), ("$e", Id(exchangeId)), ("$u", userId), ("$at", Dt(nowUtc)), ("$required", (int)BlindReviewChecks.Required)) != 1) return false;
        if (await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM BlindExchangeMembers WHERE ExchangeId=$e AND UserId IN ($admin,$reviewer)", ct,
            ("$e", Id(exchangeId)), ("$admin", adminUserId), ("$reviewer", reviewerTelegramId ?? adminUserId)) != 0) return false;
        if (await ScalarIntInTransaction(db, tx, $"SELECT COUNT(*) FROM BlindExchanges e WHERE e.Id=$e AND {BlindReviewEligible}", ct,
            ("$e", Id(exchangeId)), ("$now", Dt(nowUtc))) != 1) return false;
        await using (var review = db.CreateCommand())
        {
            review.Transaction = (SqliteTransaction)tx;
            review.CommandText = "UPDATE BlindExchangePhotos SET Status=$status,ReviewedBy=$admin,ReviewedAtUtc=$at WHERE ExchangeId=$e AND UserId=$u AND Status='Pending' AND EXISTS(SELECT 1 FROM BlindExchanges e WHERE e.Id=$e AND e.Status IN ('WaitingPhotos','Review') AND e.ExpiresAtUtc>$at)";
            Add(review, ("$status", approve ? "Approved" : "Rejected"), ("$admin", adminUserId), ("$at", Dt(nowUtc)), ("$e", Id(exchangeId)), ("$u", userId));
            if (await review.ExecuteNonQueryAsync(ct) != 1) return false;
        }
        if (!approve)
        {
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindExchanges SET Status='Rejected' WHERE Id=$e", ct, ("$e", Id(exchangeId)));
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "DELETE FROM BlindExchangePhotos WHERE ExchangeId=$e", ct, ("$e", Id(exchangeId)));
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindPairNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending','Failed')", ct, ("$e", Id(exchangeId)));
        }
        else
        {
            var approved = await ScalarIntInTransaction(db, (SqliteTransaction)tx, "SELECT COUNT(*) FROM BlindExchangePhotos WHERE ExchangeId=$e AND Status='Approved'", ct, ("$e", Id(exchangeId)));
            var required = await ScalarIntInTransaction(db, (SqliteTransaction)tx, "SELECT COUNT(*) FROM BlindExchangeMembers WHERE ExchangeId=$e", ct, ("$e", Id(exchangeId)));
            if (approved == 2 && required == 2) await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindExchanges SET Status='Ready' WHERE Id=$e", ct, ("$e", Id(exchangeId)));
        }
        await AddBlindAuditAsync(db, (SqliteTransaction)tx, exchangeId, adminUserId, approve ? "photo_approved" : "photo_rejected", nowUtc, ct);
        await ExecuteInTransactionAsync(db, tx, "DELETE FROM BlindReviewChallenges WHERE ExchangeId=$e AND UserId=$u", ct, ("$e", Id(exchangeId)), ("$u", userId));
        await WriteAdminAuditInTransactionAsync(db, tx, adminUserId, approve ? "blind.photo.approve" : "blind.photo.reject",
            $"{exchangeId:D}/{userId}", approve
                ? "审核员确认：普通档、本人、成年、自愿同意；人工判断非身份或年龄核验"
                : "盲盒照片人工拒绝", nowUtc, ct);
        var status = await ScalarTextInTransaction(db, tx, "SELECT Status FROM BlindExchanges WHERE Id=$e", ct, ("$e", Id(exchangeId)));
        if (status is "Ready" or "Rejected")
            await ExecuteInTransactionAsync(db, tx, """
                INSERT OR IGNORE INTO BlindReviewNotices(ExchangeId,RecipientUserId,Ready,AvailableAtUtc)
                SELECT ExchangeId,UserId,$ready,$at FROM BlindExchangeMembers WHERE ExchangeId=$e
                """, ct, ("$ready", status == "Ready" ? 1 : 0), ("$at", Dt(nowUtc)), ("$e", Id(exchangeId)));
        await tx.CommitAsync(ct);
        return true;
    }

    private const string BlindApprovedPair = """
        (SELECT COUNT(*) FROM BlindExchangeMembers m
          JOIN BlindExchangePhotos p ON p.ExchangeId=m.ExchangeId AND p.UserId=m.UserId AND p.Status='Approved'
          JOIN BlindExchangeInvites i ON i.UserId=m.UserId AND i.RevokedAtUtc IS NULL
            AND i.AcceptedAtUtc IS NOT NULL AND i.AcceptedAtUtc<=$at AND i.ConsentVersion='blind-own-photo-consent-v2'
          WHERE m.ExchangeId=e.Id)=2
        AND (SELECT COUNT(*) FROM BlindExchangeMembers m WHERE m.ExchangeId=e.Id)=2
        AND (SELECT COUNT(DISTINCT m.Role) FROM BlindExchangeMembers m
          WHERE m.ExchangeId=e.Id AND m.Role IN ('A','B'))=2
        """;

    public async Task<BlindAuthorizedPhoto?> GetMutuallyAuthorizedPhotoAsync(Guid exchangeId, long viewerId, DateTimeOffset nowUtc,
        IReadOnlyCollection<long> moderatorIds, bool audit, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT photo.ImageFileId,photo.Sha256 FROM BlindExchanges e
            JOIN BlindExchangeMembers viewer ON viewer.ExchangeId=e.Id AND viewer.UserId=$u
            JOIN BlindExchangeMembers partner ON partner.ExchangeId=e.Id AND partner.UserId<>viewer.UserId
            JOIN BlindExchangePhotos photo ON photo.ExchangeId=e.Id AND photo.UserId=partner.UserId AND photo.Status='Approved'
            WHERE e.Id=$e AND e.Status='Revealed' AND e.ExpiresAtUtc>$at AND e.UserAReveal=1 AND e.UserBReveal=1
              AND {BlindApprovedPair}
              AND {BlindNoLegacyBlocks}
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.ExchangeId=e.Id AND m.UserId IN (SELECT value FROM json_each($mods)))
              AND NOT EXISTS(SELECT 1 FROM Blocks b WHERE (b.BlockerUserId=viewer.UserId AND b.BlockedUserId=partner.UserId) OR (b.BlockerUserId=partner.UserId AND b.BlockedUserId=viewer.UserId))
              AND NOT EXISTS(SELECT 1 FROM Bans b WHERE b.UserId IN (viewer.UserId,partner.UserId) AND b.UntilUtc>$at)
            """;
        Add(cmd, ("$u", viewerId), ("$e", Id(exchangeId)), ("$at", Dt(nowUtc)), ("$mods", JsonSerializer.Serialize(moderatorIds)));
        BlindAuthorizedPhoto? photo;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            photo = await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetString(1)) : null;
        if (photo is not null && audit)
            await AddBlindAuditAsync(db, tx, exchangeId, viewerId, "portal_photo_access", nowUtc, ct);
        await tx.CommitAsync(ct);
        return photo;
    }

    public async Task CompletePortalNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE BlindExchangeOutbox SET Status='PortalNotified',SentAtUtc=$at WHERE Id=$id AND Status='PortalSending'";
        Add(cmd, ("$at", Dt(nowUtc)), ("$id", id));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RetryPortalNoticeAsync(long id, DateTimeOffset nowUtc, bool forbidden, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE BlindExchangeOutbox SET Status=CASE WHEN $forbidden=1 OR Attempts>=5 THEN 'PortalFailed' ELSE 'PortalPending' END,
              AvailableAtUtc=$next WHERE Id=$id AND Status='PortalSending'
            """;
        Add(cmd, ("$id", id), ("$forbidden", forbidden ? 1 : 0), ("$next", Dt(nowUtc.AddMinutes(5))));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> ConfirmRevealAsync(long userId, Guid exchangeId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        var role = await ScalarTextInTransaction(db, (SqliteTransaction)tx, $"""
            SELECT m.Role FROM BlindExchangeMembers m JOIN BlindExchanges e ON e.Id=m.ExchangeId
            JOIN BlindExchangeMembers p ON p.ExchangeId=m.ExchangeId AND p.UserId<>m.UserId
            WHERE m.UserId=$u AND e.Id=$e AND e.ExpiresAtUtc>$at AND e.Status IN ('Ready','Revealing','Revealed')
              AND {BlindApprovedPair}
              AND {BlindNoLegacyBlocks}
              AND NOT EXISTS(SELECT 1 FROM Blocks b WHERE (b.BlockerUserId=m.UserId AND b.BlockedUserId=p.UserId) OR (b.BlockerUserId=p.UserId AND b.BlockedUserId=m.UserId))
              AND NOT EXISTS(SELECT 1 FROM Bans b WHERE b.UserId IN (m.UserId,p.UserId) AND b.UntilUtc>$at)
            """, ct, ("$u", userId), ("$e", Id(exchangeId)), ("$at", Dt(nowUtc)));
        if (role is null) return false;
        var revealColumn = role == "A" ? "UserAReveal" : "UserBReveal";
        if (await ScalarIntInTransaction(db, tx, $"SELECT {revealColumn} FROM BlindExchanges WHERE Id=$e", ct,
            ("$e", Id(exchangeId))) != 0)
        {
            await tx.CommitAsync(ct);
            return true;
        }
        await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, $"UPDATE BlindExchanges SET {revealColumn}=1,Status=CASE WHEN (UserAReveal=1 OR '{role}'='A') AND (UserBReveal=1 OR '{role}'='B') THEN 'Revealed' ELSE 'Revealing' END WHERE Id=$e", ct, ("$e", Id(exchangeId)));
        var revealed = await ScalarTextInTransaction(db, (SqliteTransaction)tx, "SELECT Status FROM BlindExchanges WHERE Id=$e", ct, ("$e", Id(exchangeId))) == "Revealed";
        if (revealed)
        {
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindPairNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending')", ct, ("$e", Id(exchangeId)));
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindReviewNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending')", ct, ("$e", Id(exchangeId)));
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "INSERT OR IGNORE INTO BlindExchangeOutbox(ExchangeId,RecipientUserId,AvailableAtUtc) SELECT m.ExchangeId,m.UserId,$at FROM BlindExchangeMembers m WHERE m.ExchangeId=$e", ct, ("$at", Dt(nowUtc)), ("$e", Id(exchangeId)));
        }
        await AddBlindAuditAsync(db, (SqliteTransaction)tx, exchangeId, userId, revealed ? "both_revealed" : "reveal_confirmed", nowUtc, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> WithdrawAsync(long userId, Guid exchangeId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        var updated = await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, """
            UPDATE BlindExchanges SET Status='Withdrawn' WHERE Id=$e
              AND (Status IN ('WaitingPhotos','Review','Ready','Revealing') OR
                (Status='Revealed' AND NOT EXISTS(SELECT 1 FROM BlindExchangeOutbox o
                WHERE o.ExchangeId=$e AND (o.Status IN ('Sending','Sent') OR (o.Attempts>0 AND o.Status NOT IN ('PortalNotified','PortalPending','PortalFailed','PortalSending'))))))
              AND EXISTS(SELECT 1 FROM BlindExchangeMembers WHERE ExchangeId=$e AND UserId=$u)
            """, ct, ("$e", Id(exchangeId)), ("$u", userId));
        if (updated != 1) return false;
        await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "DELETE FROM BlindExchangePhotos WHERE ExchangeId=$e", ct, ("$e", Id(exchangeId)));
        await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "DELETE FROM BlindExchangeOutbox WHERE ExchangeId=$e", ct, ("$e", Id(exchangeId)));
        await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindReviewNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending')", ct, ("$e", Id(exchangeId)));
        await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindPairNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending')", ct, ("$e", Id(exchangeId)));
        await AddBlindAuditAsync(db, (SqliteTransaction)tx, exchangeId, userId, "withdrawn", nowUtc, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task CloseDisabledExchangesAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        // A disabled feature must not retain consent or usable invitations for a later rollout.
        await ExecuteInTransactionAsync(db, tx, """
            INSERT INTO BlindExchangeAudit(ExchangeId,ActorUserId,Action,CreatedAtUtc)
            SELECT 'invite',UserId,'feature_disabled_invite_revoked', $at FROM BlindExchangeInvites WHERE RevokedAtUtc IS NULL;
            UPDATE BlindExchangeInvites SET RevokedAtUtc=$at,AcceptedAtUtc=NULL,ConsentVersion=NULL,
              InviteToken=lower(hex(randomblob(16))) WHERE RevokedAtUtc IS NULL;
            """, ct, ("$at", Dt(nowUtc)));
        var ids = new List<string>();
        await using (var find = db.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = """
                SELECT Id FROM BlindExchanges e
                WHERE Status IN ('WaitingPhotos','Review','Ready','Revealing')
                   OR (Status='Revealed' AND EXISTS(SELECT 1 FROM BlindExchangePhotos p WHERE p.ExchangeId=e.Id))
                """;
            await using var reader = await find.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        }
        foreach (var id in ids)
        {
            var inFlight = await ScalarIntInTransaction(db, tx, """
                SELECT COUNT(*) FROM BlindExchangeOutbox WHERE ExchangeId=$e
                  AND (Status IN ('Sending','Sent','Uncertain') OR (Attempts>0 AND Status NOT IN ('PortalNotified','PortalPending','PortalFailed','PortalSending')))
                """, ct, ("$e", id));
            if (inFlight > 0)
                await MarkBlindExchangeUncertainAsync(db, tx, id, nowUtc, ct);
            await ExecuteInTransactionAsync(db, tx, """
                UPDATE BlindExchanges SET Status='Withdrawn' WHERE Id=$e AND Status<>'DeliveryUncertain';
                DELETE FROM BlindExchangePhotos WHERE ExchangeId=$e;
                DELETE FROM BlindExchangeOutbox WHERE ExchangeId=$e AND $flight=0;
                UPDATE BlindPairNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending');
                UPDATE BlindReviewNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending');
                """, ct, ("$e", id), ("$flight", inFlight));
            await AddBlindAuditAsync(db, tx, Guid.Parse(id), 0, "feature_disabled", nowUtc, ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task CloseExpiredExchangesAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        await MarkExpiredBlindClaimsUncertainAsync(db, tx, nowUtc, ct);
        var expiredIds = new List<string>();
        await using (var find = db.CreateCommand())
        {
            find.Transaction = (SqliteTransaction)tx;
            find.CommandText = "SELECT Id FROM BlindExchanges WHERE Status IN ('WaitingPhotos','Review','Ready','Revealing','Revealed') AND ExpiresAtUtc<=$at";
            Add(find, ("$at", Dt(nowUtc)));
            await using var reader = await find.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) expiredIds.Add(reader.GetString(0));
        }
        foreach (var id in expiredIds)
        {
            var inFlight = await ScalarIntInTransaction(db, (SqliteTransaction)tx, "SELECT COUNT(*) FROM BlindExchangeOutbox WHERE ExchangeId=$e AND (Status='Sending' OR (Status='Pending' AND Attempts>0) OR (Status='Sent' AND EXISTS(SELECT 1 FROM BlindExchangeOutbox p WHERE p.ExchangeId=$e AND p.Status NOT IN ('Sent','PortalNotified','PortalPending','PortalFailed','PortalSending'))))", ct, ("$e", id));
            if (inFlight > 0)
                await MarkBlindExchangeUncertainAsync(db, (SqliteTransaction)tx, id, nowUtc, ct);
            if (inFlight > 0 && await ScalarTextInTransaction(db, (SqliteTransaction)tx, "SELECT Status FROM BlindExchanges WHERE Id=$e", ct, ("$e", id)) == "DeliveryUncertain")
                continue;
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindExchanges SET Status='Expired' WHERE Id=$e", ct, ("$e", id));
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "INSERT INTO BlindExchangeAudit(ExchangeId,ActorUserId,Action,CreatedAtUtc) VALUES($e,0,'expired',$at)", ct, ("$e", id), ("$at", Dt(nowUtc)));
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "DELETE FROM BlindExchangePhotos WHERE ExchangeId=$e", ct, ("$e", id));
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "DELETE FROM BlindExchangeOutbox WHERE ExchangeId=$e", ct, ("$e", id));
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindReviewNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending')", ct, ("$e", id));
            await ExecuteInTransactionAsync(db, (SqliteTransaction)tx, "UPDATE BlindPairNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending')", ct, ("$e", id));
        }
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<BlindExchangeDelivery>> GetDueDeliveriesAsync(DateTimeOffset nowUtc, int take, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null)
    {
        var items = new List<BlindExchangeDelivery>();
        await using var db = await Connected(ct);
        await using (var recover = db.CreateCommand())
        {
            recover.CommandText = """
                UPDATE BlindExchangeOutbox SET Status=CASE WHEN Attempts>=5 THEN 'PortalFailed' ELSE 'PortalPending' END
                WHERE Status='PortalSending' AND AvailableAtUtc<=$at
                """;
            Add(recover, ("$at", Dt(nowUtc)));
            await recover.ExecuteNonQueryAsync(ct);
        }
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT o.Id,o.ExchangeId,o.RecipientUserId
            FROM BlindExchangeOutbox o
            JOIN BlindExchangeMembers m ON m.ExchangeId=o.ExchangeId AND m.UserId=o.RecipientUserId
            JOIN BlindExchangeMembers partner ON partner.ExchangeId=o.ExchangeId AND partner.UserId<>o.RecipientUserId
            JOIN BlindExchangePhotos p ON p.ExchangeId=o.ExchangeId AND p.UserId=partner.UserId AND p.Status='Approved'
            JOIN BlindExchanges e ON e.Id=o.ExchangeId AND e.Status='Revealed' AND e.ExpiresAtUtc>$at
            WHERE ((o.Status='Pending' AND o.Attempts=0) OR (o.Status='PortalPending' AND o.Attempts<5)) AND o.AvailableAtUtc<=$at
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers x WHERE x.ExchangeId=o.ExchangeId
                AND x.UserId IN (SELECT value FROM json_each($moderators)))
              AND e.UserAReveal=1 AND e.UserBReveal=1 AND {BlindApprovedPair}
              AND {BlindNoLegacyBlocks}
              AND NOT EXISTS(SELECT 1 FROM Blocks b WHERE (b.BlockerUserId=m.UserId AND b.BlockedUserId=partner.UserId) OR (b.BlockerUserId=partner.UserId AND b.BlockedUserId=m.UserId))
              AND NOT EXISTS(SELECT 1 FROM Bans b WHERE b.UserId IN (m.UserId,partner.UserId) AND b.UntilUtc>$at)
            ORDER BY o.Id LIMIT $take
            """;
        Add(cmd, ("$at", Dt(nowUtc)), ("$take", Math.Clamp(take, 1, 100)),
            ("$moderators", JsonSerializer.Serialize(moderatorIds ?? [])));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new BlindExchangeDelivery(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetInt64(2)));
        return items;
    }

    public Task<bool> TryClaimPortalNoticeAsync(long id, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long> moderatorIds)
        => TryClaimDeliveryAsync(id, nowUtc, ct, moderatorIds, portal: true);

    internal async Task<bool> TryClaimDeliveryAsync(long id, DateTimeOffset nowUtc, CancellationToken ct, IReadOnlyCollection<long>? moderatorIds = null, bool portal = false)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        var claimed = await ExecuteInTransactionAsync(db, tx, $"""
            UPDATE BlindExchangeOutbox SET Status=CASE WHEN $portal=1 THEN 'PortalSending' ELSE 'Sending' END,Attempts=Attempts+1,AvailableAtUtc=$lease
            WHERE Id=$id AND ((Status='Pending' AND Attempts=0) OR ($portal=1 AND Status='PortalPending' AND Attempts<5)) AND AvailableAtUtc<=$at
              AND EXISTS(SELECT 1 FROM BlindExchanges e WHERE e.Id=BlindExchangeOutbox.ExchangeId AND e.Status='Revealed' AND e.ExpiresAtUtc>$at
                AND e.UserAReveal=1 AND e.UserBReveal=1 AND {BlindApprovedPair} AND {BlindNoLegacyBlocks})
              AND NOT EXISTS(SELECT 1 FROM BlindExchangeMembers m WHERE m.ExchangeId=BlindExchangeOutbox.ExchangeId
                AND m.UserId IN (SELECT value FROM json_each($moderators)))
              AND NOT EXISTS(
                SELECT 1 FROM BlindExchangeMembers a JOIN BlindExchangeMembers b ON b.ExchangeId=a.ExchangeId AND b.UserId<>a.UserId
                WHERE a.ExchangeId=BlindExchangeOutbox.ExchangeId AND
                  (EXISTS(SELECT 1 FROM Blocks x WHERE x.BlockerUserId=a.UserId AND x.BlockedUserId=b.UserId)
                   OR EXISTS(SELECT 1 FROM Bans n WHERE n.UserId IN (a.UserId,b.UserId) AND n.UntilUtc>$at)))
            """, ct, ("$lease", Dt(nowUtc.AddMinutes(2))), ("$id", id), ("$at", Dt(nowUtc)),
            ("$moderators", JsonSerializer.Serialize(moderatorIds ?? [])), ("$portal", portal ? 1 : 0));
        await tx.CommitAsync(ct);
        return claimed == 1;
    }

    private static async Task CloseIneligibleBlindExchangesAsync(SqliteConnection db, SqliteTransaction tx,
        long userId, long? otherUserId, DateTimeOffset now, CancellationToken ct)
    {
        var ids = new List<string>();
        await using (var find = db.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = """
                SELECT e.Id FROM BlindExchanges e JOIN BlindExchangeMembers m ON m.ExchangeId=e.Id
                WHERE m.UserId=$u AND e.Status IN ('WaitingPhotos','Review','Ready','Revealing','Revealed')
                  AND ($other=0 OR EXISTS(SELECT 1 FROM BlindExchangeMembers p WHERE p.ExchangeId=e.Id AND p.UserId=$other))
                """;
            Add(find, ("$u", userId), ("$other", otherUserId ?? 0));
            await using var reader = await find.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        }
        foreach (var id in ids)
        {
            var inFlight = await ScalarIntInTransaction(db, tx, """
                SELECT COUNT(*) FROM BlindExchangeOutbox WHERE ExchangeId=$e AND
                  (Status='Sending' OR (Status='Pending' AND Attempts>0) OR (Status='Sent' AND EXISTS(
                    SELECT 1 FROM BlindExchangeOutbox p WHERE p.ExchangeId=$e AND p.Status NOT IN ('Sent','PortalNotified','PortalPending','PortalFailed','PortalSending'))))
                """, ct, ("$e", id));
            if (inFlight > 0) await MarkBlindExchangeUncertainAsync(db, tx, id, now, ct);
            await ExecuteInTransactionAsync(db, tx, """
                UPDATE BlindExchanges SET Status='Withdrawn' WHERE Id=$e AND Status<>'DeliveryUncertain';
                DELETE FROM BlindExchangePhotos WHERE ExchangeId=$e;
                DELETE FROM BlindExchangeOutbox WHERE ExchangeId=$e AND $flight=0;
                UPDATE BlindPairNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending');
                UPDATE BlindReviewNotices SET Status='Cancelled' WHERE ExchangeId=$e AND Status IN ('Pending','Sending');
                """, ct, ("$e", id), ("$flight", inFlight));
            await AddBlindAuditAsync(db, tx, Guid.Parse(id), userId,
                otherUserId is null ? "participant_banned" : "participants_blocked", now, ct);
        }
    }

    private static async Task MarkExpiredBlindClaimsUncertainAsync(SqliteConnection db, SqliteTransaction tx, DateTimeOffset now, CancellationToken ct)
    {
        var ids = new List<string>();
        await using (var find = db.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = "SELECT DISTINCT ExchangeId FROM BlindExchangeOutbox WHERE (Status='Sending' AND AvailableAtUtc<=$at) OR (Status='Pending' AND Attempts>0)";
            Add(find, ("$at", Dt(now)));
            await using var reader = await find.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        }
        foreach (var id in ids) await MarkBlindExchangeUncertainAsync(db, tx, id, now, ct);
    }

    private static async Task MarkBlindExchangeUncertainAsync(SqliteConnection db, SqliteTransaction tx, string exchangeId, DateTimeOffset now, CancellationToken ct)
    {
        var changed = await ExecuteInTransactionAsync(db, tx, "UPDATE BlindExchanges SET Status='DeliveryUncertain' WHERE Id=$e AND Status='Revealed'", ct, ("$e", exchangeId));
        if (changed != 1) return;
        await ExecuteInTransactionAsync(db, tx, "UPDATE BlindExchangeOutbox SET Status=CASE WHEN Status='Sending' OR Attempts>0 THEN 'Uncertain' ELSE 'Cancelled' END WHERE ExchangeId=$e AND Status IN ('Pending','Sending'); DELETE FROM BlindExchangePhotos WHERE ExchangeId=$e; INSERT INTO BlindExchangeAudit(ExchangeId,ActorUserId,Action,CreatedAtUtc) VALUES($e,0,'delivery_uncertain',$at)", ct, ("$e", exchangeId), ("$at", Dt(now)));
    }

    internal async Task MarkDeliveryUncertainAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var exchange = await ScalarTextInTransaction(db, tx, "SELECT ExchangeId FROM BlindExchangeOutbox WHERE Id=$id AND Status='Sending'", ct, ("$id", id));
        if (exchange is not null) await MarkBlindExchangeUncertainAsync(db, tx, exchange, nowUtc, ct);
        await tx.CommitAsync(ct);
    }

    internal async Task CompleteDeliveryAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        string? exchangeId;
        await using (var find = db.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = "SELECT ExchangeId FROM BlindExchangeOutbox WHERE Id=$id AND Status='Sending'";
            find.Parameters.AddWithValue("$id", id);
            exchangeId = await find.ExecuteScalarAsync(ct) as string;
        }
        if (exchangeId is null) return;
        await ExecuteInTransactionAsync(db, tx, "UPDATE BlindExchangeOutbox SET Status='Sent',SentAtUtc=$at WHERE Id=$id AND Status='Sending'", ct, ("$at", Dt(nowUtc)), ("$id", id));
        var pending = await ScalarIntInTransaction(db, tx, "SELECT COUNT(*) FROM BlindExchangeOutbox WHERE ExchangeId=$e AND Status<>'Sent'", ct, ("$e", exchangeId));
        if (pending == 0)
            await ExecuteInTransactionAsync(db, tx, "DELETE FROM BlindExchangePhotos WHERE ExchangeId=$e", ct, ("$e", exchangeId));
        await tx.CommitAsync(ct);
    }

    private static async Task AddBlindAuditAsync(SqliteConnection db, SqliteTransaction tx, Guid exchangeId, long actorId, string action, DateTimeOffset at, CancellationToken ct)
        => await ExecuteInTransactionAsync(db, tx, "INSERT INTO BlindExchangeAudit(ExchangeId,ActorUserId,Action,CreatedAtUtc) VALUES($e,$u,$a,$at)", ct, ("$e", exchangeId == Guid.Empty ? "invite" : Id(exchangeId)), ("$u", actorId), ("$a", action), ("$at", Dt(at)));

    private static async Task<int> ExecuteInTransactionAsync(SqliteConnection db, SqliteTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx; cmd.CommandText = sql; Add(cmd, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string?> ScalarTextInTransaction(SqliteConnection db, SqliteTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx; cmd.CommandText = sql; Add(cmd, args);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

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
    public async Task AddAsync(ConversationMessage message, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        await using (var add = db.CreateCommand())
        {
            add.Transaction = tx;
            add.CommandText = "INSERT INTO Messages(Id,ThreadId,FromUserId,ToUserId,Content,CreatedAtUtc) VALUES($id,$thread,$from,$to,$content,$created)";
            Add(add, ("$id", Id(message.Id)), ("$thread", Id(message.ThreadId)), ("$from", message.FromUserId), ("$to", message.ToUserId), ("$content", message.Content), ("$created", Dt(message.CreatedAtUtc)));
            await add.ExecuteNonQueryAsync(ct);
        }
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO ConversationMessageOutbox(MessageId,AvailableAtUtc) VALUES($id,$at)", ct,
            ("$id", Id(message.Id)), ("$at", Dt(message.CreatedAtUtc)));
        await tx.CommitAsync(ct);
    }

    private static async Task<bool> CanEditReplyInTransactionAsync(SqliteConnection db, SqliteTransaction tx,
        long userId, Guid threadId, DateTimeOffset now, CancellationToken ct)
    {
        var eligible = await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM Threads t JOIN Bottles b ON b.Id=t.BottleId
            WHERE t.Id=$thread AND $u IN (t.AuthorUserId,t.PickerUserId) AND b.IsDeleted=0
              AND (b.IsNightSea=0 OR (SELECT COUNT(*) FROM NightSeaAdultConsents c
                WHERE c.UserId IN (t.AuthorUserId,t.PickerUserId) AND c.ConfirmedAtUtc<=$at)=2)
              AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords p WHERE p.BottleId=b.Id AND p.Status<>'Published')
              AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
              AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
              AND NOT EXISTS(SELECT 1 FROM MessageReports r WHERE r.ThreadId=t.Id AND r.Status='Pending' AND r.Reason IN ('minor','violence'))
              AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId IN (t.AuthorUserId,t.PickerUserId) AND n.UntilUtc>$at)
              AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE
                (x.BlockerUserId=t.AuthorUserId AND x.BlockedUserId=t.PickerUserId) OR
                (x.BlockerUserId=t.PickerUserId AND x.BlockedUserId=t.AuthorUserId))
            """, ct, ("$thread", Id(threadId)), ("$u", userId), ("$at", Dt(now)));
        if (eligible != 1) return false;
        var states = await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM UserStates s JOIN Threads t ON t.Id=$thread
            WHERE s.UserId IN (t.AuthorUserId,t.PickerUserId)
              AND (NOT user_state_valid(s.Json,s.UserId)
                OR EXISTS(SELECT 1 FROM json_each(CASE WHEN json_valid(s.Json) THEN s.Json ELSE '{}' END,'$.blockedThreadIds') j WHERE j.value=$thread)
                OR EXISTS(SELECT 1 FROM json_each(CASE WHEN json_valid(s.Json) THEN s.Json ELSE '{}' END,'$.blockedUserIds') j WHERE j.type='integer'
                  AND j.value=CASE WHEN s.UserId=t.AuthorUserId THEN t.PickerUserId ELSE t.AuthorUserId END))
            """, ct, ("$thread", Id(threadId)));
        return states == 0;
    }

    public async Task AppendReplyDraftAsync(long userId, Guid draftId, string line, CancellationToken ct, int? messageId = null)
    {
        var addition = (line ?? "").Trim();
        if (addition.Length == 0) throw new InvalidOperationException("回复内容不能为空。");
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var state = json is null ? null : JsonSerializer.Deserialize<UserState>(json, JsonOptions);
        if (state?.IsReplying != true || state.ReplyDraftId != draftId || state.ReplyThreadId is null)
            throw new InvalidOperationException("回复草稿已失效，请重新开始回复。");
        if (!await CanEditReplyInTransactionAsync(db, tx, userId, state.ReplyThreadId.Value, _transactionClock?.UtcNow ?? DateTimeOffset.UtcNow, ct))
            throw new InvalidOperationException("此会话暂不可回复。");
        if (!await ClaimDraftMessageAsync(db, tx, userId, draftId, messageId, DateTimeOffset.UtcNow, ct)) return;
        var next = string.IsNullOrWhiteSpace(state.ReplyDraft) ? addition : state.ReplyDraft + "\n" + addition;
        if (next.Length > 500) throw new InvalidOperationException("匿名回复最多 500 字。");
        state.ReplyDraft = next;
        await ExecuteInTransactionAsync(db, tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
            ("$j", JsonSerializer.Serialize(state, JsonOptions)), ("$u", userId));
        await tx.CommitAsync(ct);
    }

    public async Task<bool> CancelReplyAsync(long userId, Guid draftId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        var state = json is null ? null : JsonSerializer.Deserialize<UserState>(json, JsonOptions);
        if (state?.IsReplying != true || (state.ReplyDraftId ?? Guid.Empty) != draftId) return false;
        state.IsReplying = false;
        state.ReplyThreadId = null;
        state.ReplyDraftId = null;
        state.ReplyDraft = "";
        await ExecuteInTransactionAsync(db, tx, "UPDATE UserStates SET Json=$j WHERE UserId=$u", ct,
            ("$j", JsonSerializer.Serialize(state, JsonOptions)), ("$u", userId));
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<ConversationMessage?> FindCommittedReplyAsync(long userId, Guid draftId, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.Id,m.ThreadId,m.FromUserId,m.ToUserId,m.Content,m.CreatedAtUtc
            FROM ReplyDraftReceipts r JOIN Messages m ON m.Id=r.MessageId
            WHERE r.UserId=$u AND r.DraftId=$d AND m.FromUserId=$u AND m.IsDeleted=0
            """;
        Add(cmd, ("$u", userId), ("$d", Id(draftId)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new ConversationMessage { Id=Guid.Parse(reader.GetString(0)), ThreadId=Guid.Parse(reader.GetString(1)),
            FromUserId=reader.GetInt64(2), ToUserId=reader.GetInt64(3), Content=reader.GetString(4),
            CreatedAtUtc=ParseDt(reader.GetString(5)), ReplyDraftId=draftId };
    }

    public async Task CommitReplyAsync(ConversationMessage message, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null)
        {
            nowUtc = _transactionClock.UtcNow;
        }
        if (message.ReplyDraftId is { } prior && await ScalarIntInTransaction(db, tx,
            "SELECT COUNT(*) FROM ReplyDraftReceipts WHERE UserId=$u AND DraftId=$d", ct,
            ("$u", message.FromUserId), ("$d", Id(prior))) != 0) return;
        string? json;
        await using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT Json FROM UserStates WHERE UserId=$u";
            read.Parameters.AddWithValue("$u", message.FromUserId);
            json = await read.ExecuteScalarAsync(ct) as string;
        }

        if (!TryReadParticipantState(json, message.FromUserId, out var savedState))
            throw new InvalidOperationException("用户状态无法核实，请联系管理员。");
        var current = savedState ?? new UserState { UserId = message.FromUserId };
        if (!current.IsReplying || current.ReplyThreadId != message.ThreadId || current.ReplyDraftId != message.ReplyDraftId || current.ReplyDraft.Trim() != message.Content)
            throw new InvalidOperationException("回复草稿已变化或已提交，请重新确认后再发送。");

        var eligible = await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM Threads t JOIN Bottles b ON b.Id=t.BottleId
            WHERE t.Id=$thread AND b.IsDeleted=0
              AND (b.IsNightSea=0 OR (SELECT COUNT(*) FROM NightSeaAdultConsents c WHERE c.UserId IN ($from,$to) AND c.ConfirmedAtUtc<=$at)=2)
              AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords p WHERE p.BottleId=b.Id AND p.Status<>'Published')
              AND ((t.AuthorUserId=$from AND t.PickerUserId=$to) OR (t.PickerUserId=$from AND t.AuthorUserId=$to))
              AND NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
              AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
              AND NOT EXISTS(SELECT 1 FROM MessageReports r WHERE r.ThreadId=t.Id AND r.Status='Pending' AND r.Reason IN ('minor','violence'))
              AND NOT EXISTS(SELECT 1 FROM Blocks x WHERE (x.BlockerUserId=$from AND x.BlockedUserId=$to) OR (x.BlockerUserId=$to AND x.BlockedUserId=$from))
              AND NOT EXISTS(SELECT 1 FROM Bans n WHERE n.UserId IN ($from,$to) AND n.UntilUtc>$at)
            """, ct, ("$thread", Id(message.ThreadId)), ("$from", message.FromUserId), ("$to", message.ToUserId), ("$at", Dt(nowUtc)));
        if (eligible != 1) throw new InvalidOperationException("此会话暂不可回复。");
        foreach (var (participant, other) in new[] { (message.FromUserId, message.ToUserId), (message.ToUserId, message.FromUserId) })
        {
            var stateJson = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", participant));
            if (!TryReadParticipantState(stateJson, participant, out var state))
                throw new InvalidOperationException("会话参与者状态无法核实，请联系管理员。");
            if (state?.BlockedThreadIds.Contains(message.ThreadId) == true || state?.BlockedUserIds.Contains(other) == true)
                throw new InvalidOperationException("此会话已被屏蔽，不能继续回复。");
        }

        current.IsReplying = false;
        current.ReplyThreadId = null;
        current.ReplyDraftId = null;
        current.ReplyDraft = "";
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO Messages(Id,ThreadId,FromUserId,ToUserId,Content,CreatedAtUtc) VALUES($id,$thread,$from,$to,$content,$created)", ct,
            ("$id", Id(message.Id)), ("$thread", Id(message.ThreadId)), ("$from", message.FromUserId), ("$to", message.ToUserId), ("$content", message.Content), ("$created", Dt(nowUtc)));
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO ConversationMessageOutbox(MessageId,AvailableAtUtc) VALUES($id,$at)", ct,
            ("$id", Id(message.Id)), ("$at", Dt(nowUtc)));
        if (message.ReplyDraftId is { } draftId)
            await ExecuteInTransactionAsync(db, tx, "INSERT INTO ReplyDraftReceipts(UserId,DraftId,MessageId,CreatedAtUtc) VALUES($u,$d,$m,$at)", ct,
                ("$u", message.FromUserId), ("$d", Id(draftId)), ("$m", Id(message.Id)), ("$at", Dt(nowUtc)));
        await ExecuteInTransactionAsync(db, tx, "UPDATE Threads SET LastMessageAtUtc=$at WHERE Id=$thread", ct,
            ("$at", Dt(nowUtc)), ("$thread", Id(message.ThreadId)));
        await ExecuteInTransactionAsync(db, tx, "INSERT INTO UserStates(UserId,Json) VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json", ct,
            ("$u", current.UserId), ("$j", JsonSerializer.Serialize(current, JsonOptions)));
        var bottleId = await ScalarTextInTransaction(db, tx, "SELECT BottleId FROM Threads WHERE Id=$thread", ct, ("$thread", Id(message.ThreadId)));
        await RecordBottleEventInTransactionAsync(db, tx, message.FromUserId, Guid.Parse(bottleId!), "reply", nowUtc, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ConversationDelivery>> GetDueConversationDeliveriesAsync(DateTimeOffset nowUtc, int take, CancellationToken ct)
    {
        var items = new List<ConversationDelivery>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT o.Id,m.Id,m.ThreadId,b.BottleNo,m.ToUserId,m.Content FROM ConversationMessageOutbox o
            JOIN Messages m ON m.Id=o.MessageId JOIN Threads t ON t.Id=m.ThreadId JOIN Bottles b ON b.Id=t.BottleId
            WHERE o.Status IN ('Pending','Sending') AND o.AvailableAtUtc<=$at
              AND (b.IsDeleted=1 OR m.IsDeleted=1 OR (
                NOT EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                AND NOT EXISTS(SELECT 1 FROM PhotoBottleRecords f WHERE f.BottleId=b.Id AND f.Status<>'Published')
                AND NOT EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')))
              AND NOT EXISTS(SELECT 1 FROM MessageReports r WHERE r.ThreadId=m.ThreadId
                AND r.Status='Pending' AND r.Reason IN ('minor','violence'))
            ORDER BY o.Id LIMIT $take
            """;
        Add(cmd, ("$at", Dt(nowUtc)), ("$take", Math.Clamp(take, 1, 100)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new ConversationDelivery(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)), reader.GetString(3), reader.GetInt64(4), reader.GetString(5)));
        return items;
    }

    public async Task<bool> TryClaimConversationDeliveryAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        if (_transactionClock is not null) nowUtc = _transactionClock.UtcNow;
        string? messageId;
        await using (var find = db.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = "SELECT MessageId FROM ConversationMessageOutbox WHERE Id=$id AND Status IN ('Pending','Sending') AND AvailableAtUtc<=$at";
            Add(find, ("$id", id), ("$at", Dt(nowUtc)));
            messageId = await find.ExecuteScalarAsync(ct) as string;
        }
        if (messageId is null) { await tx.CommitAsync(ct); return false; }

        if (await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM Messages m JOIN Threads t ON t.Id=m.ThreadId JOIN Bottles b ON b.Id=t.BottleId
            WHERE m.Id=$id AND m.IsDeleted=0 AND b.IsDeleted=0 AND (
              EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
              OR EXISTS(SELECT 1 FROM PhotoBottleRecords f WHERE f.BottleId=b.Id AND f.Status<>'Published')
              OR EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending'))
            """, ct, ("$id", messageId)) > 0)
        {
            await ExecuteInTransactionAsync(db, tx, "UPDATE ConversationMessageOutbox SET Status='Pending',AvailableAtUtc=$next WHERE Id=$id", ct,
                ("$next", Dt(nowUtc)), ("$id", id));
            await tx.CommitAsync(ct);
            return false;
        }

        if (await ScalarIntInTransaction(db, tx, """
            SELECT COUNT(*) FROM Messages m JOIN MessageReports r ON r.ThreadId=m.ThreadId
            WHERE m.Id=$id AND r.Status='Pending' AND r.Reason IN ('minor','violence')
            """, ct, ("$id", messageId)) > 0)
        {
            await ExecuteInTransactionAsync(db, tx, "UPDATE ConversationMessageOutbox SET Status='Pending',AvailableAtUtc=$next WHERE Id=$id", ct,
                ("$next", Dt(nowUtc)), ("$id", id));
            await tx.CommitAsync(ct);
            return false;
        }

        long fromUserId, toUserId;
        Guid threadId;
        bool suppressed;
        await using (var find = db.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = """
                SELECT m.FromUserId,m.ToUserId,m.ThreadId,
                  (m.IsDeleted<>0 OR b.IsDeleted<>0
                   OR (b.IsNightSea=1 AND (SELECT COUNT(*) FROM NightSeaAdultConsents c WHERE c.UserId IN (m.FromUserId,m.ToUserId) AND c.ConfirmedAtUtc<=$at)<>2)
                   OR EXISTS(SELECT 1 FROM Bans n WHERE n.UserId IN (m.FromUserId,m.ToUserId) AND n.UntilUtc>$at)
                   OR EXISTS(SELECT 1 FROM Blocks x WHERE (x.BlockerUserId=m.FromUserId AND x.BlockedUserId=m.ToUserId)
                     OR (x.BlockerUserId=m.ToUserId AND x.BlockedUserId=m.FromUserId)))
                FROM Messages m JOIN Threads t ON t.Id=m.ThreadId JOIN Bottles b ON b.Id=t.BottleId WHERE m.Id=$id
                """;
            find.Parameters.AddWithValue("$id", messageId);
            find.Parameters.AddWithValue("$at", Dt(nowUtc));
            await using var reader = await find.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) { await tx.CommitAsync(ct); return false; }
            fromUserId = reader.GetInt64(0); toUserId = reader.GetInt64(1); threadId = Guid.Parse(reader.GetString(2)); suppressed = reader.GetInt64(3) != 0;
        }
        if (!suppressed)
        {
            foreach (var (participantId, other) in new[] { (fromUserId, toUserId), (toUserId, fromUserId) })
            {
                var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", participantId));
                if (json is null) continue;
                if (!TryReadParticipantState(json, participantId, out var state)) { suppressed = true; break; }
                if (state?.BlockedThreadIds.Contains(threadId) == true || state?.BlockedUserIds.Contains(other) == true)
                { suppressed = true; break; }
            }
        }
        if (suppressed)
        {
            await ExecuteInTransactionAsync(db, tx, "UPDATE ConversationMessageOutbox SET Status='Cancelled' WHERE Id=$id", ct, ("$id", id));
            await tx.CommitAsync(ct);
            return false;
        }
        await ExecuteInTransactionAsync(db, tx, "UPDATE ConversationMessageOutbox SET Status='Failed' WHERE Id=$id AND Status IN ('Pending','Sending') AND AvailableAtUtc<=$at AND Attempts>=5", ct,
            ("$id", id), ("$at", Dt(nowUtc)));
        var claimed = await ExecuteInTransactionAsync(db, tx, "UPDATE ConversationMessageOutbox SET Status='Sending',Attempts=Attempts+1,AvailableAtUtc=$lease WHERE Id=$id AND Status IN ('Pending','Sending') AND AvailableAtUtc<=$at AND Attempts<5", ct,
            ("$lease", Dt(nowUtc.AddMinutes(2))), ("$id", id), ("$at", Dt(nowUtc))) == 1;
        await tx.CommitAsync(ct);
        return claimed;
    }

    public async Task<bool> CanDeliverConversationAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        nowUtc = _transactionClock?.UtcNow ?? nowUtc;
        long from, to;
        Guid thread;
        bool suppressed, held;
        await using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT m.FromUserId,m.ToUserId,m.ThreadId,
                  (m.IsDeleted<>0 OR b.IsDeleted<>0
                   OR (b.IsNightSea=1 AND (SELECT COUNT(*) FROM NightSeaAdultConsents c WHERE c.UserId IN (m.FromUserId,m.ToUserId) AND c.ConfirmedAtUtc<=$at)<>2)
                   OR EXISTS(SELECT 1 FROM Bans n WHERE n.UserId IN (m.FromUserId,m.ToUserId) AND n.UntilUtc>$at)
                   OR EXISTS(SELECT 1 FROM Blocks x WHERE (x.BlockerUserId=m.FromUserId AND x.BlockedUserId=m.ToUserId)
                     OR (x.BlockerUserId=m.ToUserId AND x.BlockedUserId=m.FromUserId))),
                  (EXISTS(SELECT 1 FROM BottleModerationHolds h WHERE h.BottleId=b.Id)
                   OR EXISTS(SELECT 1 FROM PhotoBottleRecords f WHERE f.BottleId=b.Id AND f.Status<>'Published')
                   OR EXISTS(SELECT 1 FROM StorySegmentReports r WHERE r.BottleId=b.Id AND r.Status='Pending')
                   OR EXISTS(SELECT 1 FROM MessageReports r WHERE r.ThreadId=t.Id AND r.Status='Pending' AND r.Reason IN ('minor','violence')))
                FROM ConversationMessageOutbox o JOIN Messages m ON m.Id=o.MessageId
                JOIN Threads t ON t.Id=m.ThreadId JOIN Bottles b ON b.Id=t.BottleId
                WHERE o.Id=$id AND o.Status='Sending' AND o.AvailableAtUtc>$at
                """;
            Add(cmd, ("$id", id), ("$at", Dt(nowUtc)));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return false;
            from = reader.GetInt64(0); to = reader.GetInt64(1); thread = Guid.Parse(reader.GetString(2));
            suppressed = reader.GetInt64(3) != 0; held = reader.GetInt64(4) != 0;
        }
        foreach (var (user, other) in new[] { (from, to), (to, from) })
        {
            var json = await ScalarTextInTransaction(db, tx, "SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", user));
            if (!TryReadParticipantState(json, user, out var state)) { suppressed = true; break; }
            suppressed |= state?.BlockedThreadIds.Contains(thread) == true || state?.BlockedUserIds.Contains(other) == true;
        }
        if (suppressed)
            await ExecuteInTransactionAsync(db, tx, "UPDATE ConversationMessageOutbox SET Status='Cancelled' WHERE Id=$id", ct, ("$id", id));
        else if (held)
            await ExecuteInTransactionAsync(db, tx, "UPDATE ConversationMessageOutbox SET Status='Pending',Attempts=MAX(0,Attempts-1),AvailableAtUtc=$at WHERE Id=$id", ct,
                ("$id", id), ("$at", Dt(nowUtc)));
        await tx.CommitAsync(ct);
        return !suppressed && !held;
    }

    private static bool TryReadParticipantState(string? json, long userId, out UserState? state)
    {
        state = null;
        if (json is null) return true;
        try
        {
            state = JsonSerializer.Deserialize<UserState>(json, JsonOptions);
            return state is not null && state.UserId == userId && userId > 0 && state.BlockedThreadIds is not null && state.BlockedUserIds is not null;
        }
        catch (JsonException) { return false; }
    }

    public async Task CompleteConversationDeliveryAsync(long id, DateTimeOffset sentAtUtc, CancellationToken ct)
        => await Execute("UPDATE ConversationMessageOutbox SET Status='Sent',SentAtUtc=$at WHERE Id=$id AND Status='Sending'", ct, ("$at", Dt(sentAtUtc)), ("$id", id));

    public async Task RetryConversationDeliveryAsync(long id, DateTimeOffset nowUtc, CancellationToken ct)
        => await Execute("UPDATE ConversationMessageOutbox SET Status=CASE WHEN Attempts>=5 THEN 'Failed' ELSE 'Pending' END,AvailableAtUtc=$next WHERE Id=$id AND Status='Sending'", ct, ("$next", Dt(nowUtc.AddMinutes(5))), ("$id", id));

    public async Task FailConversationDeliveryAsync(long id, CancellationToken ct)
        => await Execute("UPDATE ConversationMessageOutbox SET Status='Failed' WHERE Id=$id AND Status='Sending'", ct, ("$id", id));

    private async Task<SqliteConnection> Connected(CancellationToken ct) { var db=Open(); await db.OpenAsync(ct); return db; }

    private async Task BackfillPhotoFingerprintBandsAsync(SqliteConnection db, CancellationToken ct)
    {
        string after = "";
        while (true)
        {
            var missing = new List<(string BottleId, string Fingerprints)>();
            await using (var read = db.CreateCommand())
            {
                read.CommandText = """
                    SELECT p.BottleId,p.FingerprintsJson FROM PhotoBottleRecords p WHERE p.BottleId>$after
                      AND NOT EXISTS(SELECT 1 FROM PhotoFingerprintBands f WHERE f.BottleId=p.BottleId)
                    ORDER BY p.BottleId LIMIT 200
                    """;
                read.Parameters.AddWithValue("$after", after);
                await using var reader = await read.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) missing.Add((reader.GetString(0), reader.GetString(1)));
            }
            if (missing.Count == 0) return;
            after = missing[^1].BottleId;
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
    private static Bottle WithCreatedAt(Bottle bottle, DateTimeOffset at) => new()
    {
        Id = bottle.Id, BottleNo = bottle.BottleNo, AuthorUserId = bottle.AuthorUserId,
        Content = bottle.Content, CreatedAt = at, ImageFileId = bottle.ImageFileId,
        IsNightSea = bottle.IsNightSea, IsStoryBottle = bottle.IsStoryBottle
    };
    private static string Dt(DateTimeOffset dt) => dt.ToUniversalTime().ToString("O");
    private static DateTimeOffset ParseDt(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
}
