using System.Reflection;
using Application.Bottles;
using Application.Common;
using Application.Users;
using Application.Users.Contracts;
using Bot.Commands;
using Bot.Telegram;
using Domain.Bottles;
using Infrastructure.Bottles;
using Infrastructure.Risk;
using Infrastructure.Users;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Test;

public sealed class MenuCommandPhotoTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Photo_does_not_publish_while_another_private_flow_is_active(bool isReplying, bool isProvidingFeedback)
    {
        var states = new InMemoryUserStateRepository();
        await states.SaveAsync(new UserState
        {
            UserId = 1001,
            IsReplying = isReplying,
            IsProvidingFeedback = isProvidingFeedback
        }, CancellationToken.None);
        var rateLimits = new RecordingRateLimitRepository();
        var bottles = new BottleService(
            new FixedClock(),
            new InMemoryBottleRepository(),
            new InMemoryPickupRepository(),
            states,
            new InMemoryUserBlockRepository(),
            new InMemoryBanRepository());
        var command = new PhotoCommand(bottles, rateLimits, states, NullLogger<PhotoCommand>.Instance);
        var bot = DispatchProxy.Create<ITelegramBotClient, PhotoTelegramClientStub>();
        var telegram = (PhotoTelegramClientStub)(object)bot;
        var message = new Message
        {
            Chat = new Chat { Id = 1001, Type = ChatType.Private },
            From = new User { Id = 1001, FirstName = "sender" },
            Photo = [new PhotoSize { FileId = "photo-file-id", Width = 100, Height = 100 }]
        };

        await command.HandleAsync(bot, message, CancellationToken.None);

        Assert.Equal(0, rateLimits.Acquisitions);
        Assert.DoesNotContain(telegram.RequestNames, name => name.Contains("GetFile", StringComparison.Ordinal));
        Assert.DoesNotContain(telegram.RequestNames, name => name.Contains("SendPhoto", StringComparison.Ordinal));
        Assert.Contains(telegram.RequestNames, name => name.Contains("SendMessage", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pickup_of_photo_bottle_sends_a_telegram_photo_request()
    {
        var clock = new FixedClock();
        var bottles = new InMemoryBottleRepository();
        var pickups = new InMemoryPickupRepository();
        var states = new InMemoryUserStateRepository();
        var blocks = new InMemoryUserBlockRepository();
        var bans = new InMemoryBanRepository();
        await states.SaveAsync(new UserState { UserId = 1001, PickupQuota = 1 }, CancellationToken.None);
        await bottles.AddAsync(new Bottle
        {
            Id = Guid.NewGuid(),
            BottleNo = "20261213-photo001",
            AuthorUserId = 2002,
            Content = "photo caption",
            CreatedAt = clock.UtcNow,
            ImageFileId = "tg-photo-file-id"
        }, CancellationToken.None);
        var service = new BottleService(clock, bottles, pickups, states, blocks, bans);
        var command = new MenuCommand(service, states, Options.Create(new BottleOptions()));
        var bot = DispatchProxy.Create<ITelegramBotClient, PhotoTelegramClientStub>();
        var telegram = (PhotoTelegramClientStub)(object)bot;
        var message = new Message
        {
            Chat = new Chat { Id = 1001, Type = ChatType.Private },
            From = new User { Id = 1001, FirstName = "picker" },
            Text = BotMenus.Pickup
        };

        await command.HandleAsync(bot, message, CancellationToken.None);

        Assert.Contains(telegram.RequestNames, name => name.Contains("SendPhoto", StringComparison.Ordinal));
        Assert.DoesNotContain(telegram.RequestNames, name => name.Contains("SendMessage", StringComparison.Ordinal));
        Assert.Equal(0, (await states.GetAsync(1001, CancellationToken.None)).PickupQuota);
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class RecordingRateLimitRepository : IUserRateLimitRepository
    {
        public int Acquisitions { get; private set; }

        public Task<bool> TryAcquireAsync(long userId, string action, DateTimeOffset nowUtc, int limit, TimeSpan window, CancellationToken ct)
        {
            Acquisitions++;
            return Task.FromResult(true);
        }
    }

    public class PhotoTelegramClientStub : DispatchProxy
    {
        public List<string> RequestNames { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (args is not null)
                RequestNames.AddRange(args.Where(arg => arg is not null).Select(arg => arg!.GetType().Name));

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
