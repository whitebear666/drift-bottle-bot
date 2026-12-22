using Bot.Telegram;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Test;

public sealed class ChatPolicyTests
{
    [Theory]
    [InlineData(ChatType.Private, true)]
    [InlineData(ChatType.Group, false)]
    [InlineData(ChatType.Supergroup, false)]
    [InlineData(ChatType.Channel, false)]
    public void Only_private_chats_are_allowed(ChatType chatType, bool expected)
    {
        Assert.Equal(expected, ChatPolicy.IsPrivate(chatType));
    }

    [Fact]
    public void Missing_chat_type_is_not_allowed()
    {
        Assert.False(ChatPolicy.IsPrivate(null));
    }

    [Theory]
    [InlineData(ChatType.Private, true)]
    [InlineData(ChatType.Group, false)]
    [InlineData(ChatType.Supergroup, false)]
    [InlineData(ChatType.Channel, false)]
    public void Message_dispatch_requires_a_private_chat_and_a_user(ChatType chatType, bool expected)
    {
        var message = new Message
        {
            Chat = new Chat { Id = chatType == ChatType.Private ? 10 : -10, Type = chatType },
            From = new User { Id = 20, FirstName = "test" }
        };

        Assert.Equal(expected, ChatPolicy.AllowsMessage(message));
    }

    [Fact]
    public void Message_without_sender_is_not_dispatched()
    {
        var message = new Message { Chat = new Chat { Id = 10, Type = ChatType.Private } };

        Assert.False(ChatPolicy.AllowsMessage(message));
    }

    [Theory]
    [InlineData(ChatType.Private, true)]
    [InlineData(ChatType.Group, false)]
    [InlineData(ChatType.Supergroup, false)]
    [InlineData(ChatType.Channel, false)]
    public void Callback_dispatch_requires_a_private_message(ChatType chatType, bool expected)
    {
        var query = new CallbackQuery
        {
            Id = "callback",
            From = new User { Id = 20, FirstName = "test" },
            Message = new Message { Chat = new Chat { Id = chatType == ChatType.Private ? 10 : -10, Type = chatType } }
        };

        Assert.Equal(expected, ChatPolicy.AllowsCallback(query));
    }

    [Fact]
    public void Inline_callback_without_chat_message_is_not_dispatched()
    {
        var query = new CallbackQuery { Id = "inline", From = new User { Id = 20, FirstName = "test" } };

        Assert.False(ChatPolicy.AllowsCallback(query));
    }
}
