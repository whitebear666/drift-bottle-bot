using Application.Bottles;
using Application.Users.Contracts;
using Bot.Telegram;
using Telegram.Bot;
using Telegram.Bot.Types;
using Microsoft.Extensions.Options;

namespace Bot.Commands;

public sealed class MenuCommand : ITelegramCommand
{
    private readonly BottleService _service;
    private readonly IUserStateRepository _userStates;
    private readonly BottleOptions _bottleOptions;

    public MenuCommand(BottleService service, IUserStateRepository userStates, IOptions<BottleOptions> bottleOptions)
    {
        _service = service;
        _userStates = userStates;
        _bottleOptions = bottleOptions.Value;
    }

    public bool CanHandle(Message message)
        => message.Text is BotMenus.StartCompose
        or BotMenus.Publish
        or BotMenus.Pickup
        or BotMenus.MyBottles
        or BotMenus.Feedback;

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var chatId = message.Chat.Id;
        var userId = message.From!.Id;
        var text = message.Text!;

        try
        {
            // 如果正在编辑匿名回复，先拦截菜单操作，避免状态混乱
            var state = await _userStates.GetAsync(userId, ct);
            if (state.IsReplying)
            {
                await bot.SendMessage(
                    chatId,
                    "你正在编辑匿名回复：请先继续输入并点击“发送”，或点击“取消”。",
                    replyMarkup: TelegramButtons.ReplySendCancel(),
                    cancellationToken: ct);
                return;
            }

            if (text == BotMenus.Feedback)
            {
                state.IsProvidingFeedback = true;
                await _userStates.SaveAsync(state, ct);
                await bot.SendMessage(chatId, "请直接发送你的问题或建议（最多 2000 字）。发送 /cancel 可取消。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            switch (text)
            {
                case BotMenus.StartCompose:
                    await _service.StartComposeAsync(userId, ct);
                    await bot.SendMessage(
                        chatId,
                        "已进入编辑模式：请发送瓶子内容（可多条消息拼接）。发送完成后点击“结束编辑并发布瓶子”。",
                        replyMarkup: BotMenus.MainMenu(),
                        cancellationToken: ct);
                    return;

                case BotMenus.Publish:
                    {
                        var (bottleId, bottleNo, quota) = await _service.PublishAsync(userId, ct);
                        var markup = TelegramButtons.DeleteMyBottle(bottleId);

                        await bot.SendMessage(
                            chatId,
                            $"已扔出一个瓶子：{bottleNo}\n当前可捞次数：{quota}",
                            replyMarkup: markup,
                            cancellationToken: ct);
                        return;
                    }

                case BotMenus.Pickup:
                    {
                        var picked = await _service.PickupAsync(userId, ct);
                        var markup = TelegramButtons.PickedBottleActions(picked.bottleId);

                        await bot.SendMessage(
                            chatId,
                            $"你捞到了瓶子 {picked.bottleNo}\n\n{picked.content}\n\n被捞取次数：{picked.pickupCount}\n点赞数：{picked.likeCount}\n当前可捞次数：{picked.pickupQuota}\n瓶子有效期：发布后 {_bottleOptions.ExpireDays} 天",
                            replyMarkup: markup,
                            cancellationToken: ct);
                        return;
                    }

                case BotMenus.MyBottles:
                    {
                        var markup = TelegramButtons.MyBottlesPage(page: 1);
                        await bot.SendMessage(
                            chatId,
                            "你的瓶子：",
                            replyMarkup: markup,
                            cancellationToken: ct);
                        return;
                    }
            }
        }
        catch (Exception ex)
        {
            await bot.SendMessage(chatId, ex.Message, replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
        }
    }
}
