using Application.Administration;
using Bot.Telegram;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Bot.Commands;

public sealed class StartCommand : ITelegramCommand
{
    private const int StarterPickupQuota = 3;
    private readonly IProductAnalyticsRepository _analytics;

    public StartCommand(IProductAnalyticsRepository analytics) => _analytics = analytics;

    public bool CanHandle(Message message)
        => message.Text?.StartsWith("/start", StringComparison.OrdinalIgnoreCase) == true;

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var userId = message.From!.Id;
        var now = DateTimeOffset.UtcNow;
        var isNewUser = await _analytics.RegisterUserAsync(userId, now, StarterPickupQuota, ct);
        await _analytics.RecordEventAsync(userId, "start", null, DateTimeOffset.UtcNow, ct);
        await bot.SendMessage(
            chatId: message.Chat.Id,
            text: isNewUser
                ? "欢迎来到漂流瓶！已送你 3 次捞取机会，点“捞一个瓶子”就可以开始。"
                : "漂流瓶 Bot 已启动。请使用下方菜单操作。",
            replyMarkup: BotMenus.MainMenu(),
            cancellationToken: ct);
    }
}
