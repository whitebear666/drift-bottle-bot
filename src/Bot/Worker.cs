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
    private readonly BotRuntimeStatus? _runtimeStatus;
    private readonly IBotUpdateRecoveryRepository? _recovery;
    private long _botId;
    private int? _admittedUpdateId;
    private int? _callbackActionAdmittedId;
    private int _pollFailures;
    private int _updateFailures;

    public Worker(
        ILogger<Worker> logger,
        IConfiguration config,
        IEnumerable<ITelegramCommand> messageCommands,
        IEnumerable<ITelegramCallbackCommand> callbackCommands,
        IUserRateLimitRepository rateLimits,
        ITelegramBotClient? botClient = null,
        BotRuntimeStatus? runtimeStatus = null,
        IBotUpdateRecoveryRepository? recovery = null)
    {
        _logger = logger;
        _messageCommands = messageCommands.ToList();
        _callbackCommands = callbackCommands.ToList();
        _rateLimits = rateLimits;
        _runtimeStatus = runtimeStatus;
        _recovery = recovery;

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
        await InitializeTelegramWithRetryAsync(stoppingToken, TimeSpan.FromSeconds(5));

        _runtimeStatus?.MarkPollingStarted();
        int? offset = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                offset = await PollOnceAsync(offset, stoppingToken);
                _pollFailures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                await HandleErrorAsync(_bot, ex, stoppingToken);
                await Task.Delay(PollingBackoff.Delay(++_pollFailures, ex), stoppingToken);
            }
        }
    }

    internal async Task InitializeTelegramWithRetryAsync(CancellationToken ct, TimeSpan retryDelay)
    {
        var failures = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var me = await TelegramRequestDeadline.RunAsync(token => _bot.GetMe(token), TimeSpan.FromSeconds(20), ct);
                _botId = me.Id;
                await TelegramRequestDeadline.RunAsync(async token =>
                {
                    await DeleteWebhookPreservingPendingUpdatesAsync(_bot, token);
                    return true;
                }, TimeSpan.FromSeconds(20), ct);
                _logger.LogInformation("Telegram bot started");
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _runtimeStatus?.MarkPollingError(ex.GetType().Name);
                _logger.LogWarning("Telegram startup failed; retrying ({ErrorType})", ex.GetType().Name);
                var delay = retryDelay == TimeSpan.Zero ? TimeSpan.Zero : PollingBackoff.Delay(++failures, ex);
                await Task.Delay(delay, ct);
            }
        }
    }

    internal async Task<int?> PollOnceAsync(int? offset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var updates = await TelegramRequestDeadline.RunAsync(token => _bot.GetUpdates(offset: offset, timeout: 30,
            allowedUpdates: Array.Empty<UpdateType>(), cancellationToken: token), TimeSpan.FromSeconds(45), ct);
        foreach (var update in updates)
        {
            try
            {
                if (_recovery is not null && _botId > 0 && await _recovery.TryApplySkipAsync(_botId, update.Id, ct))
                {
                    _logger.LogWarning("Operator-authorized update skip applied (updateId={UpdateId})", update.Id);
                    _runtimeStatus?.MarkUpdateRecovered(update.Id);
                    _updateFailures = 0;
                    _admittedUpdateId = null;
                    _callbackActionAdmittedId = null;
                    offset = update.Id + 1;
                    continue;
                }
                await HandleUpdateAsync(_bot, update, ct);
                _runtimeStatus?.MarkUpdateRecovered(update.Id);
                _updateFailures = 0;
                _admittedUpdateId = null;
                _callbackActionAdmittedId = null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _runtimeStatus?.MarkPollingError(ex.GetType().Name);
                _runtimeStatus?.MarkUpdateFailed(update.Id);
                _logger.LogWarning("Update processing failed; retaining update {UpdateId} for retry ({ErrorType})", update.Id, ex.GetType().Name);
                await Task.Delay(PollingBackoff.Delay(++_updateFailures, ex), ct);
                return offset;
            }
            offset = update.Id + 1;
        }
        _runtimeStatus?.MarkPollSucceeded();
        return offset;
    }

    internal static Task DeleteWebhookPreservingPendingUpdatesAsync(ITelegramBotClient bot, CancellationToken ct)
        => bot.DeleteWebhook(dropPendingUpdates: false, cancellationToken: ct);

    internal async Task HandleUpdateAsync(ITelegramBotClient bot, Update update, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var alreadyAdmitted = _admittedUpdateId == update.Id;
            switch (update.Type)
            {
                case UpdateType.Message:
                    if (update.Message is { } msg)
                    {
                        if (ChatPolicy.AllowsMessage(msg))
                        {
                            if (alreadyAdmitted || await AllowUpdateAsync(bot, msg.From!.Id, msg.Chat.Id, false, null, ct))
                            {
                                _admittedUpdateId = update.Id;
                                await HandleMessageAsync(bot, msg, ct);
                            }
                        }
                        else
                            _logger.LogDebug("Ignoring non-private message (chatType={ChatType})", msg.Chat.Type);
                    }
                    break;

                case UpdateType.CallbackQuery:
                    if (update.CallbackQuery is { } cq)
                    {
                        if (ChatPolicy.AllowsCallback(cq))
                        {
                            if (!alreadyAdmitted && _callbackActionAdmittedId != update.Id)
                            {
                                if (!await AllowCallbackActionAsync(bot, cq, ct)) break;
                                _callbackActionAdmittedId = update.Id;
                            }
                            // Safety actions have their own limits and must remain available during routine traffic spikes.
                            if (alreadyAdmitted || CallbackRateLimitPolicy.IsBlindWithdrawal(cq.Data) || CallbackRateLimitPolicy.IsSafetyBlockPath(cq.Data) ||
                                CallbackRateLimitPolicy.IsUrgentReportPath(cq.Data) || await AllowUpdateAsync(bot, cq.From.Id, cq.Message!.Chat.Id, true, cq.Id, ct))
                            {
                                _admittedUpdateId = update.Id;
                                await HandleCallbackAsync(bot, cq, ct);
                            }
                        }
                        else
                            await CallbackAcknowledgement.TryAnswerAsync(bot, cq.Id, ct: ct);
                    }
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode >= 400 && ex.ErrorCode < 500 && ex.ErrorCode != 429)
        {
            _logger.LogWarning("Telegram rejected update action (updateId={UpdateId}, code={Code})", update.Id, ex.ErrorCode);
        }
        catch (Exception ex) when (TransientFailure.Is(ex)) { throw; }
        catch (Exception ex)
        {
            _logger.LogError("HandleUpdateAsync failed (updateType={UpdateType}, errorType={ErrorType})", update.Type, ex.GetType().Name);
            throw;
        }
        _runtimeStatus?.MarkUpdateHandled();
    }

    private async Task<bool> AllowCallbackActionAsync(ITelegramBotClient bot, CallbackQuery query, CancellationToken ct)
    {
        var rule = CallbackRateLimitPolicy.For(query.Data);
        if (await _rateLimits.TryAcquireAsync(query.From.Id, rule.Action, DateTimeOffset.UtcNow, rule.Limit, rule.Window, ct)) return true;
            await CallbackAcknowledgement.TryAnswerAsync(bot, query.Id, "操作较频繁，请稍后再试。", ct: ct);
        return false;
    }

    private async Task<bool> AllowUpdateAsync(ITelegramBotClient bot, long userId, long chatId, bool isCallback, string? callbackId, CancellationToken ct)
    {
        if (await _rateLimits.TryAcquireAsync(userId, "updates", DateTimeOffset.UtcNow, 20, TimeSpan.FromMinutes(1), ct))
            return true;

        _logger.LogWarning("Rate limit exceeded for a private update");
        if (isCallback && callbackId is not null)
            await CallbackAcknowledgement.TryAnswerAsync(bot, callbackId, "操作太频繁，请稍后再试。", ct: ct);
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

        await bot.SendMessage(message.Chat.Id, "没识别出这条指令。请使用下方菜单，或发送 /start 查看菜单。", cancellationToken: ct);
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

        await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "此操作已失效，请回到菜单重新操作。", showAlert: true, ct: ct);
    }

    private Task HandleErrorAsync(ITelegramBotClient bot, Exception exception, CancellationToken ct)
    {
        _runtimeStatus?.MarkPollingError(exception.GetType().Name);
        _logger.LogError("Telegram polling error ({ErrorType})", exception.GetType().Name);
        return Task.CompletedTask;
    }
}
