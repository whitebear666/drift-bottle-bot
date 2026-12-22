using System.Reflection;
using Bot;
using Telegram.Bot;

namespace Test;

public sealed class WorkerPollingTests
{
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
