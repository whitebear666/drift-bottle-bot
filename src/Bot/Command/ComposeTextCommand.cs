using Application.Bottles;
using Application.Conversations;
using Application.Administration;
using Application.Common;
using Application.Users.Contracts;
using Bot.Moderation;
using Microsoft.Extensions.Options;
using Bot.Telegram;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Bot.Commands;

public sealed class ComposeTextCommand : ITelegramCommand
{
    private readonly BottleService _service;
    private readonly ConversationService _conversations;
    private readonly IUserStateRepository _userStates;
    private readonly AdminService _admin;
    private readonly AdminOptions _adminOptions;
    private readonly IUserRateLimitRepository _rateLimits;
    private readonly Application.Stories.StoryService? _stories;

    public ComposeTextCommand(BottleService service, ConversationService conversations, IUserStateRepository userStates, AdminService admin, IOptions<AdminOptions> adminOptions, IUserRateLimitRepository rateLimits, Application.Stories.StoryService? stories = null)
    {
        _service = service;
        _conversations = conversations;
        _userStates = userStates;
        _admin = admin;
        _adminOptions = adminOptions.Value;
        _rateLimits = rateLimits;
        _stories = stories;
    }

    public bool CanHandle(Message message)
    {
        if (string.IsNullOrWhiteSpace(message.Text)) return false;
        if (message.Text.StartsWith("/") && message.Text != "/cancel") return false;

        // 菜单按钮文本不在这里处理
        if (BotMenus.IsMenuText(message.Text))
            return false;

        return true;
    }

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var chatId = message.Chat.Id;
        var userId = message.From!.Id;

        try
        {
            if (message.Text != "/cancel" && await _userStates.HasProcessedTextAsync(userId, message.MessageId, ct))
            {
                await bot.SendMessage(chatId, "这条消息已处理。", cancellationToken: ct);
                return;
            }
            var state = await _userStates.GetAsync(userId, ct);

            if (message.Text == "/cancel" && state.IsProvidingFeedback)
            {
                if (!await _userStates.CancelFeedbackAsync(userId, state.FeedbackDraftId ?? Guid.Empty, ct))
                    throw new InvalidOperationException("反馈草稿已变化，请重新打开后再取消。");
                await bot.SendMessage(chatId, "已取消反馈。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }
            if (message.Text == "/cancel")
            {
                if (state.IsContinuingStory && _stories is not null)
                    await _stories.CancelAsync(userId, ct);
                else if (state.IsReplying)
                    await _conversations.CancelAsync(userId, ct);
                else if (state.IsComposing)
                {
                    if (!await _userStates.CancelComposeAsync(userId, state.ComposeDraftId ?? Guid.Empty, ct))
                        throw new InvalidOperationException("草稿已变化，请重新打开后再取消。");
                }
                else
                {
                    await bot.SendMessage(chatId, "当前没有待取消的操作。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                    return;
                }
                await bot.SendMessage(chatId, "已取消当前编辑。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            if (state.IsProvidingFeedback)
            {
                await _admin.SubmitFeedbackDraftAsync(userId, message.Text!, message.MessageId, ct, _adminOptions.AdminUserIds);
                await bot.SendMessage(chatId, "反馈已收到，感谢你的建议！", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            if (state.IsContinuingStory)
            {
                if (_stories is null) throw new InvalidOperationException("接龙服务暂不可用。");
                await _stories.AppendDraftAsync(userId, message.Text!, ct, message.MessageId);
                await bot.SendMessage(chatId, "已加入接龙草稿（单段最多 500 字）。可以继续输入，或提交/取消。", replyMarkup: TelegramButtons.StoryDraftActions(state.StoryDraftId ?? throw new InvalidOperationException("请重新开始续写。")), cancellationToken: ct);
                return;
            }

            // 回复模式：写入匿名回复草稿
            if (state.IsReplying)
            {
                await _conversations.AppendDraftAsync(userId, message.Text!, ct, message.MessageId);

                await bot.SendMessage(
                    chatId,
                    "已添加到匿名回复草稿。继续输入，或点击下方按钮“发送/取消”。",
                    replyMarkup: TelegramButtons.ReplySendCancel(state.ReplyDraftId ?? throw new InvalidOperationException("旧回复草稿已失效，请取消后重新开始回复。")),
                    cancellationToken: ct);

                return;
            }

            // 普通模式：写入瓶子草稿
            if (!state.IsComposing || state.ComposeDraftId is null)
                throw new InvalidOperationException("请先取消旧草稿，再重新开始编辑。");
            await _service.AppendDraftAsync(userId, message.Text!, ct, message.MessageId);

            await bot.SendMessage(
                chatId,
                "已添加到草稿。继续输入，或点击下方按钮“结束编辑并发布瓶子”。",
                replyMarkup: TelegramButtons.PublishDraft(state.ComposeDraftId.Value),
                cancellationToken: ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (TransientFailure.Is(ex)) { throw; }
        catch (InvalidOperationException ex)
        {
            await bot.SendMessage(chatId, ex.Message, replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
        }
    }
}
