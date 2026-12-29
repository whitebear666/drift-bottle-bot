using Application.Common;
using Application.Stories;
using Telegram.Bot;
using Telegram.Bot.Types.ReplyMarkups;

namespace Bot.Telegram;

internal static class StoryList
{
    internal static string FormatStory(StorySnapshot story, string heading)
        => heading + "\n\n" + string.Join("\n\n", story.Segments.Select(segment => $"第 {segment.Sequence} 段\n{segment.Content}"));

    internal static async Task SendAsync(ITelegramBotClient bot, long chatId, long userId, int page, StoryService stories, CancellationToken ct)
    {
        page = Paging.NormalizePage(page);
        var entries = await stories.ListCompletedAsync(userId, page, ct);
        var rows = entries.Take(5).Select(entry => new[]
        {
            InlineKeyboardButton.WithCallbackData($"{entry.BottleNo} | {entry.SegmentCount} 段", $"story.view:{entry.BottleId:D}")
        }).ToList();
        var navigation = new List<InlineKeyboardButton>();
        if (page > 1) navigation.Add(InlineKeyboardButton.WithCallbackData("上一页", $"stories.page:{page - 1}"));
        if (entries.Count > 5 && page < Paging.MaxPage)
            navigation.Add(InlineKeyboardButton.WithCallbackData("下一页", $"stories.page:{page + 1}"));
        if (navigation.Count > 0) rows.Add(navigation.ToArray());
        await bot.SendMessage(chatId, entries.Count == 0 ? "没有可查看的完结接龙。" : $"我的完结接龙，第 {page} 页：",
            replyMarkup: rows.Count == 0 ? null : new InlineKeyboardMarkup(rows), cancellationToken: ct);
    }
}
