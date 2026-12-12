# Drift Bottle Bot

A Telegram drifting-bottle bot built with .NET 8.

## Local setup

1. Install the .NET 8 SDK.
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

SQLite stores bottles, pickups, likes, user state, reports, blocks, bans, anonymous conversation threads, and messages. Tables are initialized automatically; no manual database setup is required.

## Admin tools

The Telegram admin panel is available with `/admin`. It supports a dashboard, report review, bottle search/deletion, user lookup, bans, unbans, and an audit log. Telegram administrator IDs are configured with `Moderation:AdminUserIds`.

The web admin is hosted by the API project. Configure a separate login with User Secrets before launching it:

```powershell
cd src/Api
dotnet user-secrets set "AdminWeb:Username" "admin"
dotnet user-secrets set "AdminWeb:Password" "use-a-long-unique-password"
dotnet run --launch-profile https
```

Open `/admin/login` at the API URL. The API defaults to the same SQLite file as the bot when run from the repository. In deployment, set `Database:Path` to the exact same database file for both processes. Use HTTPS and a strong unique password; never expose the database file publicly. The admin UI uses an HttpOnly secure cookie, authorization checks, antiforgery tokens for form actions, and writes management actions to the shared audit log.

## User feedback

Users can choose `反馈/建议` in the bot menu and send one text message (up to 2,000 characters). `/cancel` exits feedback mode. The bot stores the message in SQLite and privately notifies every Telegram ID in `Moderation:AdminUserIds`; configure at least one reachable admin ID. The web admin shows feedback records and lets an administrator mark them as resolved. Feedback may contain personal information, so keep the database and admin credentials private and back up the database securely.

## Build and tests

Run from the repository root:

```bash
dotnet build DriftBottle.sln
dotnet test DriftBottle.sln
```
