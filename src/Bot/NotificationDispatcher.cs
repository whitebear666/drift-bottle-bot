using Application.Administration;
using Bot.Telegram;
using Application.NightSea;
using Application.Bottles.Contracts;
using Application.Stories;
using Application.BlindExchange;
using Application.Conversations.Contracts;
using Application.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Telegram.Bot;

namespace Bot;

public sealed class NotificationDispatcher : BackgroundService
{
    private readonly IBottleActivityRepository _activities;
    private readonly IConversationDeliveryRepository _conversationDeliveries;
    private readonly ITelegramBotClient _bot;
    private readonly ILogger<NotificationDispatcher> _logger;
    private readonly NightSeaService _nightSea;
    private readonly IStoryRepository _stories;
    private readonly IBlindExchangeRepository _blindExchange;
    private readonly Application.Risk.IAdminReportAlertRepository _reportAlerts;
    private readonly bool _blindExchangeEnabled;
    private readonly string? _participantPortalUrl;
    private readonly long[] _moderatorIds;
    private readonly IFeedbackNotificationRepository? _feedback;
    private readonly Application.Risk.IConversationRiskAlertRepository? _conversationAlerts;
    private readonly IBottleRepository? _bottles;
    private readonly int _expireDays;
    private DateTimeOffset _nextBottleCleanupUtc;
    private readonly NightReminderScanSchedule _nightReminderScan = new();
    private long _telegramNotBeforeTicks;
    private readonly ITelegramDeliveryCooldown? _cooldown;
    private readonly IDailySeedRepository? _dailySeeds;
    private readonly long _seedOperator;
    private DateOnly? _lastSeedDate;

    public NotificationDispatcher(IBottleActivityRepository activities, IConversationDeliveryRepository conversationDeliveries, NightSeaService nightSea, IStoryRepository stories, IBlindExchangeRepository blindExchange, Application.Risk.IAdminReportAlertRepository reportAlerts, IOptions<BlindExchangeOptions> blindExchangeOptions, IConfiguration configuration, ILogger<NotificationDispatcher> logger, ITelegramBotClient? botClient = null, IFeedbackNotificationRepository? feedback = null, Application.Risk.IConversationRiskAlertRepository? conversationAlerts = null, IBottleRepository? bottles = null)
    {
        _activities = activities;
        _cooldown = activities as ITelegramDeliveryCooldown;
        _conversationDeliveries = conversationDeliveries;
        _logger = logger;
        _nightSea = nightSea;
        _stories = stories;
        _blindExchange = blindExchange;
        _reportAlerts = reportAlerts;
        _feedback = feedback;
        _conversationAlerts = conversationAlerts;
        _bottles = bottles ?? activities as IBottleRepository;
        _expireDays = Math.Max(1, configuration.GetValue("Bottles:ExpireDays", 90));
        _blindExchangeEnabled = blindExchangeOptions.Value.Enabled;
        _participantPortalUrl = blindExchangeOptions.Value.ParticipantPortalUrl;
        blindExchangeOptions.Value.ValidateProductionDelivery(false);
        _moderatorIds = configuration.GetSection("Moderation:AdminUserIds").Get<long[]>() ?? [];
        _dailySeeds = activities as IDailySeedRepository;
        _seedOperator = configuration.GetValue<long>("DailySeeds:OperatorUserId");
        if (!configuration.GetValue<bool>("DailySeeds:Enabled")) _seedOperator = 0;
        if (_seedOperator > 0 && !_moderatorIds.Contains(_seedOperator))
            throw new InvalidOperationException("DailySeeds:OperatorUserId must be a configured moderator.");
        if (botClient is not null) _bot = botClient;
        else
        {
            var token = configuration["Telegram:BotToken"];
            if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Missing Telegram:BotToken for notification delivery.");
            _bot = new TelegramBotClient(token);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await DispatchCycleAsync(stoppingToken);
        }
    }

    internal async Task DispatchCycleAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var seedDate = DailyTopics.BeijingDate(now);
        if (_dailySeeds is not null && _seedOperator > 0 && _lastSeedDate != seedDate)
            await RunBatchAsync("daily-seed", async () =>
            {
                await _dailySeeds.PublishDailySeedAsync(_seedOperator, seedDate, now, ct);
                _lastSeedDate = seedDate;
            }, ct);
        if (_bottles is not null && now >= _nextBottleCleanupUtc)
            await RunBatchAsync("bottle-expiry", async () =>
            {
                await _bottles.DeleteExpiredAsync(now.AddDays(-_expireDays), now, ct);
                _nextBottleCleanupUtc = now.AddHours(1);
            }, ct);
        if (!_blindExchangeEnabled)
            await RunBatchAsync("blind-disabled", () => _blindExchange.CloseDisabledExchangesAsync(DateTimeOffset.UtcNow, ct), ct);
        if (_nightReminderScan.ShouldScan(now))
            await RunBatchAsync("night-reminders", async () =>
            {
                if (await _nightSea.TryEnqueueOpenRemindersAsync(ct)) _nightReminderScan.MarkScanned(now);
            }, ct);
        await RunBatchAsync("story-expiry", () => _stories.CloseExpiredAsync(DateTimeOffset.UtcNow, ct), ct);
        await RunBatchAsync("blind-expiry", () => _blindExchange.CloseExpiredExchangesAsync(DateTimeOffset.UtcNow, ct), ct);
        // Local expiry must continue even when Telegram delivery is unavailable.
        try
        {
            if (_cooldown is not null && await _cooldown.GetTelegramDeliveryCooldownAsync(ct) is { } until)
                RememberCooldown(until);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning("Telegram cooldown unavailable ({ErrorType}); dispatch deferred", ex.GetType().Name);
            return;
        }
        await RunBatchAsync("blind-review-copy-cleanup", () => DispatchBlindReviewCopyCleanupAsync(ct), ct);
        await RunDeliveryBatchAsync("severe-report", () => DispatchAdminReportAlertsAsync(ct), ct);
        await RunDeliveryBatchAsync("conversation-risk", () => DispatchConversationRiskAlertsAsync(ct), ct);
        await RunDeliveryBatchAsync("blind-risk", () => DispatchBlindRiskAlertsAsync(ct), ct);
        await RunDeliveryBatchAsync("engagement", () => DispatchDueAsync(ct), ct);
        await RunDeliveryBatchAsync("conversation", () => DispatchConversationDeliveriesAsync(ct), ct);
        await RunDeliveryBatchAsync("story", () => DispatchStoryCompletionsAsync(ct), ct);
        await RunDeliveryBatchAsync("blind-delivery", () => DispatchBlindExchangeDeliveriesAsync(ct), ct);
        await RunDeliveryBatchAsync("blind-pair", () => DispatchBlindPairNoticesAsync(ct), ct);
        await RunDeliveryBatchAsync("blind-review", () => DispatchBlindReviewNoticesAsync(ct), ct);
        await RunDeliveryBatchAsync("feedback", () => DispatchFeedbackAsync(ct), ct);
    }

    internal async Task DispatchBlindReviewCopyCleanupAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _telegramNotBeforeTicks)) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var copy in await _blindExchange.GetDueReviewCopiesAsync(now, ct))
        {
            if (!await _blindExchange.TryClaimReviewCopyAsync(copy.Id, now, ct)) continue;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                await _bot.DeleteMessage(copy.ChatId, copy.MessageId, timeout.Token);
                await _blindExchange.FinishReviewCopyAsync(copy.Id, true, DateTimeOffset.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 400 && ex.Message.Contains("message to delete not found", StringComparison.OrdinalIgnoreCase))
            {
                await _blindExchange.FinishReviewCopyAsync(copy.Id, true, DateTimeOffset.UtcNow, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Blind review copy cleanup failed (id={Id}, type={ErrorType})", copy.Id, ex.GetType().Name);
                await _blindExchange.FinishReviewCopyAsync(copy.Id, false, DateTimeOffset.UtcNow, ct);
                if (IsRateLimited(ex)) { await RetryBaseAsync(ex, ct); return; }
            }
        }
    }

    internal async Task DispatchFeedbackAsync(CancellationToken ct)
    {
        if (_feedback is null) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var item in await _feedback.GetDueFeedbackNotificationsAsync(now, 50, ct))
        {
            if (!_moderatorIds.Contains(item.AdminUserId))
            {
                await _feedback.CancelFeedbackNotificationAsync(item.Id, _moderatorIds, ct);
                continue;
            }
            if (!await _feedback.TryClaimFeedbackNotificationAsync(item.Id, now, ct)) continue;
            try
            {
                await SendWithTimeoutAsync(token => _bot.SendMessage(item.AdminUserId, $"后台收到用户反馈 #{item.FeedbackId}，请在管理后台查看反馈队列。", cancellationToken: token), ct);
                await _feedback.CompleteFeedbackNotificationAsync(item.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
            {
                _logger.LogWarning("Feedback notification forbidden (outboxId={Id})", item.Id);
                await _feedback.FailFeedbackNotificationAsync(item.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Feedback notification failed ({ErrorType})", ex.GetType().Name);
                await _feedback.RetryFeedbackNotificationAsync(item.Id, await RetryBaseAsync(ex, ct), ct);
                if (IsRateLimited(ex)) return;
            }
        }
    }

    private async Task RunBatchAsync(string name, Func<Task> batch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { await batch(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogWarning("Notification batch {Batch} failed ({ErrorType})", name, ex.GetType().Name); }
    }

    private Task RunDeliveryBatchAsync(string name, Func<Task> batch, CancellationToken ct)
        => DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _telegramNotBeforeTicks)
            ? Task.CompletedTask : RunBatchAsync(name, batch, ct);

    private async Task<DateTimeOffset> RetryBaseAsync(Exception error, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (error is not global::Telegram.Bot.Exceptions.ApiRequestException { ErrorCode: 429 } api)
            return now;
        var seconds = Math.Max(1, api.Parameters?.RetryAfter ?? 30);
        var until = now.AddSeconds(seconds);
        RememberCooldown(until);
        if (_cooldown is not null) await _cooldown.ExtendTelegramDeliveryCooldownAsync(until, ct);
        _logger.LogWarning("Telegram rate limit; notification dispatch paused for {Seconds}s", seconds);
        return until;
    }

    private void RememberCooldown(DateTimeOffset until)
    {
        long previous;
        do
        {
            previous = Interlocked.Read(ref _telegramNotBeforeTicks);
            if (previous >= until.UtcTicks) break;
        } while (Interlocked.CompareExchange(ref _telegramNotBeforeTicks, until.UtcTicks, previous) != previous);
    }

    private static bool IsRateLimited(Exception error)
        => error is global::Telegram.Bot.Exceptions.ApiRequestException { ErrorCode: 429 };

    internal static async Task<T> SendWithTimeoutAsync<T>(Func<CancellationToken, Task<T>> send,
        CancellationToken ct, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        return await send(deadline.Token);
    }

    internal async Task DispatchConversationDeliveriesAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var delivery in await _conversationDeliveries.GetDueConversationDeliveriesAsync(now, 50, ct))
        {
            if (!await _conversationDeliveries.TryClaimConversationDeliveryAsync(delivery.Id, now, ct)) continue;
            try
            {
                if (!await _conversationDeliveries.CanDeliverConversationAsync(delivery.Id, DateTimeOffset.UtcNow, ct)) continue;
                await SendWithTimeoutAsync(token => _bot.SendMessage(delivery.RecipientUserId,
                    $"收到一条匿名回复（瓶子 {delivery.BottleNo}）：\n\n{delivery.Content}",
                    linkPreviewOptions: new global::Telegram.Bot.Types.LinkPreviewOptions { IsDisabled = true },
                    replyMarkup: TelegramButtons.IncomingAnonymousMessage(delivery.ThreadId, delivery.MessageId), cancellationToken: token), ct);
                await _conversationDeliveries.CompleteConversationDeliveryAsync(delivery.Id, DateTimeOffset.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
            {
                _logger.LogWarning("Anonymous reply delivery forbidden (outboxId={Id})", delivery.Id);
                await _conversationDeliveries.FailConversationDeliveryAsync(delivery.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Anonymous reply delivery failed (type={ErrorType})", ex.GetType().Name);
                await _conversationDeliveries.RetryConversationDeliveryAsync(delivery.Id, await RetryBaseAsync(ex, ct), ct);
                if (IsRateLimited(ex)) return;
            }
        }
    }

    internal async Task DispatchConversationRiskAlertsAsync(CancellationToken ct)
    {
        if (_conversationAlerts is null) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var alert in await _conversationAlerts.GetDueConversationAlertsAsync(now, ct))
        {
            if (!_moderatorIds.Contains(alert.AdminUserId))
            {
                await _conversationAlerts.CancelConversationAlertAsync(alert.Id, _moderatorIds, ct);
                continue;
            }
            if (!await _conversationAlerts.TryClaimConversationAlertAsync(alert.Id, now, ct)) continue;
            try
            {
                if (!await _conversationAlerts.CanDeliverConversationAlertAsync(alert.Id, ct)) continue;
                var reason = alert.Reason == "minor" ? "涉及未成年人" : "暴力或威胁";
                await SendWithTimeoutAsync(token => _bot.SendMessage(alert.AdminUserId, $"匿名消息严重举报：{reason}\n消息 ID：{alert.MessageId:D}\n请在管理后台审核。", cancellationToken: token), ct);
                await _conversationAlerts.CompleteConversationAlertAsync(alert.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
            {
                _logger.LogWarning("Conversation risk alert forbidden (id={Id})", alert.Id);
                await _conversationAlerts.FailConversationAlertAsync(alert.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Conversation risk alert failed ({ErrorType})", ex.GetType().Name);
                await _conversationAlerts.RetryConversationAlertAsync(alert.Id, await RetryBaseAsync(ex, ct), ct);
                if (IsRateLimited(ex)) return;
            }
        }
    }

    internal async Task DispatchAdminReportAlertsAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var alert in await _reportAlerts.GetDueAsync(now, 50, ct))
        {
            if (!_moderatorIds.Contains(alert.AdminUserId))
            {
                await _reportAlerts.CancelAsync(alert.Id, _moderatorIds, ct);
                continue;
            }
            if (!await _reportAlerts.TryClaimAsync(alert.Id, now, ct)) continue;
            try
            {
                if (!await _reportAlerts.CanDeliverAsync(alert.Id, ct)) continue;
                var reason = alert.Reason == "minor" ? "涉及未成年人" : "暴力或威胁";
                await SendWithTimeoutAsync(token => _bot.SendMessage(alert.AdminUserId,
                    $"严重举报，内容已暂停展示\n原因：{reason}\n瓶子 ID：{alert.BottleId:D}\n举报计数：{alert.DistinctReporterCount}\n请检查瓶子及接龙段落审核队列。", cancellationToken: token), ct);
                await _reportAlerts.CompleteAsync(alert.Id, DateTimeOffset.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
            {
                _logger.LogWarning("Severe report alert forbidden (id={Id})", alert.Id);
                await _reportAlerts.FailAsync(alert.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Severe report alert delivery failed (type={ErrorType})", ex.GetType().Name);
                await _reportAlerts.RetryAsync(alert.Id, await RetryBaseAsync(ex, ct), ct);
                if (IsRateLimited(ex)) return;
            }
        }
    }

    internal async Task DispatchBlindPairNoticesAsync(CancellationToken ct)
    {
        if (!_blindExchangeEnabled) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var notice in await _blindExchange.GetDuePairNoticesAsync(now, 20, ct, _moderatorIds))
        {
            if (!await _blindExchange.TryClaimPairNoticeAsync(notice.Id, now, ct, _moderatorIds)) continue;
            try
            {
                await SendWithTimeoutAsync(token => _bot.SendMessage(notice.RecipientUserId,
                    $"已配对。请在 48 小时内发送本人照片，并在照片说明中填写 /blind_photo {notice.ExchangeId:D}。照片需人工审核，双方确认后才会揭晓。",
                    replyMarkup: TelegramButtons.BlindSession(notice.ExchangeId, canReveal: false), cancellationToken: token), ct);
                await _blindExchange.CompletePairNoticeAsync(notice.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
            {
                _logger.LogWarning("Blind pair notice forbidden (id={Id})", notice.Id);
                await _blindExchange.FailPairNoticeAsync(notice.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Blind pair notice failed (type={ErrorType})", ex.GetType().Name);
                await _blindExchange.RetryPairNoticeAsync(notice.Id, await RetryBaseAsync(ex, ct), ct);
                if (IsRateLimited(ex)) return;
            }
        }
    }

    internal async Task DispatchBlindRiskAlertsAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var alert in await _blindExchange.GetDueRiskAlertsAsync(now, 50, ct))
        {
            if (!_moderatorIds.Contains(alert.AdminUserId))
            {
                await _blindExchange.CancelRiskAlertAsync(alert.Id, _moderatorIds, ct);
                continue;
            }
            if (!await _blindExchange.TryClaimRiskAlertAsync(alert.Id, now, ct)) continue;
            try
            {
                if (!await _blindExchange.CanDeliverRiskAlertAsync(alert.Id, ct)) continue;
                var reason = alert.Reason switch { "minor" => "疑似未成年人", "consent" => "未经同意", _ => "其他风险" };
                await SendWithTimeoutAsync(token => _bot.SendMessage(alert.AdminUserId, $"盲盒风险举报：{reason}\n交换 ID：{alert.ExchangeId:D}\n请在管理后台跟进，不要索取照片。", cancellationToken: token), ct);
                await _blindExchange.CompleteRiskAlertAsync(alert.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
            {
                _logger.LogWarning("Blind risk alert forbidden (id={Id})", alert.Id);
                await _blindExchange.FailRiskAlertAsync(alert.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Blind risk alert failed (type={ErrorType})", ex.GetType().Name);
                await _blindExchange.RetryRiskAlertAsync(alert.Id, await RetryBaseAsync(ex, ct), ct);
                if (IsRateLimited(ex)) return;
            }
        }
    }

    internal async Task DispatchBlindReviewNoticesAsync(CancellationToken ct)
    {
        if (!_blindExchangeEnabled) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var notice in await _blindExchange.GetDueReviewNoticesAsync(now, 20, ct, _moderatorIds))
        {
            if (!await _blindExchange.TryClaimReviewNoticeAsync(notice.Id, now, ct, _moderatorIds)) continue;
            try
            {
                if (notice.Ready)
                    await SendWithTimeoutAsync(token => _bot.SendMessage(notice.RecipientUserId, BlindReadyMessage(),
                        replyMarkup: TelegramButtons.BlindSession(notice.ExchangeId, canReveal: true), cancellationToken: token), ct);
                else
                    await SendWithTimeoutAsync(token => _bot.SendMessage(notice.RecipientUserId, "本次盲盒交换未通过人工审核，照片不会揭晓。", cancellationToken: token), ct);
                await _blindExchange.CompleteReviewNoticeAsync(notice.Id, DateTimeOffset.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
            {
                _logger.LogWarning("Blind review notice forbidden (id={Id})", notice.Id);
                await _blindExchange.FailReviewNoticeAsync(notice.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Blind review notice failed (type={ErrorType})", ex.GetType().Name);
                await _blindExchange.RetryReviewNoticeAsync(notice.Id, await RetryBaseAsync(ex, ct), ct);
                if (IsRateLimited(ex)) return;
            }
        }
    }

    internal static string BlindReadyMessage()
        => "双方照片都已通过人工审核。双方确认后可通过安全入口查看；撤回或到期后将无法再次访问，已查看的内容无法收回。";

    internal async Task DispatchBlindExchangeDeliveriesAsync(CancellationToken ct)
    {
        if (!_blindExchangeEnabled || string.IsNullOrWhiteSpace(_participantPortalUrl)) return;
        var now = DateTimeOffset.UtcNow;
        var due = await _blindExchange.GetDueDeliveriesAsync(now, 20, ct, _moderatorIds);
        foreach (var delivery in due)
        {
            if (!await _blindExchange.TryClaimPortalNoticeAsync(delivery.Id, now, ct, _moderatorIds)) continue;
            try
            {
                var url = $"{_participantPortalUrl}?exchangeId={delivery.ExchangeId:D}";
                await SendWithTimeoutAsync(token => _bot.SendMessage(delivery.RecipientUserId,
                    "双方已确认。请打开安全查看入口；撤回或到期后入口将失效。",
                    replyMarkup: new global::Telegram.Bot.Types.ReplyMarkups.InlineKeyboardMarkup(new[]
                    {
                        new[] { global::Telegram.Bot.Types.ReplyMarkups.InlineKeyboardButton.WithWebApp("查看交换照片", new global::Telegram.Bot.Types.WebAppInfo { Url = url }) },
                        new[] { global::Telegram.Bot.Types.ReplyMarkups.InlineKeyboardButton.WithCallbackData("举报风险并停止交换", $"bxrm:{delivery.ExchangeId:D}") }
                    }),
                    cancellationToken: token), ct);
                await _blindExchange.CompletePortalNoticeAsync(delivery.Id, DateTimeOffset.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning("Blind portal notice failed (outboxId={Id}, type={ErrorType})", delivery.Id, ex.GetType().Name);
                var forbidden = ex is global::Telegram.Bot.Exceptions.ApiRequestException { ErrorCode: 403 };
                await _blindExchange.RetryPortalNoticeAsync(delivery.Id, await RetryBaseAsync(ex, ct), forbidden, ct);
                if (IsRateLimited(ex)) return;
            }
        }
    }

    internal async Task DispatchStoryCompletionsAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await _stories.GetDueCompletionNotificationsAsync(now, 50, ct);
        foreach (var notification in due)
        {
            if (!await _stories.TryClaimStoryNotificationAsync(notification.Id, now, ct)) continue;
            try
            {
                var story = await _stories.GetAsync(notification.StoryId, DateTimeOffset.UtcNow, ct);
                if (story is null)
                {
                    // A moderation hold may have appeared after the claim. Do not mark it sent.
                    await _stories.RetryStoryNotificationAsync(notification.Id, DateTimeOffset.UtcNow, ct);
                    continue;
                }
                if (!await _stories.CanDeliverStoryNotificationAsync(notification.Id, DateTimeOffset.UtcNow, ct))
                    continue;
                if (story.IsClosed)
                {
                    await SendWithTimeoutAsync(token => _bot.SendMessage(notification.RecipientUserId, "你参与的接龙故事已完结。点击下方按钮查看完整故事。",
                        replyMarkup: TelegramButtons.StoryCompletedActions(notification.StoryId), cancellationToken: token), ct);
                }
                await _stories.CompleteStoryNotificationAsync(notification.Id, DateTimeOffset.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
            {
                _logger.LogWarning("Story completion delivery forbidden (outboxId={Id})", notification.Id);
                await _stories.FailStoryNotificationAsync(notification.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Story completion delivery failed (type={ErrorType})", ex.GetType().Name);
                await _stories.RetryStoryNotificationAsync(notification.Id, await RetryBaseAsync(ex, ct), ct);
                if (IsRateLimited(ex)) return;
            }
        }
    }

    internal async Task DispatchDueAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await _activities.GetDueNotificationsAsync(now, 50, ct);
        foreach (var notification in due)
        {
            if (!await _activities.TryClaimNotificationAsync(notification.Id, now, ct)) continue;
            try
            {
                if (notification.NotificationType == "night_open")
                {
                    if (!await _nightSea.CanSendClaimedReminderAsync(notification.Id, notification.RecipientUserId, notification.BucketStartUtc, ct))
                    {
                        await _activities.CancelNotificationAsync(notification.Id, ct);
                        continue;
                    }
                    await SendWithTimeoutAsync(token => _bot.SendMessage(notification.RecipientUserId,
                        "深夜海域已开海（北京时间 23:00–03:00）。夜海瓶池现已开放捞取。",
                        replyMarkup: BotMenus.NightSeaMenu(), cancellationToken: token), ct);
                    await _activities.CompleteNotificationAsync(notification.Id, DateTimeOffset.UtcNow, ct);
                    continue;
                }
                var summary = await _activities.GetEngagementSummaryAsync(
                    notification.RecipientUserId, notification.BucketStartUtc, notification.BucketStartUtc.AddMinutes(30), ct);
                if (summary.HasHeld)
                {
                    await _activities.DeferNotificationAsync(notification.Id, DateTimeOffset.UtcNow, ct);
                    continue;
                }
                if (summary.PickupCount + summary.LikeCount == 0)
                {
                    await _activities.CancelNotificationAsync(notification.Id, ct);
                    continue;
                }
                var message = $"你的瓶子收到 {summary.PickupCount} 次捞取、{summary.LikeCount} 个赞。";
                await SendWithTimeoutAsync(token => _bot.SendMessage(notification.RecipientUserId, message,
                    replyMarkup: TelegramButtons.ViewTimeline(notification.Id), cancellationToken: token), ct);
                await _activities.CompleteNotificationAsync(notification.Id, DateTimeOffset.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
            {
                _logger.LogInformation("Recipient cannot receive notifications (outboxId={Id})", notification.Id);
                await _activities.CancelNotificationAsync(notification.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Notification delivery failed (type={ErrorType})", ex.GetType().Name);
                await _activities.RetryNotificationAsync(notification.Id, await RetryBaseAsync(ex, ct), ct);
                if (IsRateLimited(ex)) return;
            }
        }
    }
}
