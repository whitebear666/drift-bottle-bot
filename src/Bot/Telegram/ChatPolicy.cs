using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Bot.Telegram;

public static class ChatPolicy
{
    public static bool IsPrivate(ChatType? chatType) => chatType == ChatType.Private;

    public static bool AllowsMessage(Message? message)
        => message is not null && message.From?.Id is > 0 && IsPrivate(message.Chat.Type) && message.Chat.Id == message.From.Id;

    public static bool AllowsCallback(CallbackQuery? query)
        => query is not null && query.From.Id > 0 && IsPrivate(query.Message?.Chat.Type) && query.Message!.Chat.Id == query.From.Id;
}
