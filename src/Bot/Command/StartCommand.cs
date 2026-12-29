using Application.Administration;
using Application.Users.Contracts;
using Application.Users;
using Bot.Telegram;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Bot.Commands;

public sealed class StartCommand : ITelegramCommand
{
    private const int StarterPickupQuota = 3;
    private readonly IProductAnalyticsRepository _analytics;
    private readonly Application.BlindExchange.BlindExchangeService? _blindExchange;
    private readonly IUserStateRepository? _states;
    private readonly IReferralRegistration? _referrals;

    public StartCommand(IProductAnalyticsRepository analytics, Application.BlindExchange.BlindExchangeService? blindExchange = null,
        IUserStateRepository? states = null)
    {
        _analytics = analytics;
        _blindExchange = blindExchange;
        _states = states ?? analytics as IUserStateRepository;
        _referrals = analytics as IReferralRegistration;
    }

    public bool CanHandle(Message message)
        => message.Text?.StartsWith("/start", StringComparison.OrdinalIgnoreCase) == true;

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var userId = message.From!.Id;
        var now = DateTimeOffset.UtcNow;
        var parts = (message.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        long? inviter = parts.Length == 2 && parts[1].StartsWith("ref_", StringComparison.Ordinal) && _referrals is not null
            ? await _referrals.ResolveReferralCodeAsync(parts[1][4..], ct) : null;
        var isNewUser = _referrals is null
            ? await _analytics.RegisterUserAsync(userId, now, StarterPickupQuota, ct)
            : await _referrals.RegisterWithReferralAsync(userId, inviter, now, StarterPickupQuota, ct);
        await _analytics.RecordEventAsync(userId, "start", null, DateTimeOffset.UtcNow, ct);
        await bot.SendMessage(
            chatId: message.Chat.Id,
            text: isNewUser
                ? "欢迎来到漂流瓶！已送你 3 次捞取机会，点“捞一个瓶子”就可以开始。"
                : "漂流瓶 Bot 已启动。请使用下方菜单操作。",
            replyMarkup: BotMenus.MainMenu(),
            cancellationToken: ct);
        if (_states is not null)
        {
            var state = await _states.GetAsync(userId, ct);
            var recovery = DraftRecovery(state);
            if (recovery is { } draft)
                await bot.SendMessage(message.Chat.Id, draft.Text, replyMarkup: draft.Actions, cancellationToken: ct);
        }
        if (_blindExchange?.IsModerator(userId) == true &&
            await _blindExchange.GetSafetySessionAsync(userId, ct) is { } formerSession)
        {
            await bot.SendMessage(message.Chat.Id, "你已有盲盒交换，可退出或举报；审核管理员不能继续参加。",
                replyMarkup: TelegramButtons.BlindSession(formerSession.Id, canReveal: false, canWithdraw: formerSession.CanWithdraw), cancellationToken: ct);
        }
        else if (_blindExchange?.IsModerator(userId) == true && await _blindExchange.HasWaitingInviteAsync(userId, ct))
        {
            await bot.SendMessage(message.Chat.Id, "审核管理员不能参加盲盒，你可撤回等待中的同意。",
                replyMarkup: await _blindExchange.GetInviteTokenAsync(userId, ct) is { } token ? TelegramButtons.BlindCancelWaiting(token) : null, cancellationToken: ct);
        }
        else if (_blindExchange?.Enabled == true && !_blindExchange.IsModerator(userId))
        {
            if (await _blindExchange.HasUnacceptedInviteAsync(userId, ct))
                await bot.SendMessage(message.Chat.Id,
                    "你收到盲盒交换邀请。内测限 50 人，仅允许本人照片，不接受第三方影像。照片会去除元数据并经管理员人工审核。请确认自己已满 18 周岁；年龄确认仅为自我声明。",
                    replyMarkup: await _blindExchange.GetInviteTokenAsync(userId, ct) is { } inviteToken ? TelegramButtons.BlindInvite(inviteToken) : null, cancellationToken: ct);
            else if (await _blindExchange.GetCurrentAsync(userId, ct) is { } session)
                await bot.SendMessage(message.Chat.Id, BlindStatusText(session),
                    replyMarkup: TelegramButtons.BlindSession(session.Id,
                        canReveal: (session.Status is "Ready" or "Revealing") && !session.OwnRevealConfirmed,
                        canWithdraw: session.CanWithdraw,
                        portalUrl: session.Status == "Revealed" ? _blindExchange.ParticipantPortalUrl(session.Id) : null), cancellationToken: ct);
            else if (await _blindExchange.HasWaitingInviteAsync(userId, ct))
                await bot.SendMessage(message.Chat.Id, "你已同意参加，正在等待符合条件的配对。可再次尝试配对，或撤回本次邀请。",
                    replyMarkup: await _blindExchange.GetInviteTokenAsync(userId, ct) is { } retryToken ? TelegramButtons.BlindRetry(retryToken) : null, cancellationToken: ct);
        }
        else if (_blindExchange is not null && await _blindExchange.GetSafetySessionAsync(userId, ct) is { } closedSession)
        {
            await bot.SendMessage(message.Chat.Id, "盲盒交换目前已关闭。你仍可退出已有交换或举报风险；不会提供新的揭晓操作。",
                replyMarkup: TelegramButtons.BlindSession(closedSession.Id, canReveal: false, canWithdraw: closedSession.CanWithdraw), cancellationToken: ct);
        }
        else if (_blindExchange is not null && await _blindExchange.HasWaitingInviteAsync(userId, ct))
        {
            await bot.SendMessage(message.Chat.Id, "盲盒交换已关闭，你仍可撤回等待中的参加同意。",
                replyMarkup: await _blindExchange.GetInviteTokenAsync(userId, ct) is { } token ? TelegramButtons.BlindCancelWaiting(token) : null, cancellationToken: ct);
        }
    }

    internal static (string Text, global::Telegram.Bot.Types.ReplyMarkups.InlineKeyboardMarkup? Actions)? DraftRecovery(UserState state)
    {
        if (state.IsComposing)
        {
            if (state.ComposeDraftId is not { } id || id == Guid.Empty)
                return ("旧发瓶草稿已失效，请使用 /cancel 取消后重新开始。", null);
            return (string.IsNullOrWhiteSpace(state.Draft)
                ? "发瓶草稿尚未填写，请继续发送文字，或使用 /cancel 取消。"
                : "已恢复发瓶草稿。可以继续输入，或点击发布；使用 /cancel 取消。",
                string.IsNullOrWhiteSpace(state.Draft) ? null : TelegramButtons.PublishDraft(id));
        }
        if (state.IsReplying)
            return ("已恢复匿名回复草稿。继续输入，或使用 /cancel 取消。",
                state.ReplyDraftId is { } reply && reply != Guid.Empty && !string.IsNullOrWhiteSpace(state.ReplyDraft)
                    ? TelegramButtons.ReplySendCancel(reply) : null);
        if (state.IsContinuingStory)
            return ("已恢复接龙草稿。继续输入，或使用 /cancel 取消。",
                state.StoryDraftId is { } story && story != Guid.Empty && !string.IsNullOrWhiteSpace(state.StoryDraft)
                    ? TelegramButtons.StoryDraftActions(story) : null);
        if (state.IsProvidingFeedback)
            return ("你正在填写反馈，请发送反馈内容或使用 /cancel 取消。", null);
        return null;
    }

    private static string BlindStatusText(Application.BlindExchange.BlindExchangeSession session)
        => session.Status switch
        {
            "WaitingPhotos" or "Review" when session.OwnPhotoStatus is null => $"盲盒交换已配对。如需提交本人照片，请在照片说明中填写 /blind_photo {session.Id:D} 后发送。照片将交管理员审核，双方确认前不会发送给对方。",
            "WaitingPhotos" or "Review" => "你的盲盒照片正在等待人工审核，或等待对方提交照片。",
            "Ready" or "Revealing" => session.OwnRevealConfirmed ? "你已确认揭晓，正在等待对方确认。" : "双方照片均已审核通过，可以选择是否确认揭晓。双方确认后才开放查看，撤回后将停止后续访问。",
            "Revealed" when session.PhotoDelivered => "双方已确认揭晓，请查看私聊中的查看入口。",
            "Revealed" => "双方已确认揭晓，查看入口通知可能延迟，请稍后查看私聊。",
            _ => "盲盒交换状态已更新。"
        };
}
