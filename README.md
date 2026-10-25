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

## Build and tests

Run from the repository root:

```bash
dotnet build DriftBottle.sln
dotnet test DriftBottle.sln
```
