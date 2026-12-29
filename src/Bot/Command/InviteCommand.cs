using Telegram.Bot;
using Telegram.Bot.Types;
using Application.Administration;

namespace Bot.Commands;

public sealed class InviteCommand(IReferralRegistration referrals) : ITelegramCommand
{
    public bool CanHandle(Message message) => string.Equals(message.Text?.Trim(), "/invite", StringComparison.OrdinalIgnoreCase);

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var me = await bot.GetMe(ct);
        var code = await referrals.GetOrCreateReferralCodeAsync(message.From!.Id, ct);
        var link = $"https://t.me/{me.Username}?start=ref_{code}";
        await bot.SendMessage(message.Chat.Id, $"邀请链接：\n{link}\n新用户通过链接首次注册后，你们各得 3 次捞取机会。", cancellationToken: ct);
    }
}
