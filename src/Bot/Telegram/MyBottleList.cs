using Application.Bottles;
using Application.Common;
using Telegram.Bot;

namespace Bot.Telegram;

internal static class MyBottleList
{
    private const int PageSize = 5;

    internal static async Task<(string Text, global::Telegram.Bot.Types.ReplyMarkups.InlineKeyboardMarkup Markup)> LoadAsync(
        long userId, int page, BottleService bottles, CancellationToken ct)
    {
        page = Paging.NormalizePage(page);
        var items = await bottles.ListMyBottlesAsync(userId, page, PageSize + 1, ct, PageSize);
        return (items.Count == 0 ? "这一页没有瓶子。" : $"你的瓶子，第 {page} 页：",
            TelegramButtons.MyBottlesList(page, items.Take(PageSize).ToArray(), items.Count > PageSize));
    }

    internal static async Task SendAsync(ITelegramBotClient bot, long chatId, long userId, int page,
        BottleService bottles, CancellationToken ct)
    {
        var (text, markup) = await LoadAsync(userId, page, bottles, ct);
        await bot.SendMessage(chatId, text, replyMarkup: markup, cancellationToken: ct);
    }
}
