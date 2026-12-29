#!/usr/bin/env bash
set -Eeuo pipefail

if [[ $# -ne 1 || ! -f "$1" ]]; then
    echo "Usage: $0 EXISTING_RESTORED_DATABASE" >&2
    exit 2
fi
command -v sqlite3 >/dev/null || { echo "Missing sqlite3" >&2; exit 2; }
database="$(realpath -e -- "$1")"
integrity="$(sqlite3 -readonly "$database" 'PRAGMA integrity_check;')"
[[ "$integrity" == ok ]] || { echo "Database integrity check failed" >&2; exit 1; }

# Only aggregate counts are printed; never dump message bodies or user IDs.
tables=(
    SchemaMigrations Bottles UserStates Pickups Likes Bans Blocks Feedback AdminAudit
    Threads Messages MessageReports ConversationMessageOutbox BottleModerationHolds
    ReportEventsV2 ReportReviews BottleEvents NotificationOutbox FeedbackNotificationOutbox
    PhotoBottleRecords PhotoFingerprintBands UserRegistrations ProductEvents WebAdminAccounts
    NightSeaAdultConsents NightSeaRewards NightSeaSubscriptions NightSubscriptionReceipts NightAgeChallenges
    StoryBottles StorySegments StorySegmentReports StoryCompletionOutbox StorySubmissionReceipts
    BlindExchanges BlindExchangeInvites BlindExchangeMembers BlindExchangePhotos
    BlindExchangeAudit BlindExchangeOutbox BlindExchangeReports BlindRiskAlerts BlindRiskPairExclusions
    BlindReviewNotices BlindReviewCopies BlindReviewChallenges BlindUploadAttempts BlindPairNotices AdminReportAlertOutbox ConversationRiskAlerts
    BottleActorAliases BottleReportReviewHistory CooldownPickupMessageReceipts DraftMessageReceipts
    EmptyPickupMessageReceipts FeedbackMessageReceipts FeedbackRateLimits PhotoMessageReceipts
    PickupMessageReceipts PublishedDraftReceipts ReplyDraftReceipts ReportEvents Reports UserRateLimits BotUpdateRecovery TelegramDeliveryCooldown
    ReferralRewards ReferralCodes BottleFavorites IdentityUnlockConsents UserRegions BottleRegions DailySeeds
)
for table in "${tables[@]}"; do
    exists="$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='$table';")"
    [[ "$exists" == 1 ]] || { echo "Missing required table: $table" >&2; exit 1; }
    count="$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM \"$table\";")"
    printf '%s: %s\n' "$table" "$count"
done
# Check security-sensitive columns as well as table presence.
columns=(
    "ReferralCodes:Code" "ReferralRewards:InviterId" "BottleFavorites:SavedAtUtc"
    "IdentityUnlockConsents:ConsentedAtUtc" "UserRegions:Region" "BottleRegions:Region"
    "ReplyDraftReceipts:CreatedAtUtc" "PublishedDraftReceipts:CreatedAtUtc"
    "FeedbackNotificationOutbox:Attempts"
    "BlindPairNotices:Attempts" "BlindReviewNotices:Attempts"
    "SchemaMigrations:MigrationId" "Bottles:IsNightSea" "Bottles:IsStoryBottle"
    "Messages:IsDeleted" "MessageReports:Status" "ReportEventsV2:Reason"
    "NightSeaAdultConsents:ConfirmedAtUtc" "NightSeaRewards:CycleDate"
    "StorySegments:Sequence" "StoryBottles:LastSegmentAtUtc"
    "StorySubmissionReceipts:UserId" "StorySubmissionReceipts:DraftId" "StorySubmissionReceipts:BottleId" "StorySubmissionReceipts:CreatedAtUtc"
    "WebAdminAccounts:PasswordHash" "WebAdminAccounts:SecurityStamp" "WebAdminAccounts:Enabled"
    "BlindExchangeInvites:ConsentVersion" "BlindExchangeInvites:RevokedAtUtc" "BlindExchangeInvites:InviteToken"
    "BlindExchangePhotos:Status" "BlindExchanges:UserAReveal" "BlindExchanges:UserBReveal"
    "BlindExchangeOutbox:Status" "NotificationOutbox:SentAtUtc" "BlindReviewCopies:DeleteAfterUtc"
    "BlindReviewChallenges:AdminId" "BlindReviewChallenges:ExpiresAtUtc" "BlindReviewChallenges:PhotoSha256" "BlindReviewChallenges:Checks"
    "BlindUploadAttempts:ReviewerId" "BlindUploadAttempts:StartedAtUtc"
    "ConversationRiskAlerts:ReportId" "ConversationRiskAlerts:CreatedAtUtc" "ConversationRiskAlerts:Attempts" "BlindRiskAlerts:CreatedAtUtc" "BlindRiskAlerts:Attempts"
    "AdminReportAlertOutbox:Source" "BotUpdateRecovery:BotId" "BotUpdateRecovery:UpdateId" "BotUpdateRecovery:AppliedAtUtc"
)
for spec in "${columns[@]}"; do
    table="${spec%%:*}"
    column="${spec#*:}"
    exists="$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM pragma_table_info('$table') WHERE name='$column';")"
    [[ "$exists" == 1 ]] || { echo "Missing required column: $table.$column" >&2; exit 1; }
done
receipt_key="$(sqlite3 -readonly "$database" "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_table_info('StorySubmissionReceipts') WHERE pk>0 ORDER BY pk);")"
[[ "$receipt_key" == 'UserId,DraftId' ]] \
    || { echo "Invalid story submission receipt key" >&2; exit 1; }
for spec in 'Blocks:BlockerUserId,BlockedUserId' 'NightSeaRewards:UserId,CycleDate' \
    'StoryBottles:BottleId' 'StorySegments:BottleId,Sequence' \
    'BlindExchangePhotos:ExchangeId,UserId' 'BotUpdateRecovery:BotId,UpdateId'; do
    table="${spec%%:*}"
    expected="${spec#*:}"
    actual="$(sqlite3 -readonly "$database" "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_table_info('$table') WHERE pk>0 ORDER BY pk);")"
    [[ "$actual" == "$expected" ]] || { echo "Invalid primary key: $table" >&2; exit 1; }
done
story_participant_key="$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM pragma_index_list('StorySegments') i WHERE i.\"unique\"=1 AND i.partial=0 AND (SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_index_info(i.name) ORDER BY seqno))='BottleId,AuthorUserId';")"
[[ "$story_participant_key" == 1 ]] || { echo "Invalid story participant unique key" >&2; exit 1; }
# These indexes enforce idempotency; a same-named non-unique index is unsafe.
for spec in 'IX_MessageReports_Pending:MessageReports:MessageId,ReporterUserId' \
    'IX_StorySegmentReports_Pending:StorySegmentReports:BottleId,Sequence,ReporterUserId' \
    'IX_FeedbackNotification_Active:FeedbackNotificationOutbox:AdminUserId,FeedbackId' \
    'IX_BottleEvents_OneActionPerActor:BottleEvents:BottleId,ActorUserId,EventType'; do
    IFS=: read -r index table expected <<< "$spec"
    valid="$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM pragma_index_list('$table') WHERE name='$index' AND \"unique\"=1 AND partial=1;")"
    [[ "$valid" == 1 ]] || { echo "Invalid unique partial index: $index" >&2; exit 1; }
    actual="$(sqlite3 -readonly "$database" "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_index_info('$index') ORDER BY seqno);")"
    [[ "$actual" == "$expected" ]] || { echo "Invalid unique index columns: $index" >&2; exit 1; }
    definition="$(sqlite3 -readonly "$database" "SELECT sql FROM sqlite_master WHERE type='index' AND name='$index';" | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]')"
    if [[ "$index" == IX_FeedbackNotification_Active ]]; then
        predicate="wherestatusin('pending','sending')"
    elif [[ "$index" == IX_BottleEvents_OneActionPerActor ]]; then
        predicate="whereeventtypein('publish','pickup','like')"
    else
        predicate="wherestatus='pending'"
    fi
    [[ "${definition#*where}" == "${predicate#where}" ]] || { echo "Invalid unique index predicate: $index" >&2; exit 1; }
done
required_migrations=(
    20261222_bottle_activity_and_notification_outbox
    20261223_conversation_message_reports
    20261224_night_sea_pool_and_rewards
    20261225_bottle_report_reasons
    20261226_story_bottles
    20261227_blind_exchange_invite_review_reveal
    20261228_blind_exchange_reports
    20261228_conversation_delivery_outbox
    20261228_serious_report_alert_outbox
    20261229_recover_failed_notification_outbox
    20261230_blind_review_notice_outbox
    20261231_blind_risk_alerts
    20270101_blind_pair_notices
    20270102_story_segment_reports
    20270103_story_author_rate_index
    20270104_blind_own_photo_consent
    20270105_story_report_review_cycles
    20270106_bottle_report_review_history
    20270107_message_report_review_cycles
    20270108_report_alert_generations
    20270110_feedback_notification_outbox
    20270111_blind_invite_revocation
    20270112_draft_message_receipts
    20270113_feedback_message_receipts
    20270114_feedback_receipt_cleanup_indexes
    20270115_pickup_message_receipts
    20270116_empty_pickup_receipts
    20270116_web_admin_accounts
    20270117_blind_risk_alert_reason
    20270117_cooldown_pickup_receipts
    20270118_pickup_ring_index
    20270118_publish_draft_receipts
    20270119_feedback_spacing_index
    20270119_reply_draft_receipts
    20270120_legacy_registration_observation
    20270120_photo_message_receipts
    20270121_conversation_risk_alerts
    20270122_blind_alert_creation
    20270123_story_alert_source
    20270124_legacy_story_alert_source
    20270125_legacy_user_blocks
    20270126_night_subscription_receipts
    20270127_blind_alert_generations
    20270128_night_age_challenges
    20270129_blind_risk_pair_exclusions
    20270130_blind_review_copy_cleanup
    20270131_message_report_thread_hold_index
    20270201_rate_limit_retention
    20270202_story_participant_list
    20270203_blind_review_challenges
    20270204_blind_upload_attempts
    20270205_product_bottle_event_index
    20270206_product_retention_day_index
    20270207_story_submission_receipts
    20270208_blind_review_hash_binding
    20270209_bot_update_recovery
    20270210_draft_receipt_retention
    20270211_blind_invite_tokens
    20270212_blind_risk_attempts
    20270213_risk_alert_attempts
    20270214_first_publish_index
    20270215_feedback_notice_attempts
    20270216_blind_notice_attempts
    20270217_notification_open_index
    20270218_blind_review_checks
    20270219_telegram_delivery_cooldown
    20270220_feedback_notice_per_item
    20270221_referral_rewards
    20270222_favorites
    20270223_identity_unlock
    20270224_regional_pool
    20270225_referral_codes
    20270226_daily_seeds
)
values="$(printf "('%s')," "${required_migrations[@]}")"
missing="$(sqlite3 -readonly "$database" "WITH required(id) AS (VALUES ${values%,}) SELECT id FROM required WHERE NOT EXISTS(SELECT 1 FROM SchemaMigrations WHERE MigrationId=required.id) LIMIT 1;")"
[[ -z "$missing" ]] || { echo "Missing required migration: $missing" >&2; exit 1; }
[[ "$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_MessageReports_Thread_Severe';")" == 1 ]] \
    || { echo "Missing severe message report index" >&2; exit 1; }
[[ "$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_UserRateLimits_Window';")" == 1 ]] \
    || { echo "Missing rate limit retention index" >&2; exit 1; }
[[ "$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_StorySegments_Participant' AND tbl_name='StorySegments';")" == 1 ]] \
    || { echo "Missing story participant index" >&2; exit 1; }
story_index_columns="$(sqlite3 -readonly "$database" "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_index_info('IX_StorySegments_Participant') ORDER BY seqno);")"
[[ "$story_index_columns" == 'AuthorUserId,BottleId' ]] \
    || { echo "Invalid story participant index columns: $story_index_columns" >&2; exit 1; }
pickup_index="$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM pragma_index_list('Bottles') WHERE name='IX_Bottles_PickupRing' AND partial=0;")"
pickup_columns="$(sqlite3 -readonly "$database" "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_index_info('IX_Bottles_PickupRing') ORDER BY seqno);")"
[[ "$pickup_index" == 1 && "$pickup_columns" == 'IsNightSea,IsDeleted,Id' ]] \
    || { echo "Invalid bottle pickup ring index" >&2; exit 1; }
event_index_columns="$(sqlite3 -readonly "$database" "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_index_info('IX_ProductEvents_Bottle_Name_Time') ORDER BY seqno);")"
[[ "$event_index_columns" == 'BottleId,EventName,OccurredAtUtc' ]] \
    || { echo "Invalid product bottle event index columns: $event_index_columns" >&2; exit 1; }
event_name_index="$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM pragma_index_list('ProductEvents') WHERE name='IX_ProductEvents_Name_Time' AND partial=0;")"
event_name_columns="$(sqlite3 -readonly "$database" "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_index_info('IX_ProductEvents_Name_Time') ORDER BY seqno);")"
[[ "$event_name_index" == 1 && "$event_name_columns" == 'EventName,OccurredAtUtc' ]] \
    || { echo "Invalid product event name index" >&2; exit 1; }
photo_hash_index="$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM pragma_index_list('PhotoBottleRecords') WHERE name='IX_PhotoBottleRecords_Sha256_NoCase' AND partial=0;")"
photo_hash_columns="$(sqlite3 -readonly "$database" "SELECT group_concat(name || ':' || coll, ',') FROM (SELECT name,coll FROM pragma_index_xinfo('IX_PhotoBottleRecords_Sha256_NoCase') WHERE key=1 ORDER BY seqno);")"
[[ "$photo_hash_index" == 1 && "$photo_hash_columns" == 'Sha256:NOCASE' ]] \
    || { echo "Invalid photo hash index" >&2; exit 1; }
photo_band_index="$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM pragma_index_list('PhotoFingerprintBands') WHERE name='IX_PhotoFingerprintBands_Value' AND partial=0;")"
photo_band_columns="$(sqlite3 -readonly "$database" "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_index_info('IX_PhotoFingerprintBands_Value') ORDER BY seqno);")"
[[ "$photo_band_index" == 1 && "$photo_band_columns" == 'BandIndex,BandValue,BottleId' ]] \
    || { echo "Invalid photo fingerprint index" >&2; exit 1; }
first_publish_index="$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM pragma_index_list('ProductEvents') WHERE name='IX_ProductEvents_FirstPublish' AND partial=1;")"
first_publish_columns="$(sqlite3 -readonly "$database" "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_index_info('IX_ProductEvents_FirstPublish') ORDER BY seqno);")"
[[ "$first_publish_index" == 1 && "$first_publish_columns" == 'UserId,OccurredAtUtc' ]] \
    || { echo "Invalid first publish index" >&2; exit 1; }
sqlite3 -readonly "$database" "EXPLAIN QUERY PLAN SELECT 1 FROM ProductEvents INDEXED BY IX_ProductEvents_FirstPublish WHERE EventName='publish' AND UserId=1;" > /dev/null 2>&1 \
    || { echo "Invalid first publish index predicate" >&2; exit 1; }
for index in IX_ProductEvents_User_UtcDay IX_ProductEvents_User_Name_Time IX_UserRegistrations_Legacy_UtcDay \
    IX_ReplyDraftReceipts_Created IX_PublishedDraftReceipts_Created IX_StorySubmissionReceipts_Created; do
    [[ "$(sqlite3 -readonly "$database" "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='$index';")" == 1 ]] \
        || { echo "Missing retention index: $index" >&2; exit 1; }
done
story_errors="$(sqlite3 -readonly "$database" "
    SELECT (SELECT COUNT(*) FROM StoryBottles s
      WHERE NOT EXISTS(SELECT 1 FROM Bottles b WHERE b.Id=s.BottleId AND b.IsStoryBottle=1 AND b.AuthorUserId=s.AuthorUserId)
        OR s.SegmentCount NOT BETWEEN 1 AND 5 OR (s.SegmentCount=5 AND s.IsClosed<>1)
        OR s.SegmentCount<>(SELECT COUNT(*) FROM StorySegments p WHERE p.BottleId=s.BottleId)
        OR NOT EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=s.BottleId AND p.Sequence=1 AND p.AuthorUserId=s.AuthorUserId)
        OR EXISTS(SELECT 1 FROM StorySegments p WHERE p.BottleId=s.BottleId AND (p.Sequence<1 OR p.Sequence>s.SegmentCount)))
      + (SELECT COUNT(*) FROM StorySegments p WHERE NOT EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=p.BottleId))
      + (SELECT COUNT(*) FROM Bottles b WHERE b.IsStoryBottle=1 AND NOT EXISTS(SELECT 1 FROM StoryBottles s WHERE s.BottleId=b.Id));")"
[[ "$story_errors" == 0 ]] || { echo "Inconsistent story records: $story_errors" >&2; exit 1; }
conversation_errors="$(sqlite3 -readonly "$database" "
    SELECT (SELECT COUNT(*) FROM ConversationMessageOutbox o
      WHERE NOT EXISTS(SELECT 1 FROM Messages m JOIN Threads t ON t.Id=m.ThreadId
        JOIN Bottles b ON b.Id=t.BottleId WHERE m.Id=o.MessageId))
      + (SELECT COUNT(*) FROM Messages m WHERE NOT EXISTS(SELECT 1 FROM Threads t WHERE t.Id=m.ThreadId))
      + (SELECT COUNT(*) FROM Threads t WHERE NOT EXISTS(SELECT 1 FROM Bottles b WHERE b.Id=t.BottleId));")"
[[ "$conversation_errors" == 0 ]] || { echo "Inconsistent conversation records: $conversation_errors" >&2; exit 1; }
echo "Read-only restored database checks passed. Compare counts to the backup-time baseline."
