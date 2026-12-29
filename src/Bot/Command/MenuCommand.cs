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
    private readonly Application.Administration.IBottleActivityRepository? _activity;
    private readonly Application.NightSea.NightSeaService? _nightSea;
    private readonly Application.Stories.StoryService? _stories;

    public MenuCommand(BottleService service, IUserStateRepository userStates, IOptions<BottleOptions> bottleOptions, Application.Administration.IBottleActivityRepository? activity = null, Application.NightSea.NightSeaService? nightSea = null, Application.Stories.StoryService? stories = null)
    {
        _service = service;
        _userStates = userStates;
        _bottleOptions = bottleOptions.Value;
        _activity = activity;
        _nightSea = nightSea;
        _stories = stories;
    }

    public bool CanHandle(Message message)
        => BotMenus.IsMenuText(message.Text);

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var chatId = message.Chat.Id;
        var userId = message.From!.Id;
        var text = message.Text!;

        try
        {
            if (text == BotMenus.MyTimeline)
            {
                if (_activity is null) throw new InvalidOperationException("轨迹服务暂不可用。");
                await TimelineList.SendAsync(bot, chatId, userId, 1, _activity, ct);
                return;
            }
            if (text == BotMenus.MyStories)
            {
                if (_stories is null) throw new InvalidOperationException("接龙服务暂不可用。");
                await StoryList.SendAsync(bot, chatId, userId, 1, _stories, ct);
                return;
            }
            if (text == BotMenus.NightSeaRevoke)
            {
                if (_nightSea is null) throw new InvalidOperationException("深夜海域暂不可用。");
                await _nightSea.RevokeAdultAsync(userId, ct);
                await bot.SendMessage(chatId, "已撤回成年声明并取消开海提醒。重新确认前不能使用夜海。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }
            if (text == BotMenus.NightSeaReminder)
            {
                await bot.SendMessage(chatId, "请在新版菜单选择订阅或取消开海提醒。", replyMarkup: BotMenus.NightSeaMenu(), cancellationToken: ct);
                return;
            }
            if (text is BotMenus.NightSeaSubscribe or BotMenus.NightSeaUnsubscribe)
            {
                if (_nightSea is null) throw new InvalidOperationException("深夜海域暂不可用。");
                var enabled = await _nightSea.SetReminderSubscriptionAsync(userId, text == BotMenus.NightSeaSubscribe, ct, message.MessageId);
                await bot.SendMessage(chatId, enabled ? "已订阅开海提醒。" : "已取消开海提醒。", replyMarkup: BotMenus.NightSeaMenu(), cancellationToken: ct);
                return;
            }
            var state = await _userStates.GetAsync(userId, ct);
            if (state.IsProvidingFeedback)
            {
                await bot.SendMessage(chatId, "你正在填写反馈，请先发送反馈或使用 /cancel 取消。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }
            if (state.IsReplying)
            {
                if (state.ReplyDraftId is not { } draftId)
                {
                    await bot.SendMessage(chatId, "旧回复草稿已失效，请使用 /cancel 后重新开始回复。", cancellationToken: ct);
                    return;
                }
                await bot.SendMessage(chatId, "你正在编辑匿名回复：请先继续输入并点击“发送”，或点击“取消”。", replyMarkup: TelegramButtons.ReplySendCancel(draftId), cancellationToken: ct);
                return;
            }
            if (state.IsContinuingStory)
            {
                if (state.StoryDraftId is not { } storyDraftId)
                {
                    await bot.SendMessage(chatId, "旧接龙草稿已失效，请使用 /cancel 后重新开始。", cancellationToken: ct);
                    return;
                }
                await bot.SendMessage(chatId, "你正在续写接龙：请先发送内容并提交，或点取消。", replyMarkup: TelegramButtons.StoryDraftActions(storyDraftId), cancellationToken: ct);
                return;
            }

            if (text == BotMenus.NightSea)
            {
                if (_nightSea is null) throw new InvalidOperationException("深夜海域暂不可用。");
                if (!await _nightSea.HasAdultConsentAsync(userId, ct))
                {
                    var challenge = await _nightSea.CreateAgeChallengeAsync(userId, ct);
                    await bot.SendMessage(chatId, "深夜海域仅供已满 18 周岁的用户使用。请确认你的年龄；这是自我声明，不能替代真实年龄核验。", replyMarkup: TelegramButtons.NightSeaAgeGate(challenge), cancellationToken: ct);
                    return;
                }
                await bot.SendMessage(chatId, "深夜海域：夜海瓶子独立于普通池。发瓶可随时进行；捞取仅在北京时间 23:00–03:00 开放。", replyMarkup: BotMenus.NightSeaMenu(), cancellationToken: ct);
                return;
            }
            if (text == BotMenus.NightSeaReturn)
            {
                await bot.SendMessage(chatId, "已返回主菜单。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }
            if (text == BotMenus.NightSeaCompose)
            {
                if (_nightSea is null) throw new InvalidOperationException("深夜海域暂不可用。");
                var rewardGranted = await _service.StartComposeAsync(userId, ct, nightSea: true);
                var reward = rewardGranted ? "本夜首次参与奖励已到账：+1 次捞取。\n" : "";
                await bot.SendMessage(chatId, $"{reward}已进入夜海发瓶编辑。发布后瓶子会留在独立夜海池，下一次开海可被捞取。", replyMarkup: BotMenus.NightSeaMenu(), cancellationToken: ct);
                return;
            }
            if (text == BotMenus.NightSeaPickup)
            {
                if (_nightSea is null) throw new InvalidOperationException("深夜海域暂不可用。");
                var picked = await _service.PickupAsync(userId, ct, nightSea: true, messageId: message.MessageId);
                if (!await _service.CanDeliverPickupAsync(userId, picked.bottleId, true, ct))
                    throw new InvalidOperationException("此瓶当前不可查看，请重新选择。");
                var rewardText = picked.RewardGranted ? "本夜首次参与奖励已到账：+1 次捞取。\n\n" : "";
                var caption = $"{rewardText}你捞到了夜海瓶子 {picked.bottleNo}\n\n{picked.content}\n\n剩余捞取次数：{picked.pickupQuota}";
                if (picked.ImageFileId is { } imageId)
                    await bot.SendPhoto(chatId, global::Telegram.Bot.Types.InputFile.FromFileId(imageId), caption: caption, replyMarkup: TelegramButtons.PickedBottleActions(picked.bottleId), cancellationToken: ct);
                else
                    await bot.SendMessage(chatId, caption, replyMarkup: TelegramButtons.PickedBottleActions(picked.bottleId, picked.IsStoryBottle), cancellationToken: ct);
                return;
            }
            if (text == BotMenus.Feedback)
            {
                if (!await _userStates.TryStartFeedbackAsync(userId, ct))
                    throw new InvalidOperationException("请先完成或取消当前操作。");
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

                case BotMenus.StartStoryCompose:
                    await _service.StartComposeAsync(userId, ct, story: true);
                    await bot.SendMessage(chatId, "请输入接龙故事开头（最多 500 字），发送后点击“结束编辑并发布瓶子”。开头算第 1 段。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                    return;

                case BotMenus.Publish:
                    {
                        if (state.IsComposing && state.ComposeDraftId is { } draftId && !string.IsNullOrWhiteSpace(state.Draft))
                            await bot.SendMessage(chatId, "请使用当前草稿的确认按钮发布。", replyMarkup: TelegramButtons.PublishDraft(draftId), cancellationToken: ct);
                        else
                            await bot.SendMessage(chatId, "请先开始编辑并发送瓶子内容，再使用草稿确认按钮。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                        return;
                    }

                case BotMenus.Pickup:
                    {
                        var picked = await _service.PickupAsync(userId, ct, messageId: message.MessageId);
                        if (!await _service.CanDeliverPickupAsync(userId, picked.bottleId, false, ct))
                            throw new InvalidOperationException("此瓶当前不可查看，请重新选择。");
                        var markup = TelegramButtons.PickedBottleActions(picked.bottleId, picked.IsStoryBottle);

                        if (picked.IsStoryBottle && _stories is not null)
                        {
                            var story = await _stories.GetPickedAsync(userId, picked.bottleId, ct);
                            await bot.SendMessage(chatId, StoryList.FormatStory(story, $"你捞到了接龙 {picked.bottleNo}"),
                                replyMarkup: markup, cancellationToken: ct);
                            return;
                        }

                        var lifetime = picked.IsStoryBottle ? "接龙在满 5 段或连续 7 天无人续写时结束" : $"瓶子有效期：发布后 {_bottleOptions.ExpireDays} 天";
                        var caption = $"你捞到了瓶子 {picked.bottleNo}\n\n{picked.content}\n\n被捞取次数：{picked.pickupCount}\n点赞数：{picked.likeCount}\n当前可捞次数：{picked.pickupQuota}\n{lifetime}";
                        if (picked.ImageFileId is { } imageFileId)
                            await bot.SendPhoto(chatId, global::Telegram.Bot.Types.InputFile.FromFileId(imageFileId), caption: caption, replyMarkup: markup, cancellationToken: ct);
                        else
                            await bot.SendMessage(chatId, caption, replyMarkup: markup, cancellationToken: ct);
                        return;
                    }

                case BotMenus.MyBottles:
                    {
                        await MyBottleList.SendAsync(bot, chatId, userId, 1, _service, ct);
                        return;
                    }
            }
        }
        catch (Application.NightSea.NightSeaPoolEmptyException ex)
        {
            await bot.SendMessage(chatId, ex.Message, replyMarkup: BotMenus.NightSeaMenu(), cancellationToken: ct);
        }
        catch (Application.NightSea.NightSeaPickupCooldownException ex)
        {
            await bot.SendMessage(chatId, ex.Message, replyMarkup: BotMenus.NightSeaMenu(), cancellationToken: ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (Bot.Telegram.TransientFailure.Is(ex)) { throw; }
        catch (InvalidOperationException ex)
        {
            await bot.SendMessage(chatId, ex.Message, replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
        }
    }

}
