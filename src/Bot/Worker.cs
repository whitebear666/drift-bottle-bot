using Bot.Commands;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Application.Common;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Bot.Telegram;

namespace Bot;

public sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly ITelegramBotClient _bot;
    private readonly IReadOnlyList<ITelegramCommand> _messageCommands;
    private readonly IReadOnlyList<ITelegramCallbackCommand> _callbackCommands;
    private readonly IUserRateLimitRepository _rateLimits;

    public Worker(
        ILogger<Worker> logger,
        IConfiguration config,
        IEnumerable<ITelegramCommand> messageCommands,
        IEnumerable<ITelegramCallbackCommand> callbackCommands,
        IUserRateLimitRepository rateLimits,
        ITelegramBotClient? botClient = null)
    {
        _logger = logger;
        _messageCommands = messageCommands.ToList();
        _callbackCommands = callbackCommands.ToList();
        _rateLimits = rateLimits;

        if (botClient is not null)
            _bot = botClient;
        else
        {
            var token = config["Telegram:BotToken"];
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Missing Telegram:BotToken in configuration (User Secrets).");
            _bot = new TelegramBotClient(token);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var me = await _bot.GetMe(stoppingToken);
        _logger.LogInformation("Telegram bot started: @{Username} (Id={Id})", me.Username, me.Id);

        await DeleteWebhookPreservingPendingUpdatesAsync(_bot, stoppingToken);

        var receiverOptions = new ReceiverOptions
        {
            AllowedUpdates = Array.Empty<UpdateType>()
        };

        _bot.StartReceiving(HandleUpdateAsync, HandleErrorAsync, receiverOptions, stoppingToken);

        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    internal static Task DeleteWebhookPreservingPendingUpdatesAsync(ITelegramBotClient bot, CancellationToken ct)
        => bot.DeleteWebhook(dropPendingUpdates: false, cancellationToken: ct);

    internal async Task HandleUpdateAsync(ITelegramBotClient bot, Update update, CancellationToken ct)
    {
        try
        {
            switch (update.Type)
            {
                case UpdateType.Message:
                    if (update.Message is { } msg)
                    {
                        if (ChatPolicy.AllowsMessage(msg))
                        {
                            if (await AllowUpdateAsync(bot, msg.From!.Id, msg.Chat.Id, false, null, ct))
                                await HandleMessageAsync(bot, msg, ct);
                        }
                        else
                            _logger.LogDebug("Ignoring non-private message (chatId={ChatId}, chatType={ChatType})", msg.Chat.Id, msg.Chat.Type);
                    }
                    break;

                case UpdateType.CallbackQuery:
                    if (update.CallbackQuery is { } cq)
                    {
                        if (ChatPolicy.AllowsCallback(cq))
                        {
                            if (await AllowCallbackActionAsync(bot, cq, ct)
                                && await AllowUpdateAsync(bot, cq.From.Id, cq.Message!.Chat.Id, true, cq.Id, ct))
                                await HandleCallbackAsync(bot, cq, ct);
                        }
                        else
                            await bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("HandleUpdateAsync failed (updateType={UpdateType}, errorType={ErrorType})", update.Type, ex.GetType().Name);
        }
    }

    private async Task<bool> AllowCallbackActionAsync(ITelegramBotClient bot, CallbackQuery query, CancellationToken ct)
    {
        var rule = CallbackRateLimitPolicy.For(query.Data);
        if (await _rateLimits.TryAcquireAsync(query.From.Id, rule.Action, DateTimeOffset.UtcNow, rule.Limit, rule.Window, ct)) return true;
        await bot.AnswerCallbackQuery(query.Id, "操作较频繁，请稍后再试。", cancellationToken: ct);
        return false;
    }

    private async Task<bool> AllowUpdateAsync(ITelegramBotClient bot, long userId, long chatId, bool isCallback, string? callbackId, CancellationToken ct)
    {
        if (await _rateLimits.TryAcquireAsync(userId, "updates", DateTimeOffset.UtcNow, 20, TimeSpan.FromMinutes(1), ct))
            return true;

        _logger.LogWarning("Rate limit exceeded for a private update");
        if (isCallback && callbackId is not null)
            await bot.AnswerCallbackQuery(callbackId, "操作太频繁，请稍后再试。", cancellationToken: ct);
        else if (await _rateLimits.TryAcquireAsync(userId, "rate-limit-notice", DateTimeOffset.UtcNow, 1, TimeSpan.FromMinutes(1), ct))
            await bot.SendMessage(chatId, "操作太频繁，请稍后再试。", cancellationToken: ct);
        return false;
    }

    private async Task HandleMessageAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var photoCommand = _messageCommands.FirstOrDefault(c => c.CanHandle(message));
        if (photoCommand is not null)
        {
            await photoCommand.HandleAsync(bot, message, ct);
            return;
        }
        if (message.Text is null) return;

        _logger.LogInformation("Received private message update (hasText={HasText}, hasPhoto={HasPhoto})",
            message.Text is not null,
            message.Photo is { Length: > 0 });

        var cmd = _messageCommands.FirstOrDefault(c => c.CanHandle(message));
        if (cmd is not null)
        {
            await cmd.HandleAsync(bot, message, ct);
            return;
        }

        await bot.SendMessage(message.Chat.Id, "收到：" + message.Text, cancellationToken: ct);
    }

    private async Task HandleCallbackAsync(ITelegramBotClient bot, CallbackQuery callbackQuery, CancellationToken ct)
    {
        _logger.LogInformation("Received private callback update");

        var cmd = _callbackCommands.FirstOrDefault(c => c.CanHandle(callbackQuery));
        if (cmd is not null)
        {
            await cmd.HandleAsync(bot, callbackQuery, ct);
            return;
        }

        // 没匹配到就先把 loading 状态???掉
        if (callbackQuery.Id is not null)
            await bot.AnswerCallbackQuery(callbackQuery.Id, cancellationToken: ct);
    }

    private Task HandleErrorAsync(ITelegramBotClient bot, Exception exception, CancellationToken ct)
    {
        _logger.LogError("Telegram polling error ({ErrorType})", exception.GetType().Name);
        return Task.CompletedTask;
    }
}
