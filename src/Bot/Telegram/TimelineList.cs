using Application.Administration;
using Application.Common;
using Telegram.Bot;

namespace Bot.Telegram;

internal static class TimelineList
{
    public static async Task SendAsync(ITelegramBotClient bot, long chatId, long userId, int page,
        IBottleActivityRepository activity, CancellationToken ct)
    {
        page = Paging.NormalizePage(page);
        var events = await activity.ListAuthorTimelineAsync(userId, Paging.Offset(page, 10), 11, ct);
        var body = events.Count == 0
            ? "这一页暂无漂流轨迹。瓶子被捞起、点赞或收到回复后，记录会出现在这里。"
            : string.Join("\n\n", events.Take(10).Select(item => $"{EventName(item.EventType)} · {item.ActorAlias}\n瓶子 {item.BottleNo} · {item.OccurredAtUtc.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}（北京时间）"));
        await bot.SendMessage(chatId, $"我的漂流轨迹\n\n{body}", replyMarkup: TelegramButtons.TimelinePage(page, events.Count > 10), cancellationToken: ct);
    }

    private static string EventName(string eventType) => eventType switch
    {
        "pickup" => "被捞起",
        "publish" => "已发布",
        "like" => "收到点赞",
        "reply" => "收到匿名回复",
        _ => "互动更新"
    };
}
