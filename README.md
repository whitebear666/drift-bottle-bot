# Drift Bottle Bot

A Telegram drifting-bottle bot built with .NET 10 LTS.

## Local setup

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

The Telegram admin panel is available with `/admin`. It supports a dashboard, report review, photo duplicate/quarantine review, bottle search/deletion, user lookup, bans, unbans, and an audit log. Telegram administrator IDs are configured with `Moderation:AdminUserIds`.

The web admin is hosted by the API project. Configure a separate login with User Secrets before launching it:

```powershell
cd src/Api
dotnet user-secrets set "Telegram:BotToken" "<your-bot-token>"
dotnet user-secrets set "AdminWeb:Username" "admin"
dotnet user-secrets set "AdminWeb:Password" "use-a-long-unique-password"
dotnet run --launch-profile https
```

Open `/admin/login` at the API URL. The API defaults to the same SQLite file as the bot when run from the repository. In deployment, set `Database:Path` to the exact same database file for both processes. Use HTTPS and a strong unique password; never expose the database file publicly. The admin UI uses an HttpOnly secure cookie, authorization checks, antiforgery tokens for form actions, and writes management actions to the shared audit log.

## User feedback

Users can choose `反馈/建议` in the bot menu and send one text message (up to 2,000 characters). `/cancel` exits feedback mode. The bot stores the message in SQLite and privately notifies configured admin IDs, with a persistent per-admin cooldown of one notification per minute. Feedback is retained in the web admin queue during cooldown; configure reachable IDs in `Moderation:AdminUserIds`. The web admin lets an administrator mark messages as resolved. Feedback may contain personal information, so keep the database and admin credentials private and back up the database securely.

## Onboarding and product analytics

On the first `/start`, a genuinely new user is registered and atomically receives three pickup credits. Repeated `/start` calls do not grant credits again; users who already had bot state before this feature are not treated as new or granted retroactive credits. A starter credit still requires an eligible public bottle to be available for pickup.

Successful registration, start, publish, pickup, reply, like, report, and block actions are recorded in SQLite without storing message contents in the event table. The authenticated web admin dashboard shows today's UTC daily active users, registrations since analytics launch, D1/D7 retention for matured cohorts from the recent 30-day cohort window, average publishes/pickups per active user over the last seven UTC days, pickup-to-reply conversion among mature pickups (a reply by that picker to the same bottle within seven days), the share of bottles published in the last seven days that have received a report, and the 30-day unique-author click rate for engagement notifications. Historical users and events are not backfilled, so early cohort figures should be interpreted as post-launch measurements.

Authors receive an anonymous private notification when a bottle is picked or liked. Pickup and like alerts are combined per author in 30-minute UTC windows and delivered through a persistent SQLite outbox with retry. A reply arrives immediately as an anonymous private message with a timeline link. The bottle owner can open a private timeline of pickup, like, and reply events. Timeline participants receive a stable random alias scoped to that bottle; aliases do not reveal Telegram usernames/IDs or carry across bottles. Schema changes introduced after the legacy bootstrap use the versioned `SchemaMigrations` runner. Telegram may reject proactive messages if an author has not started the bot or has blocked it; the bottle interaction itself remains recorded.

## Photo bottles and duplicate review

Start a bottle draft in the private chat, then send one photo (up to 20 MB) with an optional caption. Downloads are size-limited, image dimensions are validated before bitmap decoding, and image processing is serialized to bound memory use. The bot computes SHA-256 plus local multi-crop perceptual fingerprints. High-confidence matches are stored as duplicate-invalid; borderline matches are quarantined for admin review. Only published images are trusted as perceptual references, preventing quarantined images from spreading false positives. Both duplicate and quarantined states stay out of pickup and receive no pickup quota. User-facing acknowledgements do not disclose a duplicate reason. Unique images publish and award one quota atomically. Telegram `/admin` and the web admin both preview pending images and allow release or deletion. The web preview is proxied server-side through Telegram and requires the API process to have `Telegram:BotToken`; the token and Telegram file URL are never sent to the browser. This lightweight fingerprinting is not semantic image understanding and cannot reliably detect extreme crops, collages, mirrored images, or visually similar unrelated scenes.

Image decoding uses SkiaSharp 4.153.1 (MIT), with native assets included for Windows development and Linux deployment. Publish for the actual server RID and smoke-test image decoding there because it depends on native libraries.

## Build and tests

Run from the repository root:

```bash
dotnet build DriftBottle.sln
dotnet test DriftBottle.sln
```
