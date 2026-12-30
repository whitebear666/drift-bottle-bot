#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

journal_mode="${BACKUP_TEST_JOURNAL_MODE:-WAL}"
[[ "$journal_mode" == WAL || "$journal_mode" == DELETE ]] || { echo "Expected WAL or DELETE journal mode" >&2; exit 2; }

repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
writer_pid=""
cleanup() {
    if [[ -n "$writer_pid" ]]; then kill "$writer_pid" 2>/dev/null || true; wait "$writer_pid" 2>/dev/null || true; fi
    rm -rf -- "$work"
}
trap cleanup EXIT

mkdir -p -- "$work/data"
database="$work/data/source.sqlite"
source_backups="$work/source-backups"
moved_backups="$work/isolated-copy"
restore_path="$work/restored/restored.sqlite"
passphrase_file="$work/backup.pass"
unrelated="$source_backups/keep-this-file.txt"
mkdir -p -- "$source_backups" "$moved_backups"
quoted_tmp="$work/tmp'quoted"
mkdir -p -- "$quoted_tmp"
printf 'test-only-backup-passphrase\n' > "$passphrase_file"
chmod 600 -- "$passphrase_file"
sqlite3 "$database" "CREATE TABLE RestoreProbe(Value TEXT NOT NULL); INSERT INTO RestoreProbe VALUES('round-trip-ok');"
source_mode="$(stat -c %a -- "$work")"
deny_permission_change() {
    touch "$work/chmod-called"
    return 1
}
# Never let a regression in these negative tests chmod a real system directory.
export work
export -f deny_permission_change
mkdir -m 755 -- "$work/pass-dir"
mkdir -m 755 -- "$work/data/nested-backup"
cp -- "$passphrase_file" "$work/pass-dir/pass"
for unsafe_destination in / "$work" "$work/pass-dir" "$work/data/nested-backup"; do
    if (chmod() { deny_permission_change; }; export -f chmod
        DATABASE_PATH="$database" BACKUP_DIR="$unsafe_destination" BACKUP_PASSPHRASE_FILE="$work/pass-dir/pass" BACKUP_REQUIRE_MOUNT=false \
            bash "$repo_root/scripts/backup-sqlite.sh"); then
        echo "Backup accepted an unsafe directory" >&2
        exit 1
    fi
    [[ ! -e "$work/chmod-called" ]] || { echo "Unsafe backup attempted chmod" >&2; exit 1; }
done
[[ "$(stat -c %a -- "$work")" == "$source_mode" ]] || { echo "Unsafe backup changed directory permissions" >&2; exit 1; }
python3 - "$database" "$work/writer-ready" "$journal_mode" <<'PY' &
import sqlite3, sys, time
from pathlib import Path

db = sqlite3.connect(sys.argv[1])
mode = db.execute("PRAGMA journal_mode=" + sys.argv[3]).fetchone()[0]
if mode.upper() != sys.argv[3]:
    raise RuntimeError("Requested journal mode was not applied")
db.execute("PRAGMA wal_autocheckpoint=0")
db.execute("INSERT INTO RestoreProbe VALUES('wal-committed')")
db.commit()
Path(sys.argv[2]).touch()
time.sleep(300)
PY
writer_pid=$!
for _ in {1..100}; do
    [[ -f "$work/writer-ready" ]] && break
    kill -0 "$writer_pid" 2>/dev/null || break
    sleep 0.1
done
[[ -f "$work/writer-ready" ]] || { echo "Database writer failed to start" >&2; exit 1; }
if [[ "$journal_mode" == WAL ]]; then
    [[ -s "$database-wal" ]] || { echo "WAL writer did not leave a WAL file" >&2; exit 1; }
fi
printf 'old backup fixture\n' > "$source_backups/drift-bottle-obsolete.sqlite.gpg"
printf 'old backup checksum fixture\n' > "$source_backups/drift-bottle-obsolete.sqlite.gpg.sha256"
printf 'unrelated file fixture\n' > "$unrelated"
touch -d '40 days ago' "$source_backups/drift-bottle-obsolete.sqlite.gpg" "$source_backups/drift-bottle-obsolete.sqlite.gpg.sha256" "$unrelated"

if DATABASE_PATH="$database" BACKUP_DIR="$source_backups" BACKUP_PASSPHRASE_FILE="$passphrase_file" BACKUP_REQUIRE_MOUNT=true \
    bash "$repo_root/scripts/backup-sqlite.sh"; then
    echo "Backup accepted a directory that is not a mounted filesystem" >&2
    exit 1
fi
[[ -e "$unrelated" ]] || { echo "Mount validation failure unexpectedly changed the backup directory" >&2; exit 1; }

TMPDIR="$quoted_tmp" DATABASE_PATH="$database" BACKUP_DIR="$source_backups" BACKUP_PASSPHRASE_FILE="$passphrase_file" BACKUP_REQUIRE_MOUNT=false BACKUP_RETENTION_DAYS=30 \
    bash "$repo_root/scripts/backup-sqlite.sh"
[[ -e "$source_backups/drift-bottle-obsolete.sqlite.gpg" && -e "$source_backups/drift-bottle-obsolete.sqlite.gpg.sha256" ]] \
    || { echo "Unverified backup was removed" >&2; exit 1; }
[[ -f "$unrelated" ]] || { echo "Retention removed an unrelated file" >&2; exit 1; }
backup="$(find "$source_backups" -maxdepth 1 -type f -regextype posix-extended \
    -regex '.*/drift-bottle-[0-9]{8}T[0-9]{6}Z\.sqlite\.gpg' -print -quit)"
[[ -n "$backup" ]] || { echo "Backup script did not create an encrypted database" >&2; exit 1; }
backup_hash="$(sha256sum -- "$backup")"
stamp="$(basename -- "$backup")"
stamp="${stamp#drift-bottle-}"
stamp="${stamp%.sqlite.gpg}"
export stamp
date() {
    if [[ "$*" == '-u +%Y%m%dT%H%M%SZ' ]]; then printf '%s\n' "$stamp"; else command date "$@"; fi
}
export -f date
if DATABASE_PATH="$database" BACKUP_DIR="$source_backups" BACKUP_PASSPHRASE_FILE="$passphrase_file" BACKUP_REQUIRE_MOUNT=false \
    bash "$repo_root/scripts/backup-sqlite.sh" > "$work/collision.log" 2>&1; then
    echo "Backup accepted an existing destination" >&2
    exit 1
fi
grep -q 'Refusing to overwrite existing backup' "$work/collision.log" \
    || { cat "$work/collision.log" >&2; echo "Backup failed for an unexpected reason" >&2; exit 1; }
unset -f date
[[ "$(sha256sum -- "$backup")" == "$backup_hash" ]] || { echo "Existing backup was overwritten" >&2; exit 1; }
mv -- "$backup" "$backup.sha256" "$moved_backups/"

BACKUP_PASSPHRASE_FILE="$passphrase_file" bash "$repo_root/scripts/restore-sqlite.sh" \
    "$moved_backups/$(basename -- "$backup")" "$restore_path"
actual="$(sqlite3 "$restore_path" 'SELECT Value FROM RestoreProbe ORDER BY rowid;')"
[[ "$actual" == $'round-trip-ok\nwal-committed' ]] || { echo "Restored database content mismatch" >&2; exit 1; }

existing_path="$work/existing.sqlite"
printf 'preserve-existing-target\n' > "$existing_path"
if BACKUP_PASSPHRASE_FILE="$passphrase_file" bash "$repo_root/scripts/restore-sqlite.sh" \
    "$moved_backups/$(basename -- "$backup")" "$existing_path"; then
    echo "Restore overwrote an existing target" >&2
    exit 1
fi
[[ "$(cat "$existing_path")" == 'preserve-existing-target' ]] || { echo "Existing restore target was modified" >&2; exit 1; }

dangling_path="$work/dangling.sqlite"
ln -s "$work/missing.sqlite" "$dangling_path"
if BACKUP_PASSPHRASE_FILE="$passphrase_file" bash "$repo_root/scripts/restore-sqlite.sh" \
    "$moved_backups/$(basename -- "$backup")" "$dangling_path"; then
    echo "Restore followed or replaced a dangling target symlink" >&2
    exit 1
fi
[[ -L "$dangling_path" ]] || { echo "Dangling target symlink was modified" >&2; exit 1; }

wrong_passphrase_file="$work/wrong.pass"
wrong_pass_target="$work/wrong-pass.sqlite"
printf 'wrong-passphrase\n' > "$wrong_passphrase_file"
if BACKUP_PASSPHRASE_FILE="$wrong_passphrase_file" bash "$repo_root/scripts/restore-sqlite.sh" \
    "$moved_backups/$(basename -- "$backup")" "$wrong_pass_target"; then
    echo "Restore accepted an incorrect passphrase" >&2
    exit 1
fi
[[ ! -e "$wrong_pass_target" && ! -L "$wrong_pass_target" ]] || { echo "Failed restore left a target file" >&2; exit 1; }

printf 'not a SQLite database\n' > "$work/not-sqlite"
gpg_home="$work/gpg-test"
mkdir -m 700 -- "$gpg_home"
gpg --homedir "$gpg_home" --batch --yes --pinentry-mode loopback --passphrase-file "$passphrase_file" \
    --symmetric --cipher-algo AES256 --output "$work/not-sqlite.gpg" "$work/not-sqlite"
sha256sum -- "$work/not-sqlite.gpg" > "$work/not-sqlite.gpg.sha256"
if BACKUP_PASSPHRASE_FILE="$passphrase_file" bash "$repo_root/scripts/restore-sqlite.sh" \
    "$work/not-sqlite.gpg" "$work/not-sqlite-restored.sqlite"; then
    echo "Restore accepted a non-SQLite payload" >&2
    exit 1
fi
[[ ! -e "$work/not-sqlite-restored.sqlite" ]] || { echo "Invalid payload left a target file" >&2; exit 1; }

tampered_dir="$work/tampered"
mkdir -p -- "$tampered_dir"
tampered_backup="$tampered_dir/$(basename -- "$backup")"
cp -- "$moved_backups/$(basename -- "$backup")" "$tampered_backup"
cp -- "$moved_backups/$(basename -- "$backup").sha256" "$tampered_backup.sha256"
printf 'tampered' >> "$tampered_backup"
tampered_target="$work/tampered.sqlite"
if BACKUP_PASSPHRASE_FILE="$passphrase_file" bash "$repo_root/scripts/restore-sqlite.sh" \
    "$tampered_backup" "$tampered_target"; then
    echo "Restore accepted a backup with a checksum mismatch" >&2
    exit 1
fi
[[ ! -e "$tampered_target" && ! -L "$tampered_target" ]] || { echo "Checksum failure left a target file" >&2; exit 1; }
sha256sum -- "$unrelated" > "$tampered_backup.sha256"
if BACKUP_PASSPHRASE_FILE="$passphrase_file" bash "$repo_root/scripts/restore-sqlite.sh" \
    "$tampered_backup" "$tampered_target"; then
    echo "Restore accepted a checksum for a different file" >&2
    exit 1
fi
[[ ! -e "$tampered_target" && ! -L "$tampered_target" ]] || { echo "Invalid checksum left a target file" >&2; exit 1; }
echo "Encrypted backup and moved-path restore test passed."

# Verify the business-schema checker rejects incomplete restores and never prints row content.
if bash "$repo_root/scripts/verify-restored-db.sh" "$restore_path" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted an incomplete schema" >&2
    exit 1
fi
probe="$work/data/schema-probe.sqlite"
for table in SchemaMigrations Bottles UserStates Pickups Likes Bans Blocks Feedback AdminAudit \
    Threads Messages MessageReports ConversationMessageOutbox BottleModerationHolds \
    ReportEventsV2 ReportReviews BottleEvents NotificationOutbox FeedbackNotificationOutbox \
    PhotoBottleRecords PhotoFingerprintBands UserRegistrations ProductEvents WebAdminAccounts \
    NightSeaAdultConsents NightSeaRewards NightSeaSubscriptions NightSubscriptionReceipts NightAgeChallenges \
    StoryBottles StorySegments StorySegmentReports StoryCompletionOutbox StorySubmissionReceipts \
    BlindExchanges BlindExchangeInvites BlindExchangeMembers BlindExchangePhotos \
    BlindExchangeAudit BlindExchangeOutbox BlindExchangeReports BlindRiskAlerts BlindRiskPairExclusions \
    BlindReviewNotices BlindReviewCopies BlindReviewChallenges BlindUploadAttempts BlindPairNotices AdminReportAlertOutbox ConversationRiskAlerts \
    BottleActorAliases BottleReportReviewHistory CooldownPickupMessageReceipts DraftMessageReceipts \
    EmptyPickupMessageReceipts FeedbackMessageReceipts FeedbackRateLimits PhotoMessageReceipts \
    PickupMessageReceipts PublishedDraftReceipts ReplyDraftReceipts ReportEvents Reports UserRateLimits BotUpdateRecovery TelegramDeliveryCooldown \
    ReferralRewards ReferralCodes BottleFavorites IdentityUnlockConsents UserRegions BottleRegions DailySeeds; do
    sqlite3 "$probe" "CREATE TABLE $table(Value TEXT); INSERT INTO $table VALUES('private-test-content');"
done
for spec in Bottles:IsNightSea Bottles:IsStoryBottle Messages:IsDeleted MessageReports:Status \
    ReportEventsV2:Reason NightSeaAdultConsents:ConfirmedAtUtc NightSeaRewards:CycleDate \
    StorySegments:Sequence StoryBottles:LastSegmentAtUtc WebAdminAccounts:PasswordHash \
    WebAdminAccounts:SecurityStamp WebAdminAccounts:Enabled BlindExchangeInvites:ConsentVersion \
    BlindExchangeInvites:RevokedAtUtc BlindExchangePhotos:Status BlindExchanges:UserAReveal \
    BlindExchanges:UserBReveal BlindExchangeOutbox:Status NotificationOutbox:SentAtUtc \
    ConversationRiskAlerts:ReportId ConversationRiskAlerts:CreatedAtUtc ConversationRiskAlerts:Attempts BlindRiskAlerts:CreatedAtUtc BlindRiskAlerts:Attempts \
    AdminReportAlertOutbox:Source FeedbackNotificationOutbox:Attempts BlindPairNotices:Attempts BlindReviewNotices:Attempts BlindReviewCopies:DeleteAfterUtc BlindReviewChallenges:AdminId BlindReviewChallenges:ExpiresAtUtc \
    BlindReviewChallenges:Checks BlindUploadAttempts:ReviewerId BlindUploadAttempts:StartedAtUtc BotUpdateRecovery:BotId BotUpdateRecovery:UpdateId BotUpdateRecovery:AppliedAtUtc; do
    sqlite3 "$probe" "ALTER TABLE ${spec%%:*} ADD COLUMN ${spec#*:} TEXT;"
done
sqlite3 "$probe" 'ALTER TABLE SchemaMigrations ADD COLUMN MigrationId TEXT;'
sqlite3 "$probe" 'ALTER TABLE ReferralCodes ADD COLUMN Code TEXT; ALTER TABLE ReferralRewards ADD COLUMN InviterId INTEGER; ALTER TABLE BottleFavorites ADD COLUMN SavedAtUtc TEXT; ALTER TABLE IdentityUnlockConsents ADD COLUMN ConsentedAtUtc TEXT; ALTER TABLE UserRegions ADD COLUMN Region TEXT; ALTER TABLE BottleRegions ADD COLUMN Region TEXT;'
sqlite3 "$probe" 'ALTER TABLE PhotoBottleRecords ADD COLUMN Sha256 TEXT; ALTER TABLE PhotoFingerprintBands ADD COLUMN BandIndex INTEGER; ALTER TABLE PhotoFingerprintBands ADD COLUMN BandValue INTEGER; ALTER TABLE PhotoFingerprintBands ADD COLUMN BottleId TEXT; CREATE INDEX IX_PhotoBottleRecords_Sha256_NoCase ON PhotoBottleRecords(Sha256 COLLATE NOCASE); CREATE INDEX IX_PhotoFingerprintBands_Value ON PhotoFingerprintBands(BandIndex,BandValue,BottleId);'
sqlite3 "$probe" 'ALTER TABLE StorySubmissionReceipts ADD COLUMN UserId INTEGER; ALTER TABLE StorySubmissionReceipts ADD COLUMN DraftId TEXT; ALTER TABLE StorySubmissionReceipts ADD COLUMN BottleId TEXT; ALTER TABLE StorySubmissionReceipts ADD COLUMN CreatedAtUtc TEXT;'
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270211_blind_invite_tokens');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270212_blind_risk_attempts');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270213_risk_alert_attempts');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270214_first_publish_index');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270215_feedback_notice_attempts');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270216_blind_notice_attempts');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270217_notification_open_index');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270218_blind_review_checks');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270219_telegram_delivery_cooldown');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270220_feedback_notice_per_item');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270221_referral_rewards');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270222_favorites');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270223_identity_unlock');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270224_regional_pool');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270225_referral_codes');"
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270226_daily_seeds');"
sqlite3 "$probe" 'ALTER TABLE BlindExchangeInvites ADD COLUMN InviteToken TEXT;'
sqlite3 "$probe" 'ALTER TABLE ReplyDraftReceipts ADD COLUMN CreatedAtUtc TEXT; ALTER TABLE PublishedDraftReceipts ADD COLUMN CreatedAtUtc TEXT;'
sqlite3 "$probe" 'CREATE INDEX IX_ReplyDraftReceipts_Created ON ReplyDraftReceipts(CreatedAtUtc); CREATE INDEX IX_PublishedDraftReceipts_Created ON PublishedDraftReceipts(CreatedAtUtc);'
sqlite3 "$probe" 'ALTER TABLE BlindReviewChallenges ADD COLUMN PhotoSha256 TEXT;'
sqlite3 "$probe" 'ALTER TABLE UserRegistrations ADD COLUMN IsLegacy INTEGER; ALTER TABLE UserRegistrations ADD COLUMN RegisteredAtUtc TEXT;'
sqlite3 "$probe" 'ALTER TABLE ProductEvents ADD COLUMN BottleId TEXT; ALTER TABLE ProductEvents ADD COLUMN EventName TEXT; ALTER TABLE ProductEvents ADD COLUMN OccurredAtUtc TEXT; CREATE INDEX IX_ProductEvents_Bottle_Name_Time ON ProductEvents(BottleId,EventName,OccurredAtUtc);'
sqlite3 "$probe" 'ALTER TABLE ProductEvents ADD COLUMN UserId INTEGER; CREATE INDEX IX_ProductEvents_User_UtcDay ON ProductEvents(UserId,substr(OccurredAtUtc,1,10),EventName); CREATE INDEX IX_UserRegistrations_Legacy_UtcDay ON UserRegistrations(IsLegacy,substr(RegisteredAtUtc,1,10));'
sqlite3 "$probe" "CREATE INDEX IX_ProductEvents_User_Name_Time ON ProductEvents(UserId,EventName,OccurredAtUtc);"
sqlite3 "$probe" "CREATE INDEX IX_ProductEvents_Name_Time ON ProductEvents(EventName,OccurredAtUtc);"
sqlite3 "$probe" "CREATE INDEX IX_ProductEvents_FirstPublish ON ProductEvents(UserId,OccurredAtUtc) WHERE EventName='publish';"
sqlite3 "$probe" 'CREATE INDEX IX_MessageReports_Thread_Severe ON MessageReports(Value);'
sqlite3 "$probe" 'CREATE INDEX IX_UserRateLimits_Window ON UserRateLimits(Value);'
sqlite3 "$probe" 'DROP TABLE StorySegments; CREATE TABLE StorySegments(BottleId TEXT NOT NULL,Sequence INTEGER NOT NULL,AuthorUserId INTEGER NOT NULL,PRIMARY KEY(BottleId,Sequence),UNIQUE(BottleId,AuthorUserId)); CREATE INDEX IX_StorySegments_Participant ON StorySegments(AuthorUserId,BottleId);'
sqlite3 "$probe" "ALTER TABLE MessageReports ADD COLUMN MessageId TEXT; ALTER TABLE MessageReports ADD COLUMN ReporterUserId INTEGER; CREATE UNIQUE INDEX IX_MessageReports_Pending ON MessageReports(MessageId,ReporterUserId) WHERE Status='Pending';"
sqlite3 "$probe" "ALTER TABLE StorySegmentReports ADD COLUMN BottleId TEXT; ALTER TABLE StorySegmentReports ADD COLUMN Sequence INTEGER; ALTER TABLE StorySegmentReports ADD COLUMN ReporterUserId INTEGER; ALTER TABLE StorySegmentReports ADD COLUMN Status TEXT; CREATE UNIQUE INDEX IX_StorySegmentReports_Pending ON StorySegmentReports(BottleId,Sequence,ReporterUserId) WHERE Status='Pending';"
sqlite3 "$probe" "ALTER TABLE BottleEvents ADD COLUMN BottleId TEXT; ALTER TABLE BottleEvents ADD COLUMN ActorUserId INTEGER; ALTER TABLE BottleEvents ADD COLUMN EventType TEXT; CREATE UNIQUE INDEX IX_BottleEvents_OneActionPerActor ON BottleEvents(BottleId,ActorUserId,EventType) WHERE EventType IN ('publish','pickup','like');"
sqlite3 "$probe" "ALTER TABLE FeedbackNotificationOutbox ADD COLUMN AdminUserId INTEGER; ALTER TABLE FeedbackNotificationOutbox ADD COLUMN FeedbackId INTEGER; ALTER TABLE FeedbackNotificationOutbox ADD COLUMN Status TEXT; CREATE UNIQUE INDEX IX_FeedbackNotification_Active ON FeedbackNotificationOutbox(AdminUserId,FeedbackId) WHERE Status IN ('Pending','Sending');"
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted non-unique story receipts" >&2; exit 1
fi
grep -q 'Invalid story submission receipt key' "$work/verify.log" \
    || { echo "Receipt key was not checked" >&2; exit 1; }
sqlite3 "$probe" 'DROP TABLE StorySubmissionReceipts; CREATE TABLE StorySubmissionReceipts(UserId INTEGER NOT NULL,DraftId TEXT NOT NULL,BottleId TEXT NOT NULL,CreatedAtUtc TEXT NOT NULL,PRIMARY KEY(UserId,DraftId));'
sqlite3 "$probe" 'CREATE INDEX IX_StorySubmissionReceipts_Created ON StorySubmissionReceipts(CreatedAtUtc); ALTER TABLE Bottles ADD COLUMN IsDeleted INTEGER; ALTER TABLE Bottles ADD COLUMN Id TEXT; CREATE INDEX IX_Bottles_PickupRing ON Bottles(IsNightSea,IsDeleted,Id);'
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270125_legacy_user_blocks'),('20270128_night_age_challenges'),('20270207_story_submission_receipts'),('20270209_bot_update_recovery'),('20270210_draft_receipt_retention');"
while IFS= read -r line; do
    if [[ "$line" =~ \(\"(20[0-9]{6}_[a-z0-9_]+)\" ]]; then
        sqlite3 "$probe" "INSERT OR IGNORE INTO SchemaMigrations(MigrationId) VALUES('${BASH_REMATCH[1]}');"
    fi
done < "$repo_root/src/Infrastructure/Sqlite/SqliteStore.cs"
sqlite3 "$probe" 'DROP TABLE Blocks; CREATE TABLE Blocks(BlockerUserId INTEGER,BlockedUserId INTEGER,PRIMARY KEY(BlockerUserId,BlockedUserId)); DROP TABLE NightSeaRewards; CREATE TABLE NightSeaRewards(UserId INTEGER,CycleDate TEXT,PRIMARY KEY(UserId,CycleDate)); DROP TABLE BlindExchangePhotos; CREATE TABLE BlindExchangePhotos(ExchangeId TEXT,UserId INTEGER,Status TEXT,PRIMARY KEY(ExchangeId,UserId)); DROP TABLE BotUpdateRecovery; CREATE TABLE BotUpdateRecovery(BotId INTEGER,UpdateId INTEGER,AppliedAtUtc TEXT,PRIMARY KEY(BotId,UpdateId));'
sqlite3 "$probe" 'DROP TABLE Blocks; CREATE TABLE Blocks(BlockerUserId INTEGER,BlockedUserId INTEGER,PRIMARY KEY(BlockedUserId,BlockerUserId));'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted reversed block key" >&2; exit 1
fi
grep -q 'Invalid primary key: Blocks' "$work/verify.log" || { echo "Block key was not checked" >&2; exit 1; }
sqlite3 "$probe" 'DROP TABLE Blocks; CREATE TABLE Blocks(BlockerUserId INTEGER,BlockedUserId INTEGER,PRIMARY KEY(BlockerUserId,BlockedUserId));'
sqlite3 "$probe" 'DROP TABLE NightSeaRewards; CREATE TABLE NightSeaRewards(UserId INTEGER,CycleDate TEXT);'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted non-unique night rewards" >&2; exit 1
fi
grep -q 'Invalid primary key: NightSeaRewards' "$work/verify.log" || { echo "Night reward key was not checked" >&2; exit 1; }
sqlite3 "$probe" 'DROP TABLE NightSeaRewards; CREATE TABLE NightSeaRewards(UserId INTEGER,CycleDate TEXT,PRIMARY KEY(UserId,CycleDate));'
sqlite3 "$probe" 'ALTER TABLE Bottles ADD COLUMN AuthorUserId INTEGER;
    DROP TABLE StoryBottles; CREATE TABLE StoryBottles(BottleId TEXT PRIMARY KEY,AuthorUserId INTEGER,SegmentCount INTEGER,IsClosed INTEGER,LastSegmentAtUtc TEXT);'
sqlite3 "$probe" 'ALTER TABLE ConversationMessageOutbox ADD COLUMN MessageId TEXT;
    ALTER TABLE Messages ADD COLUMN Id TEXT; ALTER TABLE Messages ADD COLUMN ThreadId TEXT;
    ALTER TABLE Threads ADD COLUMN Id TEXT; ALTER TABLE Threads ADD COLUMN BottleId TEXT;
    DELETE FROM ConversationMessageOutbox; DELETE FROM Messages; DELETE FROM Threads;'
bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log"
sqlite3 "$probe" "INSERT INTO ConversationMessageOutbox(MessageId) VALUES('missing-message');"
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted an orphan conversation delivery' >&2; exit 1
fi
grep -q 'Inconsistent conversation records' "$work/verify.log" || { echo 'Conversation consistency was not checked' >&2; exit 1; }
sqlite3 "$probe" "DELETE FROM ConversationMessageOutbox WHERE MessageId='missing-message';"
sqlite3 "$probe" "INSERT INTO Bottles(Id,AuthorUserId,IsStoryBottle) VALUES('story-test',1,1);
    INSERT INTO StoryBottles(BottleId,AuthorUserId,SegmentCount,IsClosed) VALUES('story-test',1,2,0);
    INSERT INTO StorySegments(BottleId,AuthorUserId,Sequence) VALUES('story-test',1,1);"
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted a missing story segment' >&2; exit 1
fi
grep -q 'Inconsistent story records' "$work/verify.log" || { echo 'Story consistency was not checked' >&2; exit 1; }
sqlite3 "$probe" "INSERT INTO StorySegments(BottleId,AuthorUserId,Sequence) VALUES('story-test',2,2);"
bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log"
sqlite3 "$probe" "UPDATE StorySegments SET Sequence=3 WHERE BottleId='story-test' AND Sequence=2;"
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted a story sequence gap' >&2; exit 1
fi
grep -q 'Inconsistent story records' "$work/verify.log"
sqlite3 "$probe" "DELETE FROM StorySegments WHERE BottleId='story-test'; DELETE FROM StoryBottles WHERE BottleId='story-test'; DELETE FROM Bottles WHERE Id='story-test';"
sqlite3 "$probe" 'DROP TABLE StorySegments; CREATE TABLE StorySegments(BottleId TEXT NOT NULL,Sequence INTEGER NOT NULL,AuthorUserId INTEGER NOT NULL,PRIMARY KEY(BottleId,Sequence)); CREATE INDEX IX_StorySegments_Participant ON StorySegments(AuthorUserId,BottleId);'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted missing story participant uniqueness' >&2; exit 1
fi
grep -q 'Invalid story participant unique key' "$work/verify.log" || { echo 'Story participant uniqueness was not checked' >&2; exit 1; }
sqlite3 "$probe" 'CREATE UNIQUE INDEX StoryParticipantUnique ON StorySegments(BottleId,AuthorUserId);'
sqlite3 "$probe" 'DROP INDEX IX_Bottles_PickupRing;'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted missing pickup ring index' >&2; exit 1
fi
grep -q 'Invalid bottle pickup ring index' "$work/verify.log" || { echo 'Pickup index was not checked' >&2; exit 1; }
sqlite3 "$probe" 'CREATE INDEX IX_Bottles_PickupRing ON Bottles(IsDeleted,IsNightSea,Id);'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted incorrect pickup ring columns' >&2; exit 1
fi
grep -q 'Invalid bottle pickup ring index' "$work/verify.log" || { echo 'Pickup index order was not checked' >&2; exit 1; }
sqlite3 "$probe" 'DROP INDEX IX_Bottles_PickupRing; CREATE INDEX IX_Bottles_PickupRing ON Bottles(IsNightSea,IsDeleted,Id);'
sqlite3 "$probe" 'DROP INDEX IX_ProductEvents_Name_Time; CREATE INDEX IX_ProductEvents_Name_Time ON ProductEvents(OccurredAtUtc,EventName);'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted incorrect event name index' >&2; exit 1
fi
grep -q 'Invalid product event name index' "$work/verify.log" || { echo 'Event name index was not checked' >&2; exit 1; }
sqlite3 "$probe" 'DROP INDEX IX_ProductEvents_Name_Time; CREATE INDEX IX_ProductEvents_Name_Time ON ProductEvents(EventName,OccurredAtUtc);'
sqlite3 "$probe" "DROP INDEX IX_ProductEvents_FirstPublish; CREATE INDEX IX_ProductEvents_FirstPublish ON ProductEvents(UserId,OccurredAtUtc) WHERE EventName='pickup';"
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted incorrect first publish predicate' >&2; exit 1
fi
grep -q 'Invalid first publish index predicate' "$work/verify.log" || { echo 'First publish predicate was not checked' >&2; exit 1; }
sqlite3 "$probe" "DROP INDEX IX_ProductEvents_FirstPublish; CREATE INDEX IX_ProductEvents_FirstPublish ON ProductEvents(UserId,OccurredAtUtc) WHERE EventName='publish';"
sqlite3 "$probe" "DROP INDEX IX_ProductEvents_FirstPublish; CREATE INDEX IX_ProductEvents_FirstPublish ON ProductEvents(OccurredAtUtc,UserId) WHERE EventName='publish';"
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted incorrect first publish columns' >&2; exit 1
fi
grep -q 'Invalid first publish index' "$work/verify.log" || { echo 'First publish columns were not checked' >&2; exit 1; }
sqlite3 "$probe" "DROP INDEX IX_ProductEvents_FirstPublish; CREATE INDEX IX_ProductEvents_FirstPublish ON ProductEvents(UserId,OccurredAtUtc) WHERE EventName='publish';"
sqlite3 "$probe" 'DROP INDEX IX_PhotoBottleRecords_Sha256_NoCase; CREATE INDEX IX_PhotoBottleRecords_Sha256_NoCase ON PhotoBottleRecords(Sha256);'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted incorrect photo hash collation' >&2; exit 1
fi
grep -q 'Invalid photo hash index' "$work/verify.log" || { echo 'Photo hash collation was not checked' >&2; exit 1; }
sqlite3 "$probe" 'DROP INDEX IX_PhotoBottleRecords_Sha256_NoCase; CREATE INDEX IX_PhotoBottleRecords_Sha256_NoCase ON PhotoBottleRecords(Sha256 COLLATE NOCASE); DROP INDEX IX_PhotoFingerprintBands_Value; CREATE INDEX IX_PhotoFingerprintBands_Value ON PhotoFingerprintBands(BandValue,BandIndex,BottleId);'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo 'Business verification accepted incorrect photo band index' >&2; exit 1
fi
grep -q 'Invalid photo fingerprint index' "$work/verify.log" || { echo 'Photo band index was not checked' >&2; exit 1; }
sqlite3 "$probe" 'DROP INDEX IX_PhotoFingerprintBands_Value; CREATE INDEX IX_PhotoFingerprintBands_Value ON PhotoFingerprintBands(BandIndex,BandValue,BottleId);'
sqlite3 "$probe" "DELETE FROM SchemaMigrations WHERE MigrationId='20270106_bottle_report_review_history';"
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted missing historical migration" >&2; exit 1
fi
grep -q 'Missing required migration: 20270106_bottle_report_review_history' "$work/verify.log" \
    || { echo "Historical migration was not checked" >&2; exit 1; }
sqlite3 "$probe" "INSERT INTO SchemaMigrations(MigrationId) VALUES('20270106_bottle_report_review_history');"
if grep -q 'private-test-content' "$work/verify.log"; then
    echo "Business verification exposed row content" >&2
    exit 1
fi
sqlite3 "$probe" 'ALTER TABLE BlindReviewChallenges DROP COLUMN PhotoSha256;'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted missing blind review hash" >&2; exit 1
fi
grep -q 'Missing required column: BlindReviewChallenges.PhotoSha256' "$work/verify.log" \
    || { echo "Blind review hash was not checked" >&2; exit 1; }
sqlite3 "$probe" 'ALTER TABLE BlindReviewChallenges ADD COLUMN PhotoSha256 TEXT;'
sqlite3 "$probe" 'ALTER TABLE BlindExchangePhotos DROP COLUMN Status;'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted missing blind photo status" >&2
    exit 1
fi
grep -q 'Missing required column: BlindExchangePhotos.Status' "$work/verify.log" \
    || { echo "Missing column was not identified" >&2; exit 1; }
sqlite3 "$probe" 'ALTER TABLE BlindExchangePhotos ADD COLUMN Status TEXT; DROP TABLE NightSeaAdultConsents;'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted missing night sea consent data" >&2
    exit 1
fi
grep -q 'Missing required table: NightSeaAdultConsents' "$work/verify.log" \
    || { echo "Missing table was not identified" >&2; exit 1; }
sqlite3 "$probe" 'CREATE TABLE NightSeaAdultConsents(Value TEXT, ConfirmedAtUtc TEXT);'
sqlite3 "$probe" 'DROP INDEX IX_StorySegments_Participant;'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted missing story participant index" >&2
    exit 1
fi
grep -q 'Missing story participant index' "$work/verify.log" \
    || { echo "Missing story index was not identified" >&2; exit 1; }
sqlite3 "$probe" 'CREATE INDEX IX_StorySegments_Participant ON StorySegments(BottleId,AuthorUserId);'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted incorrect story index columns" >&2
    exit 1
fi
grep -q 'Invalid story participant index columns' "$work/verify.log" \
    || { echo "Incorrect story index columns were not identified" >&2; exit 1; }
sqlite3 "$probe" 'DROP INDEX IX_StorySegments_Participant; CREATE INDEX IX_StorySegments_Participant ON StorySegments(AuthorUserId,BottleId);'
sqlite3 "$probe" 'DROP INDEX IX_ProductEvents_Bottle_Name_Time; CREATE INDEX IX_ProductEvents_Bottle_Name_Time ON ProductEvents(EventName,BottleId,OccurredAtUtc);'
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted incorrect product event index columns" >&2
    exit 1
fi
grep -q 'Invalid product bottle event index columns' "$work/verify.log" \
    || { echo "Incorrect product event index columns were not identified" >&2; exit 1; }
sqlite3 "$probe" 'DROP INDEX IX_ProductEvents_Bottle_Name_Time; CREATE INDEX IX_ProductEvents_Bottle_Name_Time ON ProductEvents(BottleId,EventName,OccurredAtUtc);'
sqlite3 "$probe" "DROP INDEX IX_MessageReports_Pending; CREATE INDEX IX_MessageReports_Pending ON MessageReports(MessageId,ReporterUserId) WHERE Status='Pending';"
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted a non-unique report index" >&2; exit 1
fi
grep -q 'Invalid unique partial index' "$work/verify.log"
sqlite3 "$probe" "DROP INDEX IX_MessageReports_Pending; CREATE UNIQUE INDEX IX_MessageReports_Pending ON MessageReports(MessageId,ReporterUserId) WHERE Status='Resolved';"
if bash "$repo_root/scripts/verify-restored-db.sh" "$probe" > "$work/verify.log" 2>&1; then
    echo "Business verification accepted an incorrect report index predicate" >&2; exit 1
fi
grep -q 'Invalid unique index predicate' "$work/verify.log"
sqlite3 "$probe" "DROP INDEX IX_MessageReports_Pending; CREATE UNIQUE INDEX IX_MessageReports_Pending ON MessageReports(MessageId,ReporterUserId) WHERE Status='Pending';"

keyring="$work/keyring"
mkdir -m 700 -- "$keyring"
printf '<key>test fixture</key>\n' > "$keyring/key-1234.xml"
for unsafe_destination in / "$work" "$keyring"; do
    if (chmod() { deny_permission_change; }; export -f chmod
        KEYRING_PATH="$keyring" BACKUP_DIR="$unsafe_destination" BACKUP_PASSPHRASE_FILE="$passphrase_file" BACKUP_REQUIRE_MOUNT=false \
            bash "$repo_root/scripts/backup-keyring.sh"); then
        echo "Key ring backup accepted an unsafe destination" >&2
        exit 1
    fi
    [[ ! -e "$work/chmod-called" ]] || { echo "Unsafe key ring backup attempted chmod" >&2; exit 1; }
done
pair_stamp=20260101T000000Z
KEYRING_PATH="$keyring" BACKUP_DIR="$source_backups" BACKUP_PASSPHRASE_FILE="$passphrase_file" BACKUP_REQUIRE_MOUNT=false BACKUP_RUN_STAMP="$pair_stamp" \
    bash "$repo_root/scripts/backup-keyring.sh"
key_backup="$(find "$source_backups" -maxdepth 1 -type f -name 'drift-keyring-*.tar.gpg' -print -quit)"
[[ -n "$key_backup" ]] || { echo "Missing key ring backup" >&2; exit 1; }
mv -- "$key_backup" "$key_backup.sha256" "$moved_backups/"
key_backup="$moved_backups/$(basename -- "$key_backup")"
BACKUP_PASSPHRASE_FILE="$passphrase_file" bash "$repo_root/scripts/restore-keyring.sh" "$key_backup" "$work/restored-keyring"
cmp -- "$keyring/key-1234.xml" "$work/restored-keyring/key-1234.xml"
DATABASE_PATH="$probe" BACKUP_DIR="$source_backups" BACKUP_PASSPHRASE_FILE="$passphrase_file" BACKUP_REQUIRE_MOUNT=false BACKUP_RUN_STAMP="$pair_stamp" \
    bash "$repo_root/scripts/backup-sqlite.sh"
schema_backup="$source_backups/drift-bottle-$pair_stamp.sqlite.gpg"
if BACKUP_PASSPHRASE_FILE="$passphrase_file" bash "$repo_root/scripts/rehearse-restore.sh" "$schema_backup" "$moved_backups/drift-keyring-20000101T000000Z.tar.gpg"; then
    echo "Combined restore accepted mismatched batches" >&2; exit 1
fi
# This fixture contains fake XML and no protected database probe. It must not be marked verified.
if ADMIN_API_DLL="$repo_root/src/Api/bin/Release/net10.0/Api.dll" BACKUP_PASSPHRASE_FILE="$passphrase_file" \
    bash "$repo_root/scripts/rehearse-restore.sh" "$schema_backup" "$key_backup"; then
    echo "Combined restore accepted an unverifiable key ring" >&2; exit 1
fi
if BACKUP_PASSPHRASE_FILE="$wrong_passphrase_file" bash "$repo_root/scripts/rehearse-restore.sh" "$schema_backup" "$key_backup"; then
    echo "Combined restore accepted a wrong passphrase" >&2
    exit 1
fi
if BACKUP_PASSPHRASE_FILE="$passphrase_file" bash "$repo_root/scripts/restore-keyring.sh" "$key_backup" "$work/restored-keyring"; then
    echo "Key ring restore overwrote an existing directory" >&2
    exit 1
fi
ln -s -- "$work/not-sqlite" "$keyring/key-evil.xml"
if [[ -L "$keyring/key-evil.xml" ]]; then
    if KEYRING_PATH="$keyring" BACKUP_DIR="$source_backups" BACKUP_PASSPHRASE_FILE="$passphrase_file" BACKUP_REQUIRE_MOUNT=false \
        bash "$repo_root/scripts/backup-keyring.sh"; then
        echo "Key ring backup followed a symlink" >&2
        exit 1
    fi
fi
echo "Encrypted key ring restore test passed."
