using System.Reflection;
using System.Net;
using System.Text;
using System.Text.Json;
using Bot;
using Bot.Commands;
using Telegram.Bot;
using Telegram.Bot.Types;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Application.Common;

namespace Test;

public sealed class WorkerPollingTests
{
    [Fact]
    public async Task Authorized_skip_resets_update_failure_backoff()
    {
        var bot = DispatchProxy.Create<ITelegramBotClient, RecoveryTelegramStub>();
        ((RecoveryTelegramStub)(object)bot).Updates = [UpdateMessage(42)];
        var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationBuilder().Build(),
            [], [], new NoLimit(), bot, recovery: new RecoveryStub());
        await worker.InitializeTelegramWithRetryAsync(CancellationToken.None, TimeSpan.Zero);
        var failures = typeof(Worker).GetField("_updateFailures", BindingFlags.Instance | BindingFlags.NonPublic)!;
        failures.SetValue(worker, 4);
        Assert.Equal(43, await worker.PollOnceAsync(null, CancellationToken.None));
        Assert.Equal(0, failures.GetValue(worker));
    }

    [Fact]
    public async Task Only_authorized_update_for_this_bot_is_skipped_and_polling_continues()
    {
        var bot = DispatchProxy.Create<ITelegramBotClient, RecoveryTelegramStub>();
        var command = new RecordingCommand();
        var recovery = new RecoveryStub();
        var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationBuilder().Build(),
            [command], [], new NoLimit(), bot, recovery: recovery);
        await worker.InitializeTelegramWithRetryAsync(CancellationToken.None, TimeSpan.Zero);
        Assert.Equal(44, await worker.PollOnceAsync(null, CancellationToken.None));
        Assert.Equal(new[] { "41", "43" }, command.Seen);
        Assert.Equal((1L, 42), recovery.Applied);
    }

    private sealed class RecordingCommand : ITelegramCommand
    {
        public List<string> Seen { get; } = [];
        public bool CanHandle(Message message) => true;
        public Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
        {
            Seen.Add(message.Text!);
            return Task.CompletedTask;
        }
    }

    private sealed class RecoveryStub : IBotUpdateRecoveryRepository
    {
        public (long, int) Applied { get; private set; }
        public Task<bool> AuthorizeSkipAsync(long botId, int updateId, string operatorName, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> TryApplySkipAsync(long botId, int updateId, CancellationToken ct)
        {
            if (botId != 1 || updateId != 42) return Task.FromResult(false);
            Applied = (botId, updateId);
            return Task.FromResult(true);
        }
    }

    public class RecoveryTelegramStub : DispatchProxy
    {
        public Update[] Updates { get; set; } = [UpdateMessage(41), UpdateMessage(42), UpdateMessage(43)];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.ReturnType == typeof(Task<User>)) return Task.FromResult(new User { Id = 1, FirstName = "bot" });
            if (method?.Name == "SendRequest" && method.ReturnType == typeof(Task<bool>)) return Task.FromResult(true);
            if (method?.ReturnType == typeof(Task<Update[]>)) return Task.FromResult(Updates);
            throw new NotSupportedException(method?.Name);
        }
    }

    [Fact]
    public async Task Telegram_http_protocol_preserves_backlog_and_advances_poll_offset()
    {
        using var transport = new TelegramHttpStub();
        using var http = new HttpClient(transport);
        var bot = new TelegramBotClient("123456:local_test_token", http);
        var status = new BotRuntimeStatus();
        var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationBuilder().Build(),
            [], [], new NoLimit(), bot, status);
        await worker.InitializeTelegramWithRetryAsync(CancellationToken.None, TimeSpan.Zero);
        status.MarkPollingStarted();
        var offset = await worker.PollOnceAsync(null, CancellationToken.None);
        Assert.Equal(43, offset);
        Assert.True(status.GetSnapshot().Ready);
        Assert.Equal(43, await worker.PollOnceAsync(offset, CancellationToken.None));
        Assert.Equal(new[] { "getMe", "deleteWebhook", "getUpdates", "getUpdates" }, transport.Methods);
        Assert.False(transport.DropPending ?? false); // Telegram defaults omitted drop_pending_updates to false.
        Assert.Equal(43, transport.LastOffset);
    }

    private sealed class TelegramHttpStub : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];
        public bool? DropPending { get; private set; }
        public int? LastOffset { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var method = request.RequestUri!.Segments.Last();
            Methods.Add(method);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var root = json.RootElement;
            if (method == "deleteWebhook" && root.TryGetProperty("drop_pending_updates", out var drop)) DropPending = drop.GetBoolean();
            if (method == "getUpdates" && root.TryGetProperty("offset", out var offset)) LastOffset = offset.GetInt32();
            var result = method switch
            {
                "getMe" => "{\"id\":1,\"is_bot\":true,\"first_name\":\"test\"}",
                "deleteWebhook" => "true",
                "getUpdates" when Methods.Count == 3 => "[{\"update_id\":42}]",
                "getUpdates" => "[]",
                _ => throw new InvalidOperationException("Unexpected Telegram method")
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":" + result + "}", Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public async Task Startup_retries_transient_errors_and_honors_cancellation()
    {
        var bot = DispatchProxy.Create<ITelegramBotClient, StartupTelegramStub>();
        var telegram = (StartupTelegramStub)(object)bot;
        var status = new BotRuntimeStatus();
        var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationBuilder().Build(),
            [], [], new NoLimit(), bot, status);
        await worker.InitializeTelegramWithRetryAsync(CancellationToken.None, TimeSpan.Zero);
        Assert.Equal(2, telegram.GetMeCalls);
        Assert.Equal(2, telegram.DeleteCalls);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.InitializeTelegramWithRetryAsync(cancelled.Token, TimeSpan.Zero));
        Assert.Equal(2, telegram.GetMeCalls);
    }

    public class StartupTelegramStub : DispatchProxy
    {
        public int GetMeCalls { get; private set; }
        public int DeleteCalls { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.ReturnType == typeof(Task<User>))
            {
                GetMeCalls++;
                return Task.FromResult(new User { Id = 1, FirstName = "bot" });
            }
            if (method?.Name == "SendRequest")
            {
                DeleteCalls++;
                if (DeleteCalls == 1) throw new HttpRequestException("temporary");
                if (method.ReturnType == typeof(Task<bool>)) return Task.FromResult(true);
            }
            throw new NotSupportedException(method?.Name);
        }
    }
    [Fact]
    public async Task Successful_empty_and_nonempty_polls_refresh_health_and_advance_offset()
    {
        var bot = DispatchProxy.Create<ITelegramBotClient, PollTelegramStub>();
        var telegram = (PollTelegramStub)(object)bot;
        var status = new BotRuntimeStatus();
        status.MarkPollingStarted();
        var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationBuilder().Build(),
            [], [], new NoLimit(), bot, status);
        Assert.Null(await worker.PollOnceAsync(null, CancellationToken.None));
        Assert.True(status.GetSnapshot().Ready);
        telegram.Updates = [new Update { Id = 42 }];
        Assert.Equal(43, await worker.PollOnceAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task Cancelled_poll_does_not_acknowledge_an_unhandled_update()
    {
        var bot = DispatchProxy.Create<ITelegramBotClient, PollTelegramStub>();
        var telegram = (PollTelegramStub)(object)bot;
        telegram.Updates = [new Update { Id = 42 }];
        var status = new BotRuntimeStatus();
        var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationBuilder().Build(),
            [], [], new NoLimit(), bot, status);
        using var cancellation = new CancellationTokenSource();
        telegram.BeforeReturn = cancellation.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.PollOnceAsync(42, cancellation.Token));
        Assert.Null(status.GetSnapshot().LastUpdateUtc);
    }

    private sealed class NoLimit : IUserRateLimitRepository
    {
        public Task<bool> TryAcquireAsync(long userId, string action, DateTimeOffset nowUtc, int limit, TimeSpan window, CancellationToken ct)
            => Task.FromResult(true);
    }

    [Fact]
    public async Task Failed_update_does_not_mark_business_progress()
    {
        var bot = DispatchProxy.Create<ITelegramBotClient, PollTelegramStub>();
        var status = new BotRuntimeStatus();
        var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationBuilder().Build(),
            [new AlwaysFailCommand()], [], new NoLimit(), bot, status);
        await Assert.ThrowsAsync<FormatException>(() => worker.HandleUpdateAsync(bot, UpdateMessage(42), CancellationToken.None));
        Assert.Null(status.GetSnapshot().LastUpdateUtc);
    }

    private sealed class AlwaysFailCommand : ITelegramCommand
    {
        public bool CanHandle(Message message) => true;
        public Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
            => throw new FormatException("test failure");
    }

    [Fact]
    public async Task Unexpected_handler_error_keeps_offset_and_health_unready_until_retry()
    {
        var bot = DispatchProxy.Create<ITelegramBotClient, PollTelegramStub>();
        var telegram = (PollTelegramStub)(object)bot;
        telegram.Updates = [UpdateMessage(41), UpdateMessage(42), UpdateMessage(43)];
        var command = new UnexpectedFailureCommand();
        var status = new BotRuntimeStatus();
        status.MarkPollingStarted();
        var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationBuilder().Build(),
            [command], [], new NoLimit(), bot, status);
        var offset = await worker.PollOnceAsync(null, CancellationToken.None);
        Assert.Equal(42, offset);
        Assert.False(status.GetSnapshot().Ready);
        Assert.Equal(42, status.GetSnapshot().FailedUpdateId);
        Assert.Equal(1, status.GetSnapshot().FailedUpdateAttempts);
        Assert.Equal(new[] { "41", "42" }, command.Attempts);
        telegram.Updates = [UpdateMessage(42), UpdateMessage(43)];
        Assert.Equal(44, await worker.PollOnceAsync(offset, CancellationToken.None));
        Assert.True(status.GetSnapshot().Ready);
        Assert.Null(status.GetSnapshot().FailedUpdateId);
        Assert.Equal(new[] { "41", "42", "42", "43" }, command.Attempts);
    }

    private sealed class UnexpectedFailureCommand : ITelegramCommand
    {
        public List<string> Attempts { get; } = [];
        public bool CanHandle(Message message) => true;
        public Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
        {
            Attempts.Add(message.Text!);
            if (message.Text == "42" && Attempts.Count(x => x == "42") == 1)
                throw new FormatException("test failure");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Transient_update_failure_retains_failed_offset_without_replaying_successes()
    {
        var bot = DispatchProxy.Create<ITelegramBotClient, PollTelegramStub>();
        var telegram = (PollTelegramStub)(object)bot;
        telegram.Updates = [UpdateMessage(41), UpdateMessage(42), UpdateMessage(43)];
        var command = new FailingCommand();
        var limits = new CountingLimit();
        var status = new BotRuntimeStatus();
        var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationBuilder().Build(),
            [command], [], limits, bot, status);

        var offset = await worker.PollOnceAsync(null, CancellationToken.None);
        Assert.Equal(42, offset);
        Assert.Equal(new[] { "41", "42" }, command.Attempts);
        telegram.Updates = [UpdateMessage(42), UpdateMessage(43)];
        Assert.Equal(44, await worker.PollOnceAsync(offset, CancellationToken.None));
        Assert.Equal(new[] { "41", "42", "42", "43" }, command.Attempts);
        Assert.Equal(new[] { "updates", "updates", "updates" }, limits.Actions);
    }

    private sealed class CountingLimit : IUserRateLimitRepository
    {
        public List<string> Actions { get; } = [];
        public Task<bool> TryAcquireAsync(long userId, string action, DateTimeOffset nowUtc, int limit, TimeSpan window, CancellationToken ct)
        {
            Actions.Add(action);
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task Callback_retry_does_not_repeat_action_admission()
    {
        var bot = DispatchProxy.Create<ITelegramBotClient, PollTelegramStub>();
        var update = new Update
        {
            Id = 50,
            CallbackQuery = new CallbackQuery
            {
                Id = "callback", Data = "test", From = new User { Id = 1 },
                Message = new Message { Chat = new Chat { Id = 1, Type = Telegram.Bot.Types.Enums.ChatType.Private } }
            }
        };
        var limits = new InterruptedLimit();
        var command = new SuccessfulCallback();
        var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationBuilder().Build(), [], [command], limits, bot);
        await Assert.ThrowsAsync<HttpRequestException>(() => worker.HandleUpdateAsync(bot, update, CancellationToken.None));
        await worker.HandleUpdateAsync(bot, update, CancellationToken.None);
        Assert.Equal(1, command.Calls);
        Assert.Equal(1, limits.ActionCalls);
        Assert.Equal(2, limits.UpdateCalls);
    }

    private sealed class InterruptedLimit : IUserRateLimitRepository
    {
        public int ActionCalls { get; private set; }
        public int UpdateCalls { get; private set; }
        public Task<bool> TryAcquireAsync(long userId, string action, DateTimeOffset nowUtc, int limit, TimeSpan window, CancellationToken ct)
        {
            if (action == "updates")
            {
                UpdateCalls++;
                if (UpdateCalls == 1) throw new HttpRequestException("temporary");
            }
            else ActionCalls++;
            return Task.FromResult(true);
        }
    }

    private sealed class SuccessfulCallback : ITelegramCallbackCommand
    {
        public int Calls { get; private set; }
        public bool CanHandle(CallbackQuery query) => true;
        public Task HandleAsync(ITelegramBotClient bot, CallbackQuery query, CancellationToken ct)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private static Update UpdateMessage(int id) => new()
    {
        Id = id, Message = new Message
        {
            Text = id.ToString(), From = new User { Id = 1, FirstName = "test" },
            Chat = new Chat { Id = 1, Type = Telegram.Bot.Types.Enums.ChatType.Private }
        }
    };

    private sealed class FailingCommand : ITelegramCommand
    {
        public List<string> Attempts { get; } = [];
        public bool CanHandle(Message message) => true;
        public Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
        {
            Attempts.Add(message.Text!);
            if (message.Text == "42" && Attempts.Count(x => x == "42") == 1)
                throw new HttpRequestException("temporary");
            return Task.CompletedTask;
        }
    }

    public class PollTelegramStub : DispatchProxy
    {
        public Update[] Updates { get; set; } = [];
        public Action? BeforeReturn { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.ReturnType == typeof(Task<Update[]>))
            {
                BeforeReturn?.Invoke();
                return Task.FromResult(Updates);
            }
            throw new NotSupportedException(method?.Name);
        }
    }

    [Fact]
    public async Task Startup_webhook_cleanup_preserves_pending_updates()
    {
        var bot = DispatchProxy.Create<ITelegramBotClient, DeleteWebhookTelegramStub>();
        var telegram = (DeleteWebhookTelegramStub)(object)bot;

        await Worker.DeleteWebhookPreservingPendingUpdatesAsync(bot, CancellationToken.None);

        Assert.False(telegram.DropPendingUpdates);
    }

    public class DeleteWebhookTelegramStub : DispatchProxy
    {
        public bool? DropPendingUpdates { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (args is not null)
            {
                foreach (var argument in args.Where(x => x is not null))
                {
                    var property = argument!.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                        .FirstOrDefault(x => x.PropertyType == typeof(bool)
                            && string.Equals(x.Name, "DropPendingUpdates", StringComparison.OrdinalIgnoreCase));
                    if (property is not null) DropPendingUpdates = (bool)property.GetValue(argument)!;
                }
            }

            var returnType = targetMethod?.ReturnType;
            if (returnType == typeof(Task)) return Task.CompletedTask;
            if (returnType is { IsGenericType: true } && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = returnType.GetGenericArguments()[0];
                var result = resultType.IsValueType ? Activator.CreateInstance(resultType) : null;
                return typeof(Task).GetMethod(nameof(Task.FromResult))!
                    .MakeGenericMethod(resultType)
                    .Invoke(null, [result]);
            }
            return returnType is null || returnType == typeof(void)
                ? null
                : returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }
}
