using Application.Bottles;
using Application.Conversations;
using Application.Risk;
using Application.Users.Contracts;
using Bot.Telegram;
using Telegram.Bot;
using Telegram.Bot.Types;
using Microsoft.Extensions.Options;
using Bot.Moderation;


namespace Bot.Commands;

public sealed class CallbackCommand : ITelegramCallbackCommand
{
    private readonly BottleService _service;
    private readonly ConversationService _conversations;
    private readonly IUserStateRepository _userStates;
    private readonly ModerationService _moderation;
    private readonly Application.Administration.AdminService _admin;
    private readonly Application.Administration.IProductAnalyticsRepository? _analytics;
    private readonly Application.Administration.IBottleActivityRepository? _activity;
    private readonly Application.NightSea.NightSeaService? _nightSea;
    private readonly AdminOptions _adminOptions;
    private readonly Application.Stories.StoryService? _stories;
    private readonly Application.BlindExchange.BlindExchangeService? _blindExchange;
    private readonly Application.Risk.IAdminReportAlertRepository? _reportAlerts;
    private readonly Application.Administration.IEngagementRepository? _engagement;
    private readonly Application.Administration.IIdentityUnlockRepository? _unlock;


    public CallbackCommand(BottleService service,ConversationService conversations,IUserStateRepository userStates,ModerationService moderation,Application.Administration.AdminService admin,Application.Administration.IProductAnalyticsRepository? analytics = null,Application.Administration.IBottleActivityRepository? activity = null,Application.NightSea.NightSeaService? nightSea = null, IOptions<AdminOptions>? adminOptions = null, Application.Stories.StoryService? stories = null, Application.BlindExchange.BlindExchangeService? blindExchange = null, Application.Risk.IAdminReportAlertRepository? reportAlerts = null, Application.Administration.IEngagementRepository? engagement = null, Application.Administration.IIdentityUnlockRepository? unlock = null)
    {
        _service = service;
        _conversations = conversations;
        _userStates = userStates;
        _moderation = moderation;
        _admin = admin;
        _analytics = analytics;
        _activity = activity;
        _nightSea = nightSea;
        _adminOptions = adminOptions?.Value ?? new AdminOptions();
        _stories = stories;
        _blindExchange = blindExchange;
        _reportAlerts = reportAlerts;
        _engagement = engagement;
        _unlock = unlock;
    }

    public bool CanHandle(CallbackQuery callbackQuery)
        => callbackQuery.Data == "noop"
        || callbackQuery.Data?.StartsWith("unlock.ask:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("unlock.ok:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("unlock.revoke:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("fav.save:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("fav.remove:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("fav.view:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("fav.page:", StringComparison.Ordinal) == true
        || callbackQuery.Data == "draft.publish"
        || callbackQuery.Data?.StartsWith("dp:", StringComparison.Ordinal) == true
        || callbackQuery.Data == "reply.send"
        || callbackQuery.Data == "reply.cancel"
        || callbackQuery.Data?.StartsWith("rs:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("rc:", StringComparison.Ordinal) == true
        || callbackQuery.Data == "night.age.confirm"
        || callbackQuery.Data?.StartsWith("night.age:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("timeline.open", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("timeline.page:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("todo.report:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("todo.block:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("bottle.report.todo:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("bottle.block.todo:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("bottle.report:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("br:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("story.continue:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("stories.page:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("story.view:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("story.read:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("story.report:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("sr:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("srr:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data is "story.submit" or "story.cancel"
        || callbackQuery.Data?.StartsWith("ss:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("sp:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("sv:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("sc:", StringComparison.Ordinal) == true
        || callbackQuery.Data is "blind.accept" or "blind.accept.v2" or "blind.cancel-wait"
        || callbackQuery.Data?.StartsWith("ba3:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("bw3:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("bxrp:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("bxrm:", StringComparison.Ordinal) == true
        || callbackQuery.Data?.StartsWith("bxrv:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("bxwd:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("bottle.block:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("bottle.like:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("thread.report.todo:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("todo.report.thread:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("todo.block.thread:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("thread.block.confirm:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("thread.block:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("user.block.permanent.confirm:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("ubp:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("message.report:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("mr:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("bottle.reply:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("thread.reply:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("bottle.delete:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("mybottles.page:", StringComparison.OrdinalIgnoreCase) == true
        || callbackQuery.Data?.StartsWith("mybottles.view:", StringComparison.OrdinalIgnoreCase) == true;

    public async Task HandleAsync(ITelegramBotClient bot, CallbackQuery callbackQuery, CancellationToken ct)
    {
        var data = callbackQuery.Data!;
        var userId = callbackQuery.From.Id;
        var chatId = callbackQuery.Message!.Chat.Id;


        try
        {
            if (data.StartsWith("unlock.ask:", StringComparison.Ordinal))
            {
                if (_unlock is null || !Guid.TryParse(data[11..], out var thread))
                    throw new InvalidOperationException("无效的会话编号。");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                await bot.SendMessage(chatId, "双方各发送至少两条匿名消息后，可自愿交换用户名。确认后，对方也确认时即可看到你的用户名。已交换的信息无法收回。",
                    replyMarkup: new global::Telegram.Bot.Types.ReplyMarkups.InlineKeyboardMarkup(new[]
                    {
                        new[] { global::Telegram.Bot.Types.ReplyMarkups.InlineKeyboardButton.WithCallbackData("确认交换", $"unlock.ok:{thread:D}") },
                        new[] { global::Telegram.Bot.Types.ReplyMarkups.InlineKeyboardButton.WithCallbackData("撤回我的同意", $"unlock.revoke:{thread:D}") }
                    }), cancellationToken: ct);
                return;
            }
            if (data.StartsWith("unlock.revoke:", StringComparison.Ordinal))
            {
                if (_unlock is null || !Guid.TryParse(data[14..], out var thread)) throw new InvalidOperationException("无效的会话编号。");
                await _unlock.RevokeUnlockConsentAsync(userId, thread, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已撤回同意", ct: ct);
                return;
            }
            if (data.StartsWith("unlock.ok:", StringComparison.Ordinal))
            {
                if (_unlock is null || !Guid.TryParse(data[10..], out var thread) || string.IsNullOrWhiteSpace(callbackQuery.From.Username))
                    throw new InvalidOperationException("请先设置 Telegram 用户名，再确认交换。");
                var result = await _unlock.ConsentToUnlockAsync(userId, thread, callbackQuery.From.Username, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                if (result.Ready && result.OtherUserId is { } other)
                {
                    string? currentUsername;
                    try { currentUsername = (await bot.GetChat(other, cancellationToken: ct)).Username; }
                    catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode is 400 or 403)
                    {
                        await bot.SendMessage(chatId, "暂时无法核实对方用户名，请稍后再试。", cancellationToken: ct);
                        return;
                    }
                    if (!string.Equals(currentUsername, result.OtherUsername, StringComparison.OrdinalIgnoreCase))
                    {
                        await _unlock.RevokeStaleUnlockConsentAsync(other, thread, result.OtherUsername!, ct);
                        await bot.SendMessage(chatId, "对方用户名已变更或不可核实，请等待对方重新确认。", cancellationToken: ct);
                        return;
                    }
                    if (!await _unlock.HasUnlockConsentAsync(userId, thread, callbackQuery.From.Username, ct) ||
                        !await _unlock.HasUnlockConsentAsync(other, thread, result.OtherUsername!, ct))
                    {
                        await bot.SendMessage(chatId, "交换同意已撤回，请重新确认。", cancellationToken: ct);
                        return;
                    }
                }
                await bot.SendMessage(chatId, result.Ready ? $"双方已同意。对方用户名：@{result.OtherUsername}" : "已同意，等待对方确认。对方确认后可再次点击确认查看用户名。", cancellationToken: ct);
                return;
            }
            if (data.StartsWith("fav.page:", StringComparison.Ordinal))
            {
                if (_engagement is null || !int.TryParse(data[9..], out var page)) throw new InvalidOperationException("无效页码。");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                await EngagementCommand.SendFavoritesAsync(bot, chatId, userId, page, _engagement, ct);
                return;
            }
            if (data.StartsWith("fav.view:", StringComparison.Ordinal))
            {
                if (!Guid.TryParse(data[9..], out var id) || _engagement is null ||
                    !await _engagement.IsFavoriteAsync(userId, id, ct))
                    throw new InvalidOperationException("收藏不存在或请从对应收藏页查看。");
                var bottle = await _service.GetFavoriteForViewingAsync(userId, id, ct)
                    ?? throw new InvalidOperationException("此瓶已不可查看。");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                if (bottle.ImageFileId is { } file)
                    await bot.SendPhoto(chatId, global::Telegram.Bot.Types.InputFile.FromFileId(file), caption: bottle.Content, cancellationToken: ct);
                else await bot.SendMessage(chatId, bottle.Content, cancellationToken: ct);
                return;
            }
            if (data.StartsWith("fav.save:", StringComparison.Ordinal) || data.StartsWith("fav.remove:", StringComparison.Ordinal))
            {
                var save = data.StartsWith("fav.save:", StringComparison.Ordinal);
                if (_engagement is null || !Guid.TryParse(data[(save ? 9 : 11)..], out var id))
                    throw new InvalidOperationException("无效的收藏操作。");
                if (save && await _service.GetFavoriteForViewingAsync(userId, id, ct) is null)
                    throw new InvalidOperationException("此瓶当前不可收藏。");
                var ok = await _engagement.SetFavoriteAsync(userId, id, save, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ok ? save ? "已收藏" : "已取消收藏" : "此瓶当前不可收藏", ct: ct);
                return;
            }
            if (data.StartsWith("bottle.report.todo:", StringComparison.OrdinalIgnoreCase)) data = "bottle.report:" + data["bottle.report.todo:".Length..];
            if (data.StartsWith("bottle.block.todo:", StringComparison.OrdinalIgnoreCase)) data = "bottle.block:" + data["bottle.block.todo:".Length..];
            if (data.StartsWith("user.block.permanent.confirm:", StringComparison.OrdinalIgnoreCase)) data = "ubp:" + data["user.block.permanent.confirm:".Length..];
            // ===== 通用 noop(无操作) =====
            if (data == "noop")
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                return;
            }

            if (data.StartsWith("stories.page:", StringComparison.Ordinal))
            {
                if (_stories is null || !int.TryParse(data["stories.page:".Length..], out var page))
                    throw new InvalidOperationException("无效的接龙页码。");
                await StoryList.SendAsync(bot, chatId, userId, page, _stories, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                return;
            }

            if (data == "night.age.confirm")
                throw new InvalidOperationException("旧年龄确认按钮已失效，请重新进入深夜海域。");
            if (data.StartsWith("night.age:", StringComparison.Ordinal))
            {
                if (_nightSea is null) throw new InvalidOperationException("深夜海域暂不可用。");
                if (!Guid.TryParse(data["night.age:".Length..], out var token) ||
                    !await _nightSea.ConfirmAgeChallengeAsync(userId, token, ct))
                    throw new InvalidOperationException("年龄确认已失效，请重新进入深夜海域。");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已记录年龄确认", ct: ct);
                await bot.SendMessage(chatId, "年龄确认已保存。深夜海域仅供已满 18 周岁的用户使用；这是自我声明，不能替代真实年龄核验。", replyMarkup: BotMenus.NightSeaMenu(), cancellationToken: ct);
                return;
            }

            if (data.StartsWith("bxrm:", StringComparison.Ordinal))
            {
                if (!Guid.TryParse(data[5..], out var reportId))
                    throw new InvalidOperationException("举报参数无效。");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                await bot.SendMessage(chatId, "请选择风险原因。提交后停止交换并清理平台待投递记录；已发送或正在发送的照片无法保证撤回。",
                    replyMarkup: TelegramButtons.BlindReport(reportId), cancellationToken: ct);
                return;
            }
            if (data.StartsWith("bxrp:", StringComparison.Ordinal))
            {
                var parts = data[5..].Split(':');
                if (_blindExchange is null || parts.Length != 2 || !Guid.TryParse(parts[1], out var id))
                    throw new InvalidOperationException("举报参数无效。");
                var reason = parts[0] switch { "c" => "consent", "m" => "minor", "o" => "other", _ => "" };
                await _blindExchange.ReportAsync(id, userId, reason, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "举报已记录", ct: ct);
                await bot.SendMessage(chatId, "已提交风险举报，管理员可根据交换编号处理。无需再次发送照片。", cancellationToken: ct);
                return;
            }

            if (data == "blind.cancel-wait")
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "此按钮已过期，请重新发送 /start。", ct: ct);
                return;
            }
            if (data.StartsWith("bw3:", StringComparison.Ordinal))
            {
                if (_blindExchange is null) throw new InvalidOperationException("盲盒交换服务暂不可用。");
                await _blindExchange.CancelWaitingConsentAsync(userId, data[4..], ct);
                await bot.SendMessage(chatId, "已撤回盲盒参加同意，不会再为你配对。", cancellationToken: ct);
                return;
            }
            if (data is "blind.accept" or "blind.accept.v2")
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "此确认已过期，请重新发送 /start。", ct: ct);
                return;
            }

            if (data.StartsWith("ba3:", StringComparison.Ordinal))
            {
                if (_blindExchange is null) throw new InvalidOperationException("盲盒交换服务暂不可用。");
                var exchangeId = await _blindExchange.AcceptInviteAsync(userId, true, data[4..], ct);
                if (exchangeId is null)
                {
                    await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已确认，等待另一位受邀用户", ct: ct);
                    await bot.SendMessage(chatId, "你已进入受邀名单，正在等待配对。此内测最多 50 人，不会公开展示照片。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                    return;
                }
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已配对", ct: ct);
                await bot.SendMessage(chatId, $"已配对。请发送本人照片，并在照片说明中填写 /blind_photo {exchangeId.Value:D}。照片将交管理员审核。", cancellationToken: ct);
                return;
            }

            if (data.StartsWith("bxrv:", StringComparison.OrdinalIgnoreCase) || data.StartsWith("bxwd:", StringComparison.OrdinalIgnoreCase))
            {
                if (_blindExchange is null) throw new InvalidOperationException("盲盒交换服务暂不可用。");
                if (!Guid.TryParse(data[5..], out var exchangeId)) throw new InvalidOperationException("无效的交换编号。");
                if (data.StartsWith("bxrv:", StringComparison.OrdinalIgnoreCase))
                {
                    await _blindExchange.ConfirmRevealAsync(userId, exchangeId, ct);
                    var session = await _blindExchange.GetCurrentAsync(userId, ct);
                    await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                    await bot.SendMessage(chatId, session?.Status == "Revealed"
                        ? "双方都已确认。请留意查看入口；撤回或过期后将无法继续访问。"
                        : "已记录你的确认。只有双方都确认后才开放查看。", cancellationToken: ct);
                }
                else
                {
                    await _blindExchange.WithdrawAsync(userId, exchangeId, ct);
                    await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "交换已退出，平台记录的照片 ID 已删除", ct: ct);
                    await bot.SendMessage(chatId, "你已退出本次交换。已发送到管理员审核聊天的副本无法由 Bot 撤回。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                }
                return;
            }

            if (data.StartsWith("story.report:", StringComparison.OrdinalIgnoreCase))
            {
                if (_stories is null || !Guid.TryParse(data["story.report:".Length..], out var id))
                    throw new InvalidOperationException("无效的接龙编号。");
                var count = await _stories.GetReportableSegmentCountAsync(userId, id, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                await bot.SendMessage(chatId, "选择需要举报的段落。", replyMarkup: TelegramButtons.StoryReportSegments(id, count), cancellationToken: ct);
                return;
            }

            if (data.StartsWith("sr:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = data.Split(':');
                if (_stories is null || parts.Length != 3 || !Guid.TryParse(parts[1], out var id) || !int.TryParse(parts[2], out var sequence) || sequence is < 1 or > 5)
                    throw new InvalidOperationException("无效的段落编号。");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                await bot.SendMessage(chatId, "请选择举报理由。", replyMarkup: TelegramButtons.StoryReportReasons(id, sequence), cancellationToken: ct);
                return;
            }

            if (data.StartsWith("srr:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = data.Split(':');
                if (_stories is null || parts.Length != 4 || !Guid.TryParse(parts[1], out var id) || !int.TryParse(parts[2], out var sequence))
                    throw new InvalidOperationException("无效的举报参数。");
                var added = await _stories.ReportSegmentAsync(userId, id, sequence, parts[3], ct, _adminOptions.AdminUserIds);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, added ? "举报已记录" : "举报重复或无权限", ct: ct);
                await bot.SendMessage(chatId, added ? "该接龙已暂停捞取，等待管理员审核。" : "未提交：举报重复或无权限。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            if (data.StartsWith("story.read:", StringComparison.OrdinalIgnoreCase))
            {
                if (_stories is null || !Guid.TryParse(data["story.read:".Length..], out var id))
                    throw new InvalidOperationException("无效的接龙编号。");
                var story = await _stories.GetPickedAsync(userId, id, ct);
                var content = StoryList.FormatStory(story, "当前接龙：");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                await bot.SendMessage(chatId, content, cancellationToken: ct);
                return;
            }

            if (data.StartsWith("story.continue:", StringComparison.OrdinalIgnoreCase))
            {
                if (_stories is null) throw new InvalidOperationException("接龙服务暂不可用。");
                if (!Guid.TryParse(data["story.continue:".Length..], out var storyBottleId)) throw new InvalidOperationException("无效的接龙编号。");
                await _stories.StartContinuationAsync(userId, storyBottleId, ct);
                var currentStory = await _stories.GetPickedAsync(userId, storyBottleId, ct);
                var storyState = await _userStates.GetAsync(userId, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "请输入续写内容", ct: ct);
                await bot.SendMessage(chatId, StoryList.FormatStory(currentStory, "续写前的当前故事："), cancellationToken: ct);
                await bot.SendMessage(chatId, "请输入或继续编辑这一段续写（最多 500 字），然后点击提交。每位用户对每条故事只能续写一次。",
                    replyMarkup: storyState.StoryDraftId is { } activeDraft ? TelegramButtons.StoryDraftActions(activeDraft) : null, cancellationToken: ct);
                return;
            }

            if (data.StartsWith("story.view:", StringComparison.OrdinalIgnoreCase))
            {
                if (_stories is null) throw new InvalidOperationException("接龙服务暂不可用。");
                if (!Guid.TryParse(data["story.view:".Length..], out var storyBottleId)) throw new InvalidOperationException("无效的接龙编号。");
                var story = await _stories.GetCompletedAsync(userId, storyBottleId, ct);
                var content = StoryList.FormatStory(story, "接龙故事完整记录：");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                await bot.SendMessage(chatId, content, replyMarkup: TelegramButtons.StoryCompletedActions(storyBottleId), cancellationToken: ct);
                return;
            }

            if (data is "story.submit" or "story.cancel")
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "旧按钮已失效，请重新打开接龙草稿。", ct: ct);
                return;
            }

            if (data.StartsWith("sp:", StringComparison.Ordinal))
            {
                if (_stories is null || !Guid.TryParse(data[3..], out var draftId)) throw new InvalidOperationException("无效的接龙草稿。");
                var story = await _stories.PreviewDraftAsync(userId, draftId, ct);
                var state = await _userStates.GetAsync(userId, ct);
                var content = "最新故事：\n\n" + string.Join("\n\n", story.Segments.Select(s => $"第 {s.Sequence} 段\n{s.Content}"));
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                await bot.SendMessage(chatId, content, cancellationToken: ct);
                await bot.SendMessage(chatId, $"你的保留草稿：\n{state.StoryDraft}\n确认后可按以上版本提交。", replyMarkup: story.IsClosed
                    ? null : TelegramButtons.StoryVersionConfirmation(draftId, story.Segments.Count), cancellationToken: ct);
                return;
            }

            if (data.StartsWith("sv:", StringComparison.Ordinal))
            {
                var parts = data.Split(':');
                if (_stories is null || parts.Length != 3 || !Guid.TryParse(parts[1], out var draftId) || !int.TryParse(parts[2], out var count))
                    throw new InvalidOperationException("无效的接龙版本。");
                await _stories.ConfirmDraftVersionAsync(userId, draftId, count, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已确认版本", ct: ct);
                await bot.SendMessage(chatId, "版本已确认，请检查草稿后提交。", replyMarkup: TelegramButtons.StoryDraftActions(draftId), cancellationToken: ct);
                return;
            }

            if (data.StartsWith("ss:", StringComparison.Ordinal))
            {
                if (_stories is null) throw new InvalidOperationException("接龙服务暂不可用。");
                if (!Guid.TryParse(data[3..], out var draftId)) throw new InvalidOperationException("无效的接龙按钮。");
                var story = await _stories.SubmitAsync(userId, ct, draftId);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, story.IsClosed ? "故事已完结" : "续写已加入", ct: ct);
                await bot.SendMessage(chatId, story.IsClosed
                    ? "第五段已加入，故事已完结。作者和参与者可通过私信通知查看完整故事。"
                    : $"续写已加入，目前共 {story.Segments.Count}/5 段。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            if (data.StartsWith("sc:", StringComparison.Ordinal))
            {
                if (_stories is null) throw new InvalidOperationException("接龙服务暂不可用。");
                if (!Guid.TryParse(data[3..], out var draftId)) throw new InvalidOperationException("无效的接龙按钮。");
                await _stories.CancelDraftAsync(userId, draftId, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已取消", ct: ct);
                await bot.SendMessage(chatId, "已取消本次续写。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            if (data.StartsWith("timeline.open", StringComparison.OrdinalIgnoreCase) || data.StartsWith("timeline.page:", StringComparison.OrdinalIgnoreCase))
            {
                var page = 1;
                if (data.StartsWith("timeline.page:", StringComparison.OrdinalIgnoreCase)
                    && (!int.TryParse(data["timeline.page:".Length..], out page) || page < 1)) page = 1;
                page = Application.Common.Paging.NormalizePage(page);
                if (_activity is null) throw new InvalidOperationException("轨迹服务暂不可用。");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                await TimelineList.SendAsync(bot, chatId, userId, page, _activity, ct);
                if (data.StartsWith("timeline.open", StringComparison.OrdinalIgnoreCase) && _analytics is not null)
                {
                    const string prefix = "timeline.open:engagement:";
                    const string replyPrefix = "timeline.open:conversation:";
                    var eventName = data.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        long.TryParse(data[prefix.Length..], out var notificationId) && notificationId > 0
                        ? $"timeline_n:{notificationId}"
                        : data.StartsWith(replyPrefix, StringComparison.OrdinalIgnoreCase) &&
                          Guid.TryParse(data[replyPrefix.Length..], out var messageId) && messageId != Guid.Empty
                            ? $"tr_n:{messageId:N}" : null;
                    if (eventName is not null)
                        await _analytics.RecordNotificationTimelineOpenAsync(userId, eventName, DateTimeOffset.UtcNow, ct);
                }
                return;
            }

            // ===== M3.2：进入匿名回复（从 bottleId）=====
            if (data.StartsWith("bottle.reply:", StringComparison.OrdinalIgnoreCase))
            {
                var idStr = data["bottle.reply:".Length..];
                if (!Guid.TryParse(idStr, out var bottleId))
                    throw new InvalidOperationException("无效的瓶子编号。");

                await _conversations.StartFromBottleAsync(userId, bottleId, ct);

                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "请输入回复内容", ct: ct);

                await bot.SendMessage(
                    chatId,
                    "请输入匿名回复内容（可多条）。输入完成后点“发送”，或点“取消”。",
                    cancellationToken: ct);

                return;
            }
            // Historical buttons cannot identify the current target safely.
            if (data.StartsWith("todo.report:", StringComparison.OrdinalIgnoreCase)
                || data.StartsWith("todo.block:", StringComparison.OrdinalIgnoreCase))
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "该入口已升级，请从具体瓶子或匿名消息上的举报按钮操作。", ct: ct);
                return;
            }
            if (data.StartsWith("todo.report.thread:", StringComparison.OrdinalIgnoreCase))
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "请使用具体匿名消息上的“举报消息”按钮，以便管理员审核准确内容。", ct: ct);
                return;
            }
            if (data.StartsWith("thread.report.todo:", StringComparison.OrdinalIgnoreCase))
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "请使用具体匿名消息上的“举报消息”按钮。", ct: ct);
                return;
            }

            // 2) 旧的“拉黑 thread”入口：兼容历史消息按钮（已升级）
            // Require a new confirmation instead of acting on a stale button.
            if (data.StartsWith("todo.block.thread:", StringComparison.OrdinalIgnoreCase))
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "该入口已升级，请使用消息里的“拉黑”按钮重新操作。", ct: ct);
                return;
            }
            // ===== M3.3：拉黑二次确认（thread 级）=====
            // 说明：Telegram 的 AnswerCallbackQuery(…, showAlert:true) 不能带按钮。
            // 所以这里通过“发送一条消息 + inline buttons”来实现二次确认。
            if (data.StartsWith("thread.block.confirm:", StringComparison.OrdinalIgnoreCase))
            {
                var idStr = data["thread.block.confirm:".Length..];
                if (!Guid.TryParse(idStr, out var threadId))
                    throw new InvalidOperationException("无效的会话编号。");

                await _conversations.GetOtherParticipantAsync(userId, threadId, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);

                await bot.SendMessage(
                    chatId,
                    "选择拉黑范围：仅屏蔽本会话，或永久拉黑此人。永久拉黑后，双方不能再互相捞取瓶子或发送会话回复。",
                    replyMarkup: TelegramButtons.ConfirmBlock(threadId),
                    cancellationToken: ct);

                return;
            }
            // ===== M3.3：执行“拉黑本会话”（thread 级屏蔽）=====
            // 约定：只拉黑“这一条会话 thread”（同一个人换新 thread 还能发）
            // 实现：把 threadId 记录到【当前用户】的 UserState.BlockedThreadIds 中。
            // 后续当【对方】尝试在同一个 threadId 里继续发送匿名回复时，我们会在 reply.send 里拦截并提示发送失败。
            if (data.StartsWith("thread.block:", StringComparison.OrdinalIgnoreCase))
            {
                var idStr = data["thread.block:".Length..];
                if (!Guid.TryParse(idStr, out var threadId))
                    throw new InvalidOperationException("无效的会话编号。");

                await _conversations.GetOtherParticipantAsync(userId, threadId, ct);
                await _userStates.AddBlockedThreadAsync(userId, threadId, ct);

                // 4) 交互反馈：弹出回调提示 + 再发一条确认消息
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已屏蔽本会话。", ct: ct);

                await bot.SendMessage(
                    chatId,
                    "已屏蔽本会话（仅对当前会话 thread 生效）。",
                    replyMarkup: BotMenus.MainMenu(),
                    cancellationToken: ct);

                return;
            }

            if (data.StartsWith("ubp:", StringComparison.OrdinalIgnoreCase))
            {
                var idStr = data["ubp:".Length..];
                if (!Guid.TryParse(idStr, out var threadId)) throw new InvalidOperationException("无效的会话编号。");
                var otherUserId = await _conversations.GetOtherParticipantAsync(userId, threadId, ct);
                await _moderation.BlockUserAsync(userId, otherUserId, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已永久拉黑", ct: ct);
                await bot.SendMessage(chatId, "已永久拉黑此人。你们将不再互相捞到对方的瓶子，也不能继续会话。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            if (data.StartsWith("message.report:", StringComparison.OrdinalIgnoreCase) && !data.StartsWith("message.report.reason:", StringComparison.OrdinalIgnoreCase))
            {
                if (!Guid.TryParse(data["message.report:".Length..], out var messageId)) throw new InvalidOperationException("无效的消息编号。");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "请选择原因", ct: ct);
                await bot.SendMessage(chatId, "举报这条匿名消息：", replyMarkup: TelegramButtons.MessageReportReasons(messageId), cancellationToken: ct);
                return;
            }
            if (data.StartsWith("mr:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = data["mr:".Length..].Split(':');
                if (parts.Length != 2 || !Guid.TryParse(parts[0], out var messageId)) throw new InvalidOperationException("举报参数无效。");
                await _admin.ReportConversationMessageAsync(userId, messageId, parts[1], ct, _adminOptions.AdminUserIds);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "举报已提交给管理员审核。", ct: ct);
                return;
            }

            // ===== M3.2：继续匿名回复（从 threadId）=====
            if (data.StartsWith("thread.reply:", StringComparison.OrdinalIgnoreCase))
            {
                var idStr = data["thread.reply:".Length..];
                if (!Guid.TryParse(idStr, out var threadId))
                    throw new InvalidOperationException("无效的会话编号。");

                await _conversations.StartFromThreadAsync(userId, threadId, ct);

                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "请输入回复内容", ct: ct);

                await bot.SendMessage(
                    chatId,
                    "请输入匿名回复内容（可多条）。输入完成后点“发送”，或点“取消”。",
                    cancellationToken: ct);

                return;
            }

            // ===== M3.2：发送匿名回复 =====
            if (data is "reply.send" or "reply.cancel")
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "旧按钮已失效，请重新输入回复获取按钮。", ct: ct);
                return;
            }

            if (data.StartsWith("rs:", StringComparison.Ordinal))
            {
                if (!Guid.TryParse(data[3..], out var expectedDraftId) || expectedDraftId == Guid.Empty) throw new InvalidOperationException("无效的回复按钮。");
                // Commit checks the draft and both participants in the repository transaction.
                await _conversations.CommitSendAsync(userId, ct, expectedDraftId);

                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已提交，正在投递", ct: ct);

                // 给自己确认一下，并把当前消息的按钮去掉（可选）
                await bot.SendMessage(chatId, "匿名回复已提交，Telegram 正在投递。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);

                if (callbackQuery.Message is not null)
                    await bot.EditMessageReplyMarkup(chatId, callbackQuery.Message.MessageId, replyMarkup: null, cancellationToken: ct);

                return;
            }

            // ===== M3.2：取消匿名回复 =====
            if (data.StartsWith("rc:", StringComparison.Ordinal))
            {
                if (!Guid.TryParse(data[3..], out var draftId) || draftId == Guid.Empty) throw new InvalidOperationException("无效的回复按钮。");
                await _conversations.CancelReplyAsync(userId, draftId, ct);

                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已取消", ct: ct);

                await bot.SendMessage(chatId, "已取消匿名回复。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);

                if (callbackQuery.Message is not null)
                    await bot.EditMessageReplyMarkup(chatId, callbackQuery.Message.MessageId, replyMarkup: null, cancellationToken: ct);

                return;
            }

            // ===== 你原来的逻辑：draft.publish =====
            if (data == "draft.publish")
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "旧发布按钮已失效，请重新编辑草稿。", ct: ct);
                return;
            }
            if (data.StartsWith("dp:", StringComparison.Ordinal))
            {
                if (!Guid.TryParse(data[3..], out var composeId) || composeId == Guid.Empty)
                    throw new InvalidOperationException("无效的草稿按钮。");
                try
                {
                    var (bottleId, bottleNo, quota) = await _service.PublishAsync(userId, ct, composeId);
                    var detail = await _service.GetMyBottleDetailAsync(userId, bottleId, ct);

                    await bot.SendMessage(
                        chatId,
                        $"已扔出一个瓶子：{bottleNo}\n当前可捞次数：{quota}",
                        replyMarkup: TelegramButtons.DeleteMyBottle(bottleId, detail.isStoryBottle),
                        cancellationToken: ct);

                    await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "已发布", ct: ct);
                    await bot.EditMessageReplyMarkup(chatId, callbackQuery.Message!.MessageId, replyMarkup: null, cancellationToken: ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (Bot.Telegram.TransientFailure.Is(ex)) { throw; }
                catch (InvalidOperationException ex)
                {
                    await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ex.Message, ct: ct);
                }

                return;
            }

            //M4.1 举报的实现

            if (data.StartsWith("bottle.like:", StringComparison.OrdinalIgnoreCase))
            {
                var idStr = data["bottle.like:".Length..];
                if (!Guid.TryParse(idStr, out var bottleId))
                    throw new InvalidOperationException("无效的瓶子编号。");
                var count = await _service.LikeBottleAsync(userId, bottleId, ct);
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, $"已点赞，当前 {count} 赞", ct: ct);
                return;
            }

            if (data.StartsWith("bottle.report:", StringComparison.OrdinalIgnoreCase))
            {
                var idStr = data["bottle.report:".Length..];
                if (!Guid.TryParse(idStr, out var bottleId))
                    throw new InvalidOperationException("无效的瓶子编号。");
                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, "请选择举报原因", ct: ct);
                await bot.SendMessage(chatId, "选择举报原因。涉及未成年人或暴力的举报会立即隔离并通知管理员。", replyMarkup: TelegramButtons.BottleReportReasons(bottleId), cancellationToken: ct);
                return;
            }

            if (data.StartsWith("br:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = data.Split(':', 3);
                if (parts.Length != 3 || !Guid.TryParse(parts[1], out var bottleId))
                    throw new InvalidOperationException("无效的举报编号。");
                var reason = parts[2];
                var reasonText = reason switch { "minor" => "未成年人相关", "violence" => "暴力或威胁", "harassment" => "骚扰或其他不当内容", "other" => "其他", _ => throw new InvalidOperationException("无效的举报理由。") };
                var (added, cnt, escalated) = await _moderation.ReportBottleAsync(userId, bottleId, ct, reason, _adminOptions.AdminUserIds);

                await CallbackAcknowledgement.TryAnswerAsync(bot,
                    callbackQuery.Id,
                    added ? "已收到举报" : "你已举报过这个瓶子（不重复计数）",
                    ct: ct);

                var serious = reason is "minor" or "violence";
                var hasAlertRecipients = _adminOptions.AdminUserIds.Any(id => id > 0);
                var reviewText = serious
                    ? hasAlertRecipients ? "瓶子已立即隔离并加入管理员紧急通知队列。" : "瓶子已立即隔离；管理员通知未配置，请通过其他渠道提醒管理员。"
                    : escalated ? "已升级为优先审核，封禁需管理员确认。" : "已进入管理员审核。";
                await bot.SendMessage(
                    chatId,
                    added ? $"举报已记录（{reasonText}），该瓶暂时停止被捞取。{reviewText}" : "你已举报过这个瓶子，本次未重复计数。",
                    replyMarkup: BotMenus.MainMenu(),
                    cancellationToken: ct);

                return;
            }

            //M4.1 拉黑作者

            if (data.StartsWith("bottle.block:", StringComparison.OrdinalIgnoreCase))
            {
                var idStr = data["bottle.block:".Length..];
                if (!Guid.TryParse(idStr, out var bottleId))
                    throw new InvalidOperationException("无效的瓶子编号。");

                var (added, _, _, _) = await _moderation.BlockBottleAuthorAsync(userId, bottleId, ct);

                await CallbackAcknowledgement.TryAnswerAsync(bot,
                    callbackQuery.Id,
                    added ? "已拉黑作者" : "你已拉黑过该作者（不重复计数）",
                    ct: ct);

                await bot.SendMessage(chatId, "已永久拉黑作者。你们将不能继续会话。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }








            // ===== 你原来的逻辑：bottle.delete =====
            if (data.StartsWith("bottle.delete:", StringComparison.OrdinalIgnoreCase))
            {
                var idStr = data["bottle.delete:".Length..];
                if (!Guid.TryParse(idStr, out var bottleId))
                    throw new InvalidOperationException("无效的瓶子编号。");

                var ok = await _service.DeleteMyBottleAsync(userId, bottleId, ct);

                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ok ? "已删除" : "删除失败（可能不是你的瓶子/或已删除）", ct: ct);
                await bot.EditMessageReplyMarkup(chatId, callbackQuery.Message!.MessageId, replyMarkup: null, cancellationToken: ct);
                return;
            }

            // ===== 你原来的逻辑：mybottles.page =====
            if (data.StartsWith("mybottles.page:", StringComparison.OrdinalIgnoreCase))
            {
                var pageStr = data["mybottles.page:".Length..];
                if (!int.TryParse(pageStr, out var page)) page = 1;
                if (page < 1) page = 1;
                page = Application.Common.Paging.NormalizePage(page);

                var (text, markup) = await MyBottleList.LoadAsync(userId, page, _service, ct);

                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);
                await bot.EditMessageText(
                    chatId,
                    callbackQuery.Message!.MessageId,
                    text,
                    replyMarkup: markup,
                    cancellationToken: ct);
                return;
            }

            // ===== 你原来的逻辑：mybottles.view =====
            if (data.StartsWith("mybottles.view:", StringComparison.OrdinalIgnoreCase))
            {
                var idStr = data["mybottles.view:".Length..];
                if (!Guid.TryParse(idStr, out var bottleId))
                    throw new InvalidOperationException("无效的瓶子编号。");

                var detail = await _service.GetMyBottleDetailAsync(userId, bottleId, ct);

                await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ct: ct);

                await bot.SendMessage(
                    chatId,
                    $"瓶子 {detail.bottleNo}\n\n{detail.content}\n\n被捞取次数：{detail.pickupCount}",
                    replyMarkup: TelegramButtons.DeleteMyBottle(bottleId, detail.isStoryBottle),
                    cancellationToken: ct);

                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (Bot.Telegram.TransientFailure.Is(ex)) { throw; }
        catch (InvalidOperationException ex)
        {
            if (!await CallbackAcknowledgement.TryAnswerAsync(bot, callbackQuery.Id, ex.Message, ct: ct))
                await bot.SendMessage(chatId, ex.Message, cancellationToken: ct);
        }
    }

}
