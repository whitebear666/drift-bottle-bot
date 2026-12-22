using Application.Common;
using Bot;
using Bot.Commands;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Test;

public sealed class WorkerChatBoundaryTests
{
    [Theory]
    [InlineData(ChatType.Group)]
    [InlineData(ChatType.Supergroup)]
    [InlineData(ChatType.Channel)]
    public async Task Non_private_message_never_reaches_commands_or_rate_limits(ChatType chatType)
    {
        var messageCommand = new MessageCommandStub();
        var callbackCommand = new CallbackCommandStub();
        var rateLimits = new RateLimitStub();
        var (worker, _) = CreateWorker(messageCommand, callbackCommand, rateLimits);
        var message = new Message
        {
            Chat = new Chat { Id = -10, Type = chatType },
            From = new User { Id = 20, FirstName = "test" },
            Text = "捞一个瓶子"
        };

        await worker.HandleUpdateAsync(null!, new Update { Message = message }, CancellationToken.None);

        Assert.Equal(0, messageCommand.CanHandleCalls);
        Assert.Equal(0, messageCommand.HandleCalls);
        Assert.Equal(0, rateLimits.Calls);
    }

    [Fact]
    public async Task Non_private_callback_only_acknowledges_telegram_and_never_reaches_business_handler()
    {
        var messageCommand = new MessageCommandStub();
        var callbackCommand = new CallbackCommandStub();
        var rateLimits = new RateLimitStub();
        var (worker, telegram) = CreateWorker(messageCommand, callbackCommand, rateLimits);
        var query = new CallbackQuery
        {
            Id = "group-callback",
            From = new User { Id = 20, FirstName = "test" },
            Message = new Message { Chat = new Chat { Id = -10, Type = ChatType.Group } },
            Data = "bottle.pickup"
        };

        await worker.HandleUpdateAsync((ITelegramBotClient)(object)telegram, new Update { CallbackQuery = query }, CancellationToken.None);

        Assert.Equal(0, callbackCommand.CanHandleCalls);
        Assert.Equal(0, callbackCommand.HandleCalls);
        Assert.Equal(0, rateLimits.Calls);
        Assert.Equal(new[] { "SendRequest" }, telegram.Calls);
    }

    [Fact]
    public async Task Private_message_reaches_registered_command()
    {
        var messageCommand = new MessageCommandStub();
        var rateLimits = new RateLimitStub();
        var (worker, telegram) = CreateWorker(messageCommand, new CallbackCommandStub(), rateLimits);
        var message = new Message
        {
            Chat = new Chat { Id = 20, Type = ChatType.Private },
            From = new User { Id = 20, FirstName = "test" },
            Text = "捞一个瓶子"
        };

        await worker.HandleUpdateAsync((ITelegramBotClient)(object)telegram, new Update { Message = message }, CancellationToken.None);

        Assert.Equal(1, messageCommand.CanHandleCalls);
        Assert.Equal(1, messageCommand.HandleCalls);
        Assert.Equal(1, rateLimits.Calls);
    }

    private static (Worker Worker, TelegramClientStub Telegram) CreateWorker(
        MessageCommandStub messageCommand,
        CallbackCommandStub callbackCommand,
        RateLimitStub rateLimits)
    {
        var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
        var worker = new Worker(
            NullLogger<Worker>.Instance,
            new ConfigurationManager(),
            [messageCommand],
            [callbackCommand],
            rateLimits,
            telegram);
        return (worker, (TelegramClientStub)(object)telegram);
    }

    private sealed class MessageCommandStub : ITelegramCommand
    {
        public int CanHandleCalls { get; private set; }
        public int HandleCalls { get; private set; }
        public bool CanHandle(Message message) { CanHandleCalls++; return true; }
        public Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct) { HandleCalls++; return Task.CompletedTask; }
    }

    private sealed class CallbackCommandStub : ITelegramCallbackCommand
    {
        public int CanHandleCalls { get; private set; }
        public int HandleCalls { get; private set; }
        public bool CanHandle(CallbackQuery callbackQuery) { CanHandleCalls++; return true; }
        public Task HandleAsync(ITelegramBotClient bot, CallbackQuery callbackQuery, CancellationToken ct) { HandleCalls++; return Task.CompletedTask; }
    }

    private sealed class RateLimitStub : IUserRateLimitRepository
    {
        public int Calls { get; private set; }
        public Task<bool> TryAcquireAsync(long userId, string action, DateTimeOffset nowUtc, int limit, TimeSpan window, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(true);
        }
    }

    public class TelegramClientStub : DispatchProxy
    {
        public List<string> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod?.Name ?? "unknown");
            if (targetMethod?.ReturnType == typeof(Task)) return Task.CompletedTask;
            return null;
        }
    }
}
