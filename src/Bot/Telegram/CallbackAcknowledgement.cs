using Telegram.Bot;
using Telegram.Bot.Exceptions;

namespace Bot.Telegram;

internal static class CallbackAcknowledgement
{
    public static async Task<bool> TryAnswerAsync(ITelegramBotClient bot, string id, string? text = null,
        bool showAlert = false, CancellationToken ct = default)
    {
        try
        {
            await bot.AnswerCallbackQuery(id, text, showAlert: showAlert, cancellationToken: ct);
            return true;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 400 &&
            (ex.Message.Contains("query is too old", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("query ID is invalid", StringComparison.OrdinalIgnoreCase)))
        {
            // Telegram has already expired this acknowledgement; the action can still proceed.
            return false;
        }
    }
}
