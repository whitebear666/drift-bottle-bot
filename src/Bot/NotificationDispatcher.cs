using Application.Administration;
using Bot.Telegram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Telegram.Bot;

namespace Bot;

public sealed class NotificationDispatcher : BackgroundService
{
    private readonly IBottleActivityRepository _activities;
    private readonly ITelegramBotClient _bot;
    private readonly ILogger<NotificationDispatcher> _logger;

    public NotificationDispatcher(IBottleActivityRepository activities, IConfiguration configuration, ILogger<NotificationDispatcher> logger)
    {
        _activities = activities;
        _logger = logger;
        var token = configuration["Telegram:BotToken"];
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Missing Telegram:BotToken for notification delivery.");
        _bot = new TelegramBotClient(token);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await DispatchDueAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogWarning("Notification dispatch batch failed ({ErrorType})", ex.GetType().Name); }
        }
    }

    private async Task DispatchDueAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await _activities.GetDueNotificationsAsync(now, 50, ct);
        foreach (var notification in due)
        {
            if (!await _activities.TryClaimNotificationAsync(notification.Id, now, ct)) continue;
            try
            {
                var summary = await _activities.GetEngagementSummaryAsync(
                    notification.RecipientUserId, notification.BucketStartUtc, notification.BucketStartUtc.AddMinutes(30), ct);
                if (summary.PickupCount + summary.LikeCount > 0)
                {
                    var message = $"过去半小时，你的瓶子收到 {summary.PickupCount} 次捞取、{summary.LikeCount} 个赞。";
                    await _bot.SendMessage(notification.RecipientUserId, message,
                        replyMarkup: TelegramButtons.ViewTimeline(), cancellationToken: ct);
                }
                await _activities.CompleteNotificationAsync(notification.Id, DateTimeOffset.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning("Notification delivery failed (type={ErrorType})", ex.GetType().Name);
                await _activities.RetryNotificationAsync(notification.Id, DateTimeOffset.UtcNow, ct);
            }
        }
    }
}
