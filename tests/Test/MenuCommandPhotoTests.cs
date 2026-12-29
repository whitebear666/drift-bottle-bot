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
    [Fact]
    public void Menu_text_is_never_consumed_as_a_compose_draft()
    {
        var command = new ComposeTextCommand(null!, null!, null!, null!,
            Options.Create(new Bot.Moderation.AdminOptions()), null!);
        foreach (var text in new[] { BotMenus.StartCompose, BotMenus.StartStoryCompose, BotMenus.Publish,
            BotMenus.Pickup, BotMenus.MyBottles, BotMenus.MyStories, BotMenus.Feedback, BotMenus.NightSea,
            BotMenus.NightSeaCompose, BotMenus.NightSeaPickup, BotMenus.NightSeaReminder,
            BotMenus.NightSeaSubscribe, BotMenus.NightSeaUnsubscribe, BotMenus.NightSeaRevoke, BotMenus.NightSeaReturn })
            Assert.False(command.CanHandle(new Message { Text = text }));
        Assert.True(command.CanHandle(new Message { Text = "普通草稿" }));
        Assert.True(command.CanHandle(new Message { Text = "/cancel" }));
    }

    [Fact]
    public async Task Legacy_publish_menu_does_not_publish_an_unbound_draft()
    {
        var states = new InMemoryUserStateRepository();
        var bottles = new InMemoryBottleRepository();
        var draftId = Guid.NewGuid();
        await states.SaveAsync(new UserState { UserId = 1001, IsComposing = true, ComposeDraftId = draftId, Draft = "keep" }, CancellationToken.None);
        var service = new BottleService(new FixedClock(), bottles, new InMemoryPickupRepository(), states,
            new InMemoryUserBlockRepository(), new InMemoryBanRepository());
        var command = new MenuCommand(service, states, Options.Create(new BottleOptions()));
        var bot = DispatchProxy.Create<ITelegramBotClient, PhotoTelegramClientStub>();
        await command.HandleAsync(bot, new Message
        {
            Chat = new Chat { Id = 1001, Type = ChatType.Private }, From = new User { Id = 1001 }, Text = BotMenus.Publish
        }, CancellationToken.None);
        var state = await states.GetAsync(1001, CancellationToken.None);
        Assert.True(state.IsComposing);
        Assert.Equal(draftId, state.ComposeDraftId);
        Assert.Equal("keep", state.Draft);
        Assert.Empty(await bottles.ListEligibleForPickupAsync(DateTimeOffset.MaxValue, DateTimeOffset.MinValue, false, CancellationToken.None));
    }

    [Fact]
    public async Task Menu_propagates_transient_storage_failure_to_polling_worker()
    {
        var states = new BusyStates();
        var service = new BottleService(new FixedClock(), new InMemoryBottleRepository(),
            new InMemoryPickupRepository(), states, new InMemoryUserBlockRepository(), new InMemoryBanRepository());
        var command = new MenuCommand(service, states, Options.Create(new BottleOptions()));
        var bot = DispatchProxy.Create<ITelegramBotClient, PhotoTelegramClientStub>();
        await Assert.ThrowsAsync<TimeoutException>(() => command.HandleAsync(bot, new Message
        {
            Chat = new Chat { Id = 1001, Type = ChatType.Private },
            From = new User { Id = 1001, FirstName = "sender" }, Text = BotMenus.Pickup
        }, CancellationToken.None));
    }

    private sealed class BusyStates : IUserStateRepository
    {
        public Task<UserState> GetAsync(long userId, CancellationToken ct) => throw new TimeoutException();
        public Task SaveAsync(UserState state, CancellationToken ct) => throw new TimeoutException();
        public Task<bool> TryStartFeedbackAsync(long userId, CancellationToken ct) => throw new TimeoutException();
        public Task<bool> TryStartEditingAsync(UserState draft, CancellationToken ct) => throw new TimeoutException();
        public Task<bool> CancelComposeAsync(long userId, Guid draftId, CancellationToken ct) => throw new TimeoutException();
        public Task<bool> CancelFeedbackAsync(long userId, Guid draftId, CancellationToken ct) => throw new TimeoutException();
        public Task<bool> HasProcessedTextAsync(long userId, int messageId, CancellationToken ct) => throw new TimeoutException();
        public Task AppendComposeDraftAsync(long userId, Guid draftId, string line, int maxLength, int? messageId, CancellationToken ct) => throw new TimeoutException();
        public Task AddBlockedUserAsync(long userId, long blockedUserId, CancellationToken ct) => throw new TimeoutException();
        public Task AddBlockedThreadAsync(long userId, Guid threadId, CancellationToken ct) => throw new TimeoutException();
    }

    [Fact]
    public async Task Feedback_menu_preserves_active_compose_draft()
    {
        var states = new InMemoryUserStateRepository();
        await states.SaveAsync(new UserState { UserId = 1001, IsComposing = true, Draft = "keep" }, CancellationToken.None);
        var service = new BottleService(new FixedClock(), new InMemoryBottleRepository(),
            new InMemoryPickupRepository(), states, new InMemoryUserBlockRepository(), new InMemoryBanRepository());
        var command = new MenuCommand(service, states, Options.Create(new BottleOptions()));
        var bot = DispatchProxy.Create<ITelegramBotClient, PhotoTelegramClientStub>();
        await command.HandleAsync(bot, new Message
        {
            Chat = new Chat { Id = 1001, Type = ChatType.Private },
            From = new User { Id = 1001, FirstName = "sender" },
            Text = BotMenus.Feedback
        }, CancellationToken.None);
        var state = await states.GetAsync(1001, CancellationToken.None);
        Assert.True(state.IsComposing);
        Assert.False(state.IsProvidingFeedback);
        Assert.Equal("keep", state.Draft);
    }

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
            Id = 1,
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
    public async Task Photo_during_story_continuation_is_not_published()
    {
        var states = new InMemoryUserStateRepository();
        await states.SaveAsync(new UserState { UserId = 1001, IsContinuingStory = true }, CancellationToken.None);
        var limits = new RecordingRateLimitRepository();
        var service = new BottleService(new FixedClock(), new InMemoryBottleRepository(),
            new InMemoryPickupRepository(), states, new InMemoryUserBlockRepository(), new InMemoryBanRepository());
        var command = new PhotoCommand(service, limits, states, NullLogger<PhotoCommand>.Instance);
        var bot = DispatchProxy.Create<ITelegramBotClient, PhotoTelegramClientStub>();
        var telegram = (PhotoTelegramClientStub)(object)bot;
        await command.HandleAsync(bot, new Message
        {
            Chat = new Chat { Id = 1001, Type = ChatType.Private },
            From = new User { Id = 1001, FirstName = "sender" },
            Photo = [new PhotoSize { FileId = "photo", Width = 100, Height = 100 }]
        }, CancellationToken.None);
        Assert.Equal(0, limits.Acquisitions);
        Assert.DoesNotContain(telegram.RequestNames, name => name.Contains("GetFile", StringComparison.Ordinal));
        Assert.True((await states.GetAsync(1001, CancellationToken.None)).IsContinuingStory);
    }

    [Fact]
    public async Task Pickup_delivery_rechecks_blocks_after_selection()
    {
        var directory = Directory.CreateTempSubdirectory("drift-pickup-auth-");
        try
        {
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new FixedClock();
            var bottle = new Bottle { Id = Guid.NewGuid(), BottleNo = "pickup-auth", AuthorUserId = 20, Content = "test", CreatedAt = clock.UtcNow };
            await store.AddAsync(bottle, ct);
            await store.SaveAsync(new UserState { UserId = 10, PickupQuota = 1 }, ct);
            var service = new BottleService(clock, store, store, store, store, store);
            var picked = await service.PickupAsync(10, ct);
            Assert.True(await service.CanDeliverPickupAsync(10, picked.bottleId, false, ct));
            Assert.False(await service.CanDeliverPickupAsync(30, picked.bottleId, false, ct));
            await store.SaveAsync(new UserState { UserId = 20, BlockedUserIds = [10] }, ct);
            Assert.False(await service.CanDeliverPickupAsync(10, picked.bottleId, false, ct));
            await store.AddBlockAsync(20, 10, clock.UtcNow, ct);
            Assert.False(await service.CanDeliverPickupAsync(10, picked.bottleId, false, ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Pickup_of_photo_bottle_sends_a_telegram_photo_request()
    {
        var directory = Directory.CreateTempSubdirectory("drift-photo-menu-");
        try
        {
        var clock = new FixedClock();
        var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
        await store.InitializeAsync();
        var states = store;
        await states.SaveAsync(new UserState { UserId = 1001, PickupQuota = 1 }, CancellationToken.None);
        await store.AddPhotoBottleAsync(new Bottle
        {
            Id = Guid.NewGuid(),
            BottleNo = "20261213-photo001",
            AuthorUserId = 2002,
            Content = "photo caption",
            CreatedAt = clock.UtcNow,
            ImageFileId = "tg-photo-file-id"
        }, "tg-photo-file-id", new string('A', 64), ["0000000000000000808080"], CancellationToken.None);
        var service = new BottleService(clock, store, store, store, store, store);
        var command = new MenuCommand(service, states, Options.Create(new BottleOptions()));
        var bot = DispatchProxy.Create<ITelegramBotClient, PhotoTelegramClientStub>();
        var telegram = (PhotoTelegramClientStub)(object)bot;
        var message = new Message
        {
            Id = 1,
            Chat = new Chat { Id = 1001, Type = ChatType.Private },
            From = new User { Id = 1001, FirstName = "picker" },
            Text = BotMenus.Pickup
        };

        await command.HandleAsync(bot, message, CancellationToken.None);

        Assert.Contains(telegram.RequestNames, name => name.Contains("SendPhoto", StringComparison.Ordinal));
        Assert.DoesNotContain(telegram.RequestNames, name => name.Contains("SendMessage", StringComparison.Ordinal));
        Assert.Equal(0, (await states.GetAsync(1001, CancellationToken.None)).PickupQuota);
        }
        finally { directory.Delete(recursive: true); }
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
