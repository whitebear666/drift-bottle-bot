using Application.Administration;
using Application.Common;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Bot.Commands;

public sealed class EngagementCommand(IEngagementRepository engagement, IRegionalPoolRepository? regions = null) : ITelegramCommand
{
    public bool CanHandle(Message message) => message.Text?.Trim().Split(' ')[0].ToLowerInvariant() is
        "/stats" or "/favorites" or "/topic" or "/region";

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var user = message.From!.Id;
        var chat = message.Chat.Id;
        var parts = message.Text!.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (parts[0].ToLowerInvariant())
        {
            case "/region":
                if (regions is null) throw new InvalidOperationException("地区服务不可用。");
                if (parts.Length == 2)
                {
                    var region = parts[1] == "全国" ? null : parts[1];
                    if (!RegionalPool.IsValid(region))
                    {
                        await bot.SendMessage(chat, "可选：" + string.Join("、", RegionalPool.Regions) + "、全国", cancellationToken: ct);
                        return;
                    }
                    await regions.SetRegionAsync(user, region, ct);
                    await bot.SendMessage(chat, $"已设置：{region ?? "全国"}。发瓶时记录所选大区，捞瓶优先同区，空时回全国。", cancellationToken: ct);
                    return;
                }
                var current = await regions.GetRegionAsync(user, ct);
                await bot.SendMessage(chat, $"当前地区：{current ?? "全国"}。自愿选择大区，不获取定位。\n使用 /region 华东 或 /region 全国 修改。\n可选：" + string.Join("、", RegionalPool.Regions), cancellationToken: ct);
                break;
            case "/stats":
                var s = await engagement.GetPersonalStatsAsync(user, ct);
                await bot.SendMessage(chat, $"个人累计统计\n发布：{s.Published}\n捞取：{s.Picked}\n收到捞取：{s.ReceivedPickups}\n收到点赞：{s.ReceivedLikes}\n收藏：{s.Favorites}", cancellationToken: ct);
                break;
            case "/topic":
                var day = DailyTopics.BeijingDate(DateTimeOffset.UtcNow);
                await bot.SendMessage(chat, $"今日话题：{DailyTopics.ForDate(day)}\n可以通过菜单扔一个瓶子分享。", cancellationToken: ct);
                break;
            case "/favorites":
                var page = parts.Length == 2 && int.TryParse(parts[1], out var n) ? Paging.NormalizePage(n) : 1;
                await SendFavoritesAsync(bot, chat, user, page, engagement, ct);
                break;
        }
    }

    internal static async Task SendFavoritesAsync(ITelegramBotClient bot, long chat, long user, int page, IEngagementRepository engagement, CancellationToken ct)
    {
                page = Paging.NormalizePage(page);
                var ids = await engagement.ListFavoritesAsync(user, (page - 1) * 10, 11, ct);
                var rows = ids.Take(10).Select(id => new[] { InlineKeyboardButton.WithCallbackData("查看 " + id.ToString("N")[..8], $"fav.view:{id:D}"),
                    InlineKeyboardButton.WithCallbackData("取消收藏", $"fav.remove:{id:D}") }).ToList();
                if (page > 1 || ids.Count > 10)
                {
                    var nav = new List<InlineKeyboardButton>();
                    if (page > 1) nav.Add(InlineKeyboardButton.WithCallbackData("上一页", $"fav.page:{page - 1}"));
                    if (ids.Count > 10) nav.Add(InlineKeyboardButton.WithCallbackData("下一页", $"fav.page:{page + 1}"));
                    rows.Add(nav.ToArray());
                }
                await bot.SendMessage(chat, ids.Count == 0 ? "暂无收藏。" : $"我的收藏，第 {page} 页。不可用的瓶子无法查看。",
                    replyMarkup: rows.Count == 0 ? null : new InlineKeyboardMarkup(rows), cancellationToken: ct);
    }
}
