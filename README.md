# Drift Bottle Bot

A Telegram drifting-bottle bot built with .NET 10 LTS.

## 开发流程

所有改动从独立分支提交 Pull Request 到 `main`，不要直接推送 `main`。
提交前运行本地发布验证；只有 PR 的 build-and-test 和 CodeQL 均通过后才合并。
涉及数据库迁移、审核或成人内容规则的改动，请在 PR 模板中明确说明。

Use `/help` for gameplay and content rules. Anonymous messages support reporting
and blocking. A report is counted once per user and bottle; retaining a reviewed
bottle does not allow the same reporter to hide it again. Ban times shown to users
use Beijing time; stored timestamps remain UTC.

For stage-by-stage verification and outstanding production gates, see the
[route acceptance matrix](docs/route-acceptance-matrix.md).

Blind exchange is disabled by default. During invited testing, waiting users can
withdraw consent via `/start`; administrators may reinvite a withdrawn user
without consuming another slot. Paired users must withdraw through the exchange.
Disabling the feature revokes active invitations and waiting consent. Re-enabling
requires administrators to reinvite users and obtain fresh consent.
See the production SOP for review, alert handling and deployment gates.

## Local setup

Run the local release gate from the repository root with PowerShell 7:

```powershell
dotnet restore DriftBottle.sln
pwsh -NoProfile -File scripts/verify-release-local.ps1
```

Add `-AuditDependencies` to the verification command for a fresh online NuGet
audit. The gate runs Release build/tests, isolated API/Bot/portal smoke tests
and `git diff --check`. It does not verify production services or real Telegram
delivery; complete the [release handoff](docs/release-handoff.md) separately.

The Linux health-check unit caches encrypted backup checksums in its private
state directory to avoid rereading unchanged backups every minute. File identity
and timestamps invalidate the cache; recovery drills still decrypt and verify
the actual backup. See the production SOP for operational checks.
For an isolated Ubuntu SQLite CLI test without installing a package, see
`scripts/test-native-sqlite-package.sh` and the production SOP.

1. Install the .NET 10 SDK.
2. Configure the bot token and at least one Telegram administrator ID with .NET User Secrets:

```powershell
cd src/Bot
dotnet user-secrets set "Telegram:BotToken" "<your-bot-token>"
dotnet user-secrets set "Moderation:AdminUserIds:0" "<your-telegram-user-id>"
dotnet run
```

For a server, provide the same values as environment variables instead:

```text
Telegram__BotToken=<your-bot-token>
Moderation__AdminUserIds__0=<your-telegram-user-id>
```

Never commit bot tokens, local databases, or logs. The checked-in `appsettings.json` intentionally contains no administrator IDs.

## SQLite data

The bot creates its SQLite database on startup. The default path is `src/Bot/data/drift-bottle.db`, configured with `Database:Path` in `src/Bot/appsettings.json`. Relative paths are resolved from the Bot content directory. The `data/` directory is ignored by Git; back it up while the bot is stopped, and keep the database private because it contains user messages and moderation records.

SQLite stores bottles, photo file IDs and fingerprints, pickup records, likes, user state, reports, blocks, bans, anonymous conversation threads, and messages. Tables are initialized automatically; schema additions use startup migrations.

## Admin tools

The web admin can requeue failed story-completion and feedback notices after
password reauthentication. Check bot chat permissions first; current eligibility
and moderation rules are checked again before requeueing.

The Telegram admin panel is available with `/admin`. It supports a dashboard, bottle and anonymous-message report review, photo duplicate/quarantine review, bottle search/deletion, user lookup, bans, unbans, and an audit log. Telegram administrator IDs are configured with `Moderation:AdminUserIds`.

The web admin is hosted by the API project. For local Development, configure a login with User Secrets before launching it:

```powershell
cd src/Api
dotnet user-secrets set "Telegram:BotToken" "<your-bot-token>"
dotnet user-secrets set "AdminWeb:Username" "admin"
dotnet user-secrets set "AdminWeb:Password" "use-a-long-unique-password"
dotnet run --launch-profile https
```

Open `/admin/login` at the API URL. In deployment, set `Database:Path` to the same persistent absolute path for Bot and API, and set `AdminWeb:KeyRingPath` to a persistent absolute path. Production startup rejects relative data paths and a missing `AdminWeb:AllowedRemoteIps` allowlist. An empty account table requires a valid bootstrap username and PBKDF2 hash. Generate a hash with `scripts/new-admin-password-hash.ps1`; inject it as `AdminWeb:PasswordHash` via the server secret manager. Keep the web admin behind a VPN/fixed egress IP. If using a reverse proxy, list its exact address in `AdminWeb:TrustedProxyIps`; never trust arbitrary forwarded headers. The admin UI uses an HttpOnly secure cookie with a fixed eight-hour lifetime, authorization checks, antiforgery tokens for form actions, sends `Cache-Control: no-store` for admin routes, and writes management actions to the shared audit log.

On an empty admin account table, `AdminWeb:Username` and `AdminWeb:PasswordHash`
bootstrap the first account. Subsequent logins use SQLite, not the bootstrap
settings. The admin page supports creating, disabling, enabling and resetting
accounts with current-password confirmation. Changes revoke the affected
account's sessions; the last enabled account cannot be disabled. Create and
verify a second trusted account and keep bootstrap secrets protected in the
service environment for the deployment preflight. Keep the IP allowlist and optional Turnstile enabled as
appropriate; account management does not provide MFA.

For emergency recovery of an existing account, authorized server operators can
run `dotnet Api.dll recover-web-admin ABSOLUTE_DATABASE_PATH USERNAME` in an
interactive terminal with database write access. The command prompts for a
new password without echo, revokes old sessions and records an audit entry.
See the production SOP before using it.

An anonymous message recipient can report an exact message from its Telegram notification. Reports appear in both admin queues; admins can retain or redact the database content. Redaction cannot recall a Telegram message already delivered to a user's chat.

## User feedback

Users can choose `反馈/建议` in the bot menu and send one text message (up to 2,000 characters). `/cancel` exits feedback mode. The bot stores the message in SQLite and privately notifies configured admin IDs, with a persistent per-admin cooldown of one notification per minute. Feedback is retained in the web admin queue during cooldown; configure reachable IDs in `Moderation:AdminUserIds`. The web admin lets an administrator mark messages as resolved. Feedback may contain personal information, so keep the database and admin credentials private and back up the database securely.

## Onboarding and product analytics

The bot's `我的完结接龙` menu lists completed stories for their authors and actual
contributors, including stories whose completion notification was lost. The
list and story viewer respect moderation holds and mutual blocks.

On the first `/start`, a genuinely new user is registered and atomically receives three pickup credits. Repeated `/start` calls do not grant credits again; users who already had bot state before this feature are not treated as new or granted retroactive credits. A starter credit still requires an eligible public bottle to be available for pickup.

Successful registration, start, publish, pickup, reply, like, report, and block actions are recorded in SQLite without storing message contents in the event table. The authenticated web admin dashboard shows today's UTC daily active users, registrations since analytics launch, D1/D7 retention for matured cohorts from the recent 30-day cohort window, average publishes/pickups per active user over the last seven UTC days, pickup-to-reply conversion among mature pickups (a reply by that picker to the same bottle within seven days), the share of bottles published in the last seven days that have received a report, and the 30-day unique-author click rate for engagement notifications. Historical users and events are not backfilled, so early cohort figures should be interpreted as post-launch measurements.

Authors receive an anonymous private notification when a bottle is picked or liked. Pickup and like alerts are combined per author in 30-minute UTC windows and delivered through a persistent SQLite outbox with retry. Anonymous reply submission atomically validates and clears the current reply draft, stores the message, updates the thread timeline, and creates its outbox record; concurrent duplicate submissions cannot create a second message. Delivery is at-least-once, so a timeout after Telegram accepts a message can still result in a duplicate on retry. Pending replies are cancelled if the message or bottle is deleted, or either participant blocks the other/the conversation before delivery. The bottle owner can open a private timeline of pickup, like, and reply events. Timeline participants receive a stable random alias scoped to that bottle; aliases do not reveal Telegram usernames/IDs or carry across bottles. Schema changes introduced after the legacy bootstrap use the versioned `SchemaMigrations` runner. Telegram may reject proactive messages if an author has not started the bot or has blocked it; the bottle interaction itself remains recorded.

Use `我的漂流轨迹` in the main menu to open the same private timeline without a
notification. Manual menu opens do not count toward notification click rate.

Photo approval rechecks published fingerprints in the write transaction.
If another pending photo was released in the meantime, a high-confidence
duplicate stays quarantined without a pickup reward.

## Night Sea (limited release)

Dashboard seven-day metrics use the rolling UTC interval from now minus seven
days through now. Future-dated events are excluded. Retention cohorts instead
use completed UTC calendar days; notification open rate uses a 30-day window.

Users self-attest that they are 18+ before entering the separate night pool. Night pickups are available only from 23:00 to 03:00 Beijing time; night bottles can be published outside that window and remain unavailable until the next open period. The first night-pool participation in each night cycle grants one pickup credit atomically. Users can subscribe to an opening reminder delivered through the existing SQLite notification outbox. This is an age self-declaration, not identity or age verification; the feature is not a substitute for a real safety review and should remain limited until moderation operations are staffed. Bottle report reasons are persisted; minor-related and violence reports immediately hold the bottle from pickup and notify configured Telegram admins, while final action remains an admin decision. The dashboard's seven-day night activity share uses successful night-pool publishes and pickups over all pool publishes and pickups; the empty-pool rate uses failed empty-pool pickup attempts over successful night pickups plus empty-pool attempts. These are operational measures, not validated growth outcomes.

The dashboard also measures the share of all interaction events occurring during
23:00–03:00 Beijing time over the trailing seven days, independently of the pool
used. Both counts include publish, pickup, empty pickup attempts, reply, like,
report, block and story continuation events. Empty attempts are counted once
per request, not again on replay. This is the time-of-day metric for the 25% target.

Bot readiness requires a successful Telegram long poll within two minutes,
including an empty response. A successful poll clears the recent error state;
the cumulative error count remains available for monitoring.

Personal blocks only restrict interaction between the two users. Block counts
do not automatically delete bottles or ban authors; global penalties require
an administrator's review and action.

An existing ordinary bottle report can be escalated once to a severe reason
(minor safety or violence) before review. This preserves the distinct reporter
count while queueing an administrator alert.
SQLite records the report and moderation hold in the same transaction so a
concurrent administrator review cannot be undone by a delayed second hold.

Blind exchange startup requires both `BlindExchange:ManualReviewOperationsConfirmed`
and at least one positive `Moderation:AdminUserIds` entry when enabled.
This flag is an operator attestation, not proof of review readiness. Keep it
false until the review, consent, escalation and retention procedures have been
tested. Configure both processes consistently.

Blind exchange review results are queued in SQLite for both participants, whether
reviewed in the web panel or Telegram. Failed notices retry after five minutes;
withdrawal, reporting, expiry and completed reveal cancel pending ready notices.
Notices contain no photos. Telegram timeouts can cause duplicate notifications.
Pair and review notices stop retrying on Telegram 403; their failure count is
shown on the admin dashboard. Photo delivery remains uncertain on timeout.
An authenticated administrator can requeue eligible failed text notices after
password reauthentication. This does not resend photos.
Notice claims recheck expiry, both participants' bans and blocks in the write transaction.
An already initiated Telegram request cannot reliably be recalled.
Blind exchange risk reports cancel pending photo deliveries and enqueue
photo-free alerts to configured Telegram administrators. Alerts retry after
five minutes; reports remain available in the admin review queue.
Pairing also queues a private notice for each participant in the same
transaction as the pairing. Pending notices are cancelled when the exchange
ends; delivery retries after five minutes.

Story readers can report a specific segment. Pending segment reports suspend
the story until reviewed in the web or Telegram admin panel. Severe reasons
also enqueue a Telegram admin alert. Review can retain the segment or delete
the whole story; a retained report does not override other pending reports.
Each user may submit at most five story continuations per rolling hour,
enforced in the same transaction that appends the segment.
Night-pool publishing rechecks the persisted adult declaration and active
bans in the write transaction, including photo publishing.

## Admin login challenge

Optional Cloudflare Turnstile adds server-side verification to the admin login.
Set `AdminWeb__Turnstile__Enabled=true` with `SiteKey`, `SecretKey` and
`Hostname` under the same configuration section. Keep the secret in the
deployment secret store. Verification checks the expected hostname and
`admin_login` action and fails closed on network errors. Keep the production
IP allowlist enabled. Real widget and outbound connectivity must be tested
on the deployment network before enabling it.

## Story bottles

Pickers can open the current segments with the story-read button.
after closure, only the author and actual contributors may open the full story,
including through old pickup buttons. Reading,
continuing and reopening a completed story check blocks against every
contributor. Completion notifications contain a reopen action rather than
the full text, so later blocks are respected. Previously sent messages
cannot be recalled.

Choose `发布接龙瓶` to publish a text opening into the normal pool. The opening is segment 1. A picker can submit one continuation of at most 500 characters; SQLite serializes sequence assignment and enforces one contribution per user/story. Draft appends and final submission both revalidate the active story and both-direction block state inside SQLite transactions. Final submission atomically writes the segment and clears continuation state, so a concurrent append/submit cannot restore a stale draft or append twice. Permanent blocks are checked before continuation starts, while drafting, and again inside the submission transaction. The story closes after five total segments or when seven days pass without a continuation; closed stories are no longer offered for pickup. Both closure paths enqueue private completion messages in a persistent leased/retry outbox for the author and all contributors, without exposing participant IDs. Completion messages include report and reopen actions. Authors can also open current progress from the publish confirmation or their bottle list; the same participant and moderation checks apply. Reopening completed stories is restricted to the original author and contributors, so a missed notification does not make the story inaccessible. Bottle review/hold applies to the whole story, and the admin report queue includes all saved segments. The dashboard continuation rate uses distinct pickers in the latest seven completed UTC cohort days with a full seven days of observation; it counts users who continue the corresponding story within seven days of pickup. This feature is text-only; true Telegram moderation/delivery and real participant conversion remain to be validated in a controlled test.

Story submission receipts persist the draft ID and story ID in the same
transaction as the segment. Retrying a committed draft returns the authorized
story without adding another segment or clearing a newer draft. Access is
rechecked on replay; a moderated or blocked story is not returned.

## Photo bottles and duplicate review

Start a bottle draft in the private chat, then send one photo (up to 20 MB) with an optional caption. Downloads are size-limited; image headers are validated before bitmap decoding with an 8,192-pixel maximum side and an 8.5-megapixel limit, and image processing is serialized to bound memory use. The bot computes SHA-256 plus local multi-crop perceptual fingerprints. High-confidence matches are stored as duplicate-invalid; borderline matches are quarantined for admin review. Only published images are trusted as perceptual references, preventing quarantined images from spreading false positives. Both duplicate and quarantined states stay out of pickup and receive no pickup quota. User-facing acknowledgements do not disclose a duplicate reason. Unique images publish and award one quota atomically. Telegram `/admin` and the web admin both preview pending images and allow release or deletion. The web preview is proxied server-side through Telegram and requires the API process to have `Telegram:BotToken`; the token and Telegram file URL are never sent to the browser. This lightweight fingerprinting is not semantic image understanding and cannot reliably detect extreme crops, collages, mirrored images, or visually similar unrelated scenes.

Image decoding uses SkiaSharp 4.153.1 (MIT), with native assets included for Windows development and Linux deployment. Publish for the actual server RID and smoke-test image decoding there because it depends on native libraries.

## Blind photo exchange (closed beta)

Production requires an HTTPS `BlindExchange:ParticipantPortalUrl` ending in
`/exchange`, in addition to the manual-review readiness gate. The Bot sends
only a Telegram Web App link; the API verifies signed, short-lived initData
and rechecks membership, both approvals and confirmations, blocks, bans and
expiry before returning a photo. Withdrawal revokes subsequent access. Both
participants gain server-side access in one transaction; network delivery and
client display cannot be simultaneous. Configure a separate HTTPS hostname
using `deploy/drift-bottle-participant.nginx.example`; do not expose `/admin`.
Production remains disabled by default. The development-only legacy delivery
path is used when no portal URL is configured.
Portal notices retry up to five times; a permanent failure degrades readiness
until the exchange closes or expires. Participants can reopen the portal from
`/start`. A lost acknowledgement can cause a duplicate link, not a photo send.

Private text draft appends and feedback submissions use Telegram message IDs
for SQLite-backed deduplication. Draft receipts are retained for 30 days;
feedback receipts follow the same retention window. A Telegram acknowledgement
may still be sent more than once after a network failure.
Pickup requests also retain their result for 30 days. Replays do not spend
another quota or count an empty night pool twice, and content is rechecked
against current moderation and blocking rules before redelivery.
Publish and anonymous reply buttons retain their committed draft IDs so
retries cannot submit a newer draft. Photo message receipts prevent a replay
from publishing again; these receipts are retained for 30 days.

Administrators can revoke an invitation in the web panel or with
`/admin_blind_revoke <user-id>`. Revocation closes active exchanges and removes
pending photo references and deliveries. Already sent or in-flight Telegram
photos cannot be recalled. Revoked invitations still count toward the 50-account
cap for this beta and cannot be accepted again.

Delivered photos include a dedicated risk-report action. Participants can report
consent, suspected minor, or other risks without resending a photo. A report
clears stored photo references and cancels pending deliveries; administrators
can review and resolve the report in either admin interface. Already delivered
Telegram copies cannot be recalled by this action.

The blind photo exchange is disabled by default (`BlindExchange:Enabled=false`) in both Bot and API. It is limited to 50 invited Telegram accounts. An invited user must accept the versioned consent prompt before pairing; each paired participant may submit one photo. Uploads are decoded and re-encoded as JPEG before the bot forwards the sanitized file to an administrator for manual review. Both photos must be approved before either participant can confirm reveal, and both participants must confirm before either photo is delivered. Exchanges expire after 48 hours; withdrawal before delivery starts deletes stored Telegram file references and cancels delivery. An uncertain photo delivery or expired sending lease closes the exchange, deletes stored photo references and stops automatic delivery. An administrator must investigate before resetting the pairing and requesting fresh consent. Disabling the Bot feature pauses queued reveal-photo delivery; expiration cleanup continues while disabled. Admin review-list and preview queries independently filter expired exchanges. After both delivery messages succeed, the database deletes both photo records, including Telegram file IDs and hashes; this does not retract copies already delivered to Telegram, including moderator review copies. Keep the feature disabled unless moderators are staffed, Bot/API share the same persistent database and configuration, and the complete review/reveal flow has been exercised with test accounts. Consent is only an age and rights self-attestation, not age assurance; it does not establish that a participant is an adult or that an image is consensual. Do not treat this closed beta as a safe substitute for identity/age assurance or a staffed incident-response process.

Only the participant's own photo is permitted. Legacy consent and active exchanges using it are revoked by the `20270104_blind_own_photo_consent` migration; old confirmation buttons cannot authorize the new flow. Moderators must reject photos when identity, adulthood, or consent is uncertain. Self-attestation and visual review do not establish identity or age.

Web approval requires a five-minute server-side challenge issued after the
corresponding preview request and separate confirmations of ordinary content,
ownership, adulthood and consent. Telegram approval uses the updated review
buttons; older buttons cannot authorize approval. Automatic browser previews
do not prove that a reviewer actually inspected the image. These confirmations
do not establish age, identity or consent; manual review remains mandatory.

The dashboard also shows next-day return among authors with a first recorded publish in the last 30 completed UTC cohort days. It does not establish notification lift; use a properly designed comparison group to measure the target increase.

Anonymous reply drafts have a unique ID per editing session. Send/cancel buttons are bound to that ID, and SQLite validates it when appending, cancelling or committing. Legacy drafts without an ID must be cancelled and restarted.

An anonymous message recipient can escalate a pending report to a serious
reason or report again after a retain decision. Each review cycle retains
its own record; deleted messages cannot be reported again.

Story continuation buttons also bind to a unique draft ID. Stale buttons cannot submit or cancel a newer draft. Legacy drafts without an ID must be cancelled and restarted.
Story submission now requires that ID at the service and repository boundary;
the legacy unbound submission path has been removed.

Story segment reports can be escalated to a serious reason while pending.
After an administrator retains a story, a participant can report it again;
previous review records remain in the database. Pending reports keep the
story out of pickup until all are resolved.

Bottle report retention decisions are also recorded per review cycle in
`BottleReportReviewHistory`. The migration copies the latest legacy decision
for each bottle; earlier overwritten decisions cannot be recovered.
Bottle retain actions check the report revision. Escalating a message or
story report supersedes the old report ID, so stale review buttons cannot
resolve the new report.

Blind exchanges can be withdrawn after both confirmations only while neither
photo delivery has started. Withdrawal and delivery claims are serialized in
SQLite. Once a delivery is claimed, even if it later fails, withdrawal cannot
be guaranteed and the exchange must be reported if a risk is discovered.
An administrator can release a withdrawn, expired or rejected pairing using
the web panel after checking delivery, or `/admin_blind_reset <exchange-id> CONFIRMED`
after checking both recipients. Both invitees must
explicitly consent again; historical audit records are retained.
Telegram photo approval requires a five-minute, single-use token bound to the
reviewing administrator and photo. This does not replace human review.

Night sea reminders use separate subscribe and unsubscribe commands. Unsubscribe
works during feedback, anonymous reply and story editing without clearing drafts.
Only subscribing requires adult self-attestation; Telegram message receipts prevent
replayed commands from changing the current preference.

## Build and tests

The Bot checks bottle expiry hourly using `Bottles:ExpireDays` (default 90).
Expiry is a soft delete; stories, moderation holds and pending photo/message
reviews are preserved. This is not a physical data-retention purge.

深夜海域使用持久化的成年自我声明，不验证真实年龄。用户可在夜海菜单撤回声明，
同时取消开海提醒；重新进入需使用本人十分钟内的一次性确认按钮。

See [阶段验收记录](docs/goal-acceptance.md) for local evidence and outstanding
deployment and beta checks.
Use the [上线交接清单](docs/release-handoff.md) to record release sign-off.

Night-sea photo submissions during an open cycle can earn the once-per-cycle
participation reward while awaiting review. Duplicate photos do not earn it;
the normal publish quota is granted only when the photo is actually published.
Blind exchange remains disabled by default and requires an operational manual
review process, moderator IDs and an HTTPS participant portal before enabling.

Run from the repository root:

```bash
dotnet build DriftBottle.sln
dotnet test DriftBottle.sln
```

CI also runs isolated admin, Bot host and blind portal smoke checks, and checks
PR patch whitespace. These do not connect to real Telegram or certify production
deployment. See the acceptance record for remaining environment checks.

Production API startup requires an absolute shared `Database:Path`, an absolute persistent `AdminWeb:KeyRingPath`, a PBKDF2 password hash, and an explicit admin IP allowlist. See `docs/production-release-sop.md` before deployment. Linux backup/restore scripts and systemd timer templates are in `scripts/` and `deploy/`. Backups require `BACKUP_DIR` to be an already-mounted filesystem by default; if the mount is missing, the backup fails instead of silently writing to the system disk. An off-host mount and a real restore rehearsal are still required.

The backup unit also requires `KEYRING_PATH` pointing to the API's persistent
key ring. It encrypts key XML files separately; restore with
`scripts/restore-keyring.sh` into a new directory, never over a live key ring.

The API admin dashboard includes the combined pending count across engagement, anonymous-reply, story-completion, blind-exchange, and severe-report notification outboxes. `/health/ready` includes the same count and returns 503 when it reaches `Ops:MaxPendingOutboxDeliveries` (default 100), allowing the systemd healthcheck failure webhook to alert on queue accumulation. Tune this threshold for the service's normal traffic and disabled blind-exchange backlog before production.

The Bot process exposes loopback-only liveness/readiness endpoints on `127.0.0.1:5061` by default. Readiness reports that Telegram polling was started, plus recent update and polling-error metadata; external monitoring must alert on recent errors and process restarts. Do not expose this port publicly. API, Bot, backup, and readiness service failures can trigger the rate-limited systemd webhook unit. Set `ALERT_WEBHOOK_URL` in `/etc/drift-bottle/alerts.env` to enable external notification; it must use HTTPS. Without configuration, failures remain visible in journald. Verify delivery with a controlled failure before relying on this alert path.

Polling retries failed updates without discarding them. For an irrecoverable
update, the interactive `authorize-update-skip` command requires database write
access and records a time-limited, bot-specific authorization. Skipping loses the
update permanently; inspect side effects and back up first. See the production SOP.
