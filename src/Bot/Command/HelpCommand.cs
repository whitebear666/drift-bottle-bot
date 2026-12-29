using Telegram.Bot;
using Telegram.Bot.Types;

namespace Bot.Commands;

public sealed class HelpCommand : ITelegramCommand
{
    public bool CanHandle(Message message)
        => message.Text?.StartsWith("/help", StringComparison.OrdinalIgnoreCase) == true;

    public Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
        => bot.SendMessage(
            chatId: message.Chat.Id,
            text: "漂流瓶玩法\n/start 打开菜单，首次使用赠送 3 次捞取机会。\n扔一个瓶子：发送文字或图片，按提示发布。\n捞一个瓶子：随机查看别人的瓶子；发布瓶子可补充次数。\n你可以点赞、收藏、匿名回复，也可以举报或拉黑。双方各发送至少两条消息后，可自愿确认交换用户名。\n我的瓶子和漂流轨迹可在菜单中查看。\n/invite 邀请链接，双方各得 3 次捞取。\n/topic 今日话题，/stats 个人统计，/favorites 我的收藏。\n/region 查看或选择大区，默认全国。\n\n内容规则\n请勿发布涉及未成年人的不当内容、暴力威胁、骚扰、违法内容或未经同意的他人隐私影像。请尊重他人，发现问题可举报。\n/help 查看本说明。",
            cancellationToken: ct);
}
