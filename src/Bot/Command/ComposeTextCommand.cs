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

    public ComposeTextCommand(BottleService service, ConversationService conversations, IUserStateRepository userStates, AdminService admin, IOptions<AdminOptions> adminOptions, IUserRateLimitRepository rateLimits)
    {
        _service = service;
        _conversations = conversations;
        _userStates = userStates;
        _admin = admin;
        _adminOptions = adminOptions.Value;
        _rateLimits = rateLimits;
    }

    public bool CanHandle(Message message)
    {
        if (string.IsNullOrWhiteSpace(message.Text)) return false;
        if (message.Text.StartsWith("/") && message.Text != "/cancel") return false;

        // 菜单按钮文本不在这里处理
        if (message.Text is BotMenus.StartCompose or BotMenus.Publish or BotMenus.Pickup or BotMenus.MyBottles or BotMenus.Feedback)
            return false;

        return true;
    }

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var chatId = message.Chat.Id;
        var userId = message.From!.Id;

        try
        {
            var state = await _userStates.GetAsync(userId, ct);

            if (message.Text == "/cancel" && state.IsProvidingFeedback)
            {
                state.IsProvidingFeedback = false;
                await _userStates.SaveAsync(state, ct);
                await bot.SendMessage(chatId, "已取消反馈。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }
            if (message.Text == "/cancel")
            {
                await bot.SendMessage(chatId, "当前没有待取消的反馈。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            if (state.IsProvidingFeedback)
            {
                var feedbackId = await _admin.SubmitFeedbackAsync(userId, "建议", message.Text!, ct);
                state.IsProvidingFeedback = false;
                await _userStates.SaveAsync(state, ct);
                foreach (var adminId in _adminOptions.AdminUserIds.Distinct())
                {
                    try
                    {
                        if (await _rateLimits.TryAcquireAsync(adminId, "feedback-admin-notification", DateTimeOffset.UtcNow, 1, TimeSpan.FromMinutes(1), ct))
                            await bot.SendMessage(adminId, $"后台收到新的用户反馈 #{feedbackId}\n用户 ID：{userId}\n请在管理后台查看反馈队列。", cancellationToken: ct);
                    }
                    catch { }
                }
                await bot.SendMessage(chatId, "反馈已收到，感谢你的建议！", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            // 回复模式：写入匿名回复草稿
            if (state.IsReplying)
            {
                await _conversations.AppendDraftAsync(userId, message.Text!, ct);

                await bot.SendMessage(
                    chatId,
                    "已添加到匿名回复草稿。继续输入，或点击下方按钮“发送/取消”。",
                    replyMarkup: TelegramButtons.ReplySendCancel(),
                    cancellationToken: ct);

                return;
            }

            // 普通模式：写入瓶子草稿
            await _service.AppendDraftAsync(userId, message.Text!, ct);

            await bot.SendMessage(
                chatId,
                "已添加到草稿。继续输入，或点击下方按钮“结束编辑并发布瓶子”。",
                replyMarkup: TelegramButtons.PublishDraft(),
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            await bot.SendMessage(chatId, ex.Message, replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
        }
    }
}
