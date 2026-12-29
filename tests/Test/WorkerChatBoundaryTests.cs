using Application.Common;
using Bot;
using Bot.Commands;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Test;

public sealed class WorkerChatBoundaryTests
{
    [Fact]
    public async Task Mismatched_private_chat_never_reaches_business_handlers()
    {
        var messageCommand = new MessageCommandStub();
        var callbackCommand = new CallbackCommandStub();
        var rateLimits = new RateLimitStub();
        var (worker, telegram) = CreateWorker(messageCommand, callbackCommand, rateLimits);
        var message = new Message
        {
            Chat = new Chat { Id = 30, Type = ChatType.Private },
            From = new User { Id = 20 }, Text = "private"
        };
        var query = new CallbackQuery { Id = "mismatch", From = new User { Id = 20 }, Message = message, Data = "admin.home" };
        var bot = (ITelegramBotClient)(object)telegram;
        await worker.HandleUpdateAsync(bot, new Update { Message = message }, CancellationToken.None);
        await worker.HandleUpdateAsync(bot, new Update { CallbackQuery = query }, CancellationToken.None);
        Assert.Equal(0, messageCommand.CanHandleCalls);
        Assert.Equal(0, callbackCommand.CanHandleCalls);
        Assert.Equal(0, rateLimits.Calls);
        Assert.Equal(new[] { "SendRequest" }, telegram.Calls.Select(call => call.Method));
    }

    [Theory]
    [InlineData(ChatType.Group)]
    [InlineData(ChatType.Supergroup)]
    [InlineData(ChatType.Channel)]
    public async Task Non_private_message_never_reaches_commands_or_rate_limits(ChatType chatType)
    {
        var messageCommand = new MessageCommandStub();
        var callbackCommand = new CallbackCommandStub();
        var rateLimits = new RateLimitStub();
        var logger = new CaptureLogger<Worker>();
        var (worker, _) = CreateWorker(messageCommand, callbackCommand, rateLimits, logger);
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
        Assert.DoesNotContain("-10", string.Join(" ", logger.Messages), StringComparison.Ordinal);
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
        Assert.Equal(new[] { "SendRequest" }, telegram.Calls.Select(x => x.Method));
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

    [Fact]
    public async Task Unknown_private_text_is_not_echoed_back()
    {
        var (worker, telegram) = CreateWorker(new MessageCommandStub(matches: false), new CallbackCommandStub(), new RateLimitStub());
        var message = new Message { Chat = new Chat { Id = 20, Type = ChatType.Private }, From = new User { Id = 20 }, Text = "private text" };

        await worker.HandleUpdateAsync((ITelegramBotClient)(object)telegram, new Update { Message = message }, CancellationToken.None);

        var payload = Assert.Single(telegram.Calls).Arguments[0]!;
        var text = payload.GetType().GetProperties().Select(property => property.GetValue(payload)?.ToString()).FirstOrDefault(value => value?.Contains("发送 /start 查看菜单", StringComparison.Ordinal) == true);
        Assert.NotNull(text);
        Assert.DoesNotContain("private text", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_private_callback_is_acknowledged_as_expired()
    {
        var (worker, telegram) = CreateWorker(new MessageCommandStub(), new CallbackCommandStub(matches: false), new RateLimitStub());
        var query = new CallbackQuery { Id = "stale", From = new User { Id = 20 }, Message = new Message { Chat = new Chat { Id = 20, Type = ChatType.Private } }, Data = "old.button" };

        await worker.HandleUpdateAsync((ITelegramBotClient)(object)telegram, new Update { CallbackQuery = query }, CancellationToken.None);

        var request = Assert.Single(telegram.Calls).Arguments[0]!;
        Assert.Equal("此操作已失效，请回到菜单重新操作。", request.GetType().GetProperty("Text")?.GetValue(request));
    }

    [Theory]
    [InlineData("br:11111111-1111-1111-1111-111111111111:minor", true, "urgent-report")]
    [InlineData("bottle.report:11111111-1111-1111-1111-111111111111", true, "report-navigation")]
    [InlineData("br:not-a-guid:minor", false, "reports")]
    [InlineData("bottle.like:11111111-1111-1111-1111-111111111111", false, "likes")]
    public async Task Safety_callbacks_bypass_only_the_general_update_limit(string data, bool admitted, string action)
    {
        var callback = new CallbackCommandStub();
        var limits = new RateLimitStub(blockUpdates: true);
        var (worker, telegram) = CreateWorker(new MessageCommandStub(), callback, limits);
        var query = new CallbackQuery
        {
            Id = "safety", From = new User { Id = 20 }, Data = data,
            Message = new Message { Chat = new Chat { Id = 20, Type = ChatType.Private } }
        };

        await worker.HandleUpdateAsync((ITelegramBotClient)(object)telegram,
            new Update { Id = 100, CallbackQuery = query }, CancellationToken.None);

        Assert.Equal(admitted ? 1 : 0, callback.HandleCalls);
        Assert.Equal(admitted ? new[] { action } : new[] { action, "updates" }, limits.Actions);
    }

    [Fact]
    public async Task Urgent_callback_still_obeys_its_own_limit_and_private_boundary()
    {
        var callback = new CallbackCommandStub();
        var limits = new RateLimitStub(blockUpdates: true, blockUrgent: true);
        var (worker, telegram) = CreateWorker(new MessageCommandStub(), callback, limits);
        var query = new CallbackQuery
        {
            Id = "urgent", From = new User { Id = 20 },
            Data = "br:11111111-1111-1111-1111-111111111111:violence",
            Message = new Message { Chat = new Chat { Id = 20, Type = ChatType.Private } }
        };
        await worker.HandleUpdateAsync((ITelegramBotClient)(object)telegram,
            new Update { Id = 101, CallbackQuery = query }, CancellationToken.None);
        query.Message = new Message { Chat = new Chat { Id = -10, Type = ChatType.Group } };
        await worker.HandleUpdateAsync((ITelegramBotClient)(object)telegram,
            new Update { Id = 102, CallbackQuery = query }, CancellationToken.None);
        Assert.Equal(0, callback.HandleCalls);
        Assert.Equal(new[] { "urgent-report" }, limits.Actions);
    }

    private static (Worker Worker, TelegramClientStub Telegram) CreateWorker(
        MessageCommandStub messageCommand,
        CallbackCommandStub callbackCommand,
        RateLimitStub rateLimits,
        ILogger<Worker>? logger = null)
    {
        var telegram = DispatchProxy.Create<ITelegramBotClient, TelegramClientStub>();
        var worker = new Worker(
            logger ?? NullLogger<Worker>.Instance,
            new ConfigurationManager(),
            [messageCommand],
            [callbackCommand],
            rateLimits,
            telegram);
        return (worker, (TelegramClientStub)(object)telegram);
    }

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class MessageCommandStub : ITelegramCommand
    {
        public int CanHandleCalls { get; private set; }
        public int HandleCalls { get; private set; }
        private readonly bool _matches;
        public MessageCommandStub(bool matches = true) => _matches = matches;
        public bool CanHandle(Message message) { CanHandleCalls++; return _matches; }
        public Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct) { HandleCalls++; return Task.CompletedTask; }
    }

    private sealed class CallbackCommandStub : ITelegramCallbackCommand
    {
        public int CanHandleCalls { get; private set; }
        public int HandleCalls { get; private set; }
        private readonly bool _matches;
        public CallbackCommandStub(bool matches = true) => _matches = matches;
        public bool CanHandle(CallbackQuery callbackQuery) { CanHandleCalls++; return _matches; }
        public Task HandleAsync(ITelegramBotClient bot, CallbackQuery callbackQuery, CancellationToken ct) { HandleCalls++; return Task.CompletedTask; }
    }

    private sealed class RateLimitStub : IUserRateLimitRepository
    {
        public int Calls { get; private set; }
        public List<string> Actions { get; } = [];
        private readonly bool _blockUpdates;
        private readonly bool _blockUrgent;
        public RateLimitStub(bool blockUpdates = false, bool blockUrgent = false)
        {
            _blockUpdates = blockUpdates;
            _blockUrgent = blockUrgent;
        }
        public Task<bool> TryAcquireAsync(long userId, string action, DateTimeOffset nowUtc, int limit, TimeSpan window, CancellationToken ct)
        {
            Calls++;
            Actions.Add(action);
            return Task.FromResult(!(_blockUpdates && action == "updates") && !(_blockUrgent && action == "urgent-report"));
        }
    }

    public class TelegramClientStub : DispatchProxy
    {
        public List<(string Method, object?[] Arguments)> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add((targetMethod?.Name ?? "unknown", args ?? []));
            if (targetMethod?.ReturnType == typeof(Task)) return Task.CompletedTask;
            if (targetMethod?.ReturnType == typeof(Task<bool>)) return Task.FromResult(true);
            if (targetMethod?.ReturnType == typeof(Task<Message>)) return Task.FromResult(new Message());
            return null;
        }
    }
}
