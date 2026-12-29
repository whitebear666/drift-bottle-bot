using System.Net;
using System.Text;
using System.Text.Json;
using Application.Administration;
using Application.Bottles;
using Application.Common;
using Application.Conversations;
using Application.NightSea;
using Application.Stories;
using Application.BlindExchange;
using Bot.Telegram;
using Bot;
using Bot.Commands;
using Bot.Moderation;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkiaSharp;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Test;

public sealed class BotWorkflowSmokeTests
{
    [Fact]
    public async Task Notification_timeline_callback_counts_only_successful_recipient_delivery_once()
    {
        var directory = Directory.CreateTempSubdirectory("drift-timeline-callback-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow.AddMinutes(-5);
            var bottle = new Domain.Bottles.Bottle
            {
                Id = Guid.NewGuid(), BottleNo = "timeline-callback", AuthorUserId = 101,
                Content = "test", CreatedAt = now
            };
            await store.AddAsync(bottle, ct);
            var thread = await store.GetOrCreateAsync(bottle.Id, 101, 102, now, ct);
            var message = new Domain.Conversations.ConversationMessage
            {
                Id = Guid.NewGuid(), ThreadId = thread.Id, FromUserId = 102, ToUserId = 101,
                Content = "reply", CreatedAtUtc = now
            };
            await store.AddAsync(message, ct);
            foreach (var delivery in await store.GetDueConversationDeliveriesAsync(now, 10, ct))
            {
                Assert.True(await store.TryClaimConversationDeliveryAsync(delivery.Id, now, ct));
                await store.CompleteConversationDeliveryAsync(delivery.Id, now.AddSeconds(1), ct);
            }
            var clock = new MutableClock { UtcNow = DateTimeOffset.UtcNow };
            var handler = new CallbackCommand(new BottleService(clock, store, store, store, store, store),
                new ConversationService(clock, store, store, store, store, store, store, store), store,
                new Application.Risk.ModerationService(clock, store, store, store, store, store),
                new AdminService(store, store, store, clock), analytics: store, activity: store);
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var bot = new TelegramBotClient("123456:local_test_token", http);
            async Task Click(long user) => await handler.HandleAsync(bot, new CallbackQuery
            {
                Id = Guid.NewGuid().ToString(), Data = $"timeline.open:conversation:{message.Id:D}",
                From = new User { Id = user }, Message = new Message
                { Id = 1, Chat = new Chat { Id = user, Type = ChatType.Private } }
            }, ct);
            await Click(102);
            Assert.Equal(0, (await store.GetProductAnalyticsAsync(DateTimeOffset.UtcNow, ct)).EngagementTimelineOpeners);
            transport.FailSendMessage = true;
            await Assert.ThrowsAsync<Telegram.Bot.Exceptions.RequestException>(() => Click(101));
            Assert.Equal(0, (await store.GetProductAnalyticsAsync(DateTimeOffset.UtcNow, ct)).EngagementTimelineOpeners);
            transport.FailSendMessage = false;
            await Click(101);
            await Click(101);
            var analytics = await store.GetProductAnalyticsAsync(DateTimeOffset.UtcNow, ct);
            Assert.Equal(1, analytics.EngagementTimelineOpeners);
            Assert.Equal(1, analytics.EngagementNotificationRecipients);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("reply", true)]
    [InlineData("reply", false)]
    [InlineData("story", true)]
    [InlineData("story", false)]
    public async Task Start_restores_conversation_and_story_draft_actions(string mode, bool hasContent)
    {
        var directory = Directory.CreateTempSubdirectory("drift-edit-recovery-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var draftId = Guid.NewGuid();
            Guid? threadId = null;
        Guid? storyId = null;
            if (mode == "reply")
            {
                var bottle = new Domain.Bottles.Bottle
                {
                    Id = Guid.NewGuid(), BottleNo = "recovery-test", AuthorUserId = 102,
                    Content = "test", CreatedAt = DateTimeOffset.UtcNow
                };
                await store.AddAsync(bottle, CancellationToken.None);
                await store.RecordPickupAsync(101, bottle.Id, DateTimeOffset.UtcNow, CancellationToken.None);
                threadId = (await store.GetOrCreateAsync(bottle.Id, 102, 101, DateTimeOffset.UtcNow, CancellationToken.None)).Id;
            }
        if (mode == "story")
        {
            var story = new Domain.Bottles.Bottle
            {
                Id = Guid.NewGuid(), BottleNo = "story-recovery-test", AuthorUserId = 102,
                Content = "opening", CreatedAt = DateTimeOffset.UtcNow, IsStoryBottle = true
            };
            await store.AddAsync(story, CancellationToken.None);
            await store.RecordPickupAsync(101, story.Id, DateTimeOffset.UtcNow, CancellationToken.None);
            storyId = story.Id;
        }
            var state = new Application.Users.UserState
            {
                UserId = 101,
                IsReplying = mode == "reply", ReplyDraftId = mode == "reply" ? draftId : null,
                ReplyThreadId = threadId,
                ReplyDraft = mode == "reply" && hasContent ? "private draft text" : "",
                IsContinuingStory = mode == "story", StoryDraftId = mode == "story" ? draftId : null,
            StoryBottleId = storyId, StoryDraftSegmentCount = mode == "story" ? 1 : null,
                StoryDraft = mode == "story" && hasContent ? "private draft text" : ""
            };
            Assert.True(await store.TryStartEditingAsync(state, CancellationToken.None));
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await new StartCommand(store).HandleAsync(telegram, new Message
            {
                Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private },
                From = new User { Id = 101 }, Text = "/start"
            }, CancellationToken.None);
            Assert.Contains(transport.Messages, m => m.Text.Contains(mode == "reply" ? "匿名回复草稿" : "接龙草稿"));
            Assert.DoesNotContain(transport.Messages, m => m.Text.Contains("private draft text"));
            Assert.Equal(hasContent, transport.Callbacks.Contains($"{(mode == "reply" ? "rs" : "ss")}:{draftId:D}"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_restores_night_compose_actions_without_exposing_draft(bool hasContent)
    {
        var directory = Directory.CreateTempSubdirectory("drift-draft-recovery-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var draftId = Guid.NewGuid();
            await store.TryStartEditingAsync(new Application.Users.UserState
            {
                UserId = 101, IsComposing = true, IsNightSeaDraft = true,
                ComposeDraftId = draftId, Draft = hasContent ? "private draft text" : ""
            }, CancellationToken.None);
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await new StartCommand(store).HandleAsync(telegram, new Message
            {
                Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private },
                From = new User { Id = 101 }, Text = "/start"
            }, CancellationToken.None);
            Assert.Contains(transport.Messages, m => m.Text.Contains("发瓶草稿"));
            Assert.DoesNotContain(transport.Messages, m => m.Text.Contains("private draft text"));
            Assert.Equal(hasContent, transport.Callbacks.Contains($"dp:{draftId:D}"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_ready_status_discloses_delivery_limits_before_confirmation()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-disclosure-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new SystemClock();
            var blind = new BlindExchangeService(store, clock, new BlindExchangeOptions { Enabled = true }, [900]);
            await blind.InviteAsync(900, 101, ct);
            await blind.InviteAsync(900, 102, ct);
            await blind.AcceptInviteAsync(101, true, ct);
            var id = (await blind.AcceptInviteAsync(102, true, ct))!.Value;
            await blind.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), ct);
            await blind.SubmitPhotoAsync(id, 102, "safe-b", new string('B', 64), ct);
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 101, true, clock.UtcNow, ct));
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 102, true, clock.UtcNow, ct));
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await new StartCommand(store, blind).HandleAsync(telegram, new Message
            {
                Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private },
                From = new User { Id = 101 }, Text = "/start"
            }, ct);
            Assert.Contains(transport.Messages, m => m.Text.Contains("双方确认后才开放查看") && m.Text.Contains("撤回后"));
            Assert.Contains($"bxrv:{id:D}", transport.Callbacks);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(900, true)]
    [InlineData(101, false)]
    public async Task Admin_metrics_requires_admin_and_shows_sample_status(long userId, bool authorized)
    {
        var directory = Directory.CreateTempSubdirectory("drift-admin-metrics-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var admin = new AdminService(store, store, store, new SystemClock());
            var command = new AdminCommand(store, store, store, store,
                Options.Create(new AdminOptions { AdminUserIds = [900] }), admin, rateLimits: store);
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await command.HandleAsync(telegram, new Message
            {
                Id = 1, Chat = new Chat { Id = userId, Type = ChatType.Private },
                From = new User { Id = userId }, Text = "/admin_metrics"
            }, CancellationToken.None);
            var message = Assert.Single(transport.Messages).Text;
            Assert.Contains(authorized ? "深夜时段互动占比：无样本" : "无权", message);
            if (!authorized) Assert.DoesNotContain("产品指标", message);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task My_bottles_menu_loads_first_page_and_navigation_does_not_skip_items()
    {
        var directory = Directory.CreateTempSubdirectory("drift-my-bottles-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new SystemClock();
            var ids = new List<Guid>();
            for (var i = 0; i < 6; i++)
            {
                var id = Guid.NewGuid();
                ids.Add(id);
                await store.AddAsync(new Domain.Bottles.Bottle { Id = id, BottleNo = $"bottle-{i}",
                    AuthorUserId = 101, Content = "hello", CreatedAt = clock.UtcNow.AddMinutes(i) }, ct);
            }
            var bottles = new BottleService(clock, store, store, store, store, store);
            var menu = new MenuCommand(bottles, store, Options.Create(new BottleOptions()), store);
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await menu.HandleAsync(telegram, new Message { Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private },
                From = new User { Id = 101 }, Text = BotMenus.MyBottles }, ct);
            Assert.Contains($"mybottles.view:{ids[5]:D}", transport.Callbacks);
            Assert.Contains("mybottles.page:2", transport.Callbacks);
            Assert.DoesNotContain($"mybottles.view:{ids[0]:D}", transport.Callbacks);
            transport.Callbacks.Clear();
            await MyBottleList.SendAsync(telegram, 101, 101, 2, bottles, ct);
            Assert.Contains($"mybottles.view:{ids[0]:D}", transport.Callbacks);
            Assert.DoesNotContain("mybottles.page:3", transport.Callbacks);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Timeline_pagination_only_offers_next_when_an_extra_event_exists()
    {
        var directory = Directory.CreateTempSubdirectory("drift-timeline-pages-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            var bottle = new Domain.Bottles.Bottle
            { Id = Guid.NewGuid(), BottleNo = "pages", AuthorUserId = 101, Content = "hello", CreatedAt = now };
            await store.AddAsync(bottle, ct);
            await store.RecordBottleEventAsync(101, bottle.Id, "publish", now, ct);
            for (var i = 0; i < 9; i++)
                await store.RecordBottleEventAsync(200 + i, bottle.Id, "pickup", now, ct);
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await TimelineList.SendAsync(telegram, 101, 101, 1, store, ct);
            Assert.DoesNotContain("timeline.page:2", transport.Callbacks);
            await store.RecordBottleEventAsync(209, bottle.Id, "pickup", now, ct);
            await TimelineList.SendAsync(telegram, 101, 101, 1, store, ct);
            Assert.Contains("timeline.page:2", transport.Callbacks);
            transport.Callbacks.Clear();
            await TimelineList.SendAsync(telegram, 101, 101, 2, store, ct);
            Assert.Contains("timeline.page:1", transport.Callbacks);
            Assert.DoesNotContain("timeline.page:3", transport.Callbacks);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Timeline_menu_shows_only_the_authors_anonymous_activity_without_notification_click()
    {
        var directory = Directory.CreateTempSubdirectory("drift-timeline-menu-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new SystemClock();
            var bottles = new BottleService(clock, store, store, store, store, store);
            var bottle = new Domain.Bottles.Bottle
            {
                Id = Guid.NewGuid(), BottleNo = "timeline-test", AuthorUserId = 101,
                Content = "hello", CreatedAt = clock.UtcNow
            };
            await store.AddAsync(bottle, ct);
            await store.RecordBottleEventAsync(102, bottle.Id, "pickup", clock.UtcNow, ct);
            var menu = new MenuCommand(bottles, store, Options.Create(new BottleOptions()), store);
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await menu.HandleAsync(telegram, new Message
            {
                Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private },
                From = new User { Id = 101 }, Text = BotMenus.MyTimeline
            }, ct);
            Assert.Contains(transport.Messages, m => m.ChatId == 101 && m.Text.Contains("被捞起") && m.Text.Contains("timeline-test"));
            var timeline = Assert.Single(transport.Messages).Text;
            Assert.Matches(@"\A我的漂流轨迹\n\n被捞起 · (雾岛|月湾|晚风|星野|远帆|松间|青屿|听潮|北辰|白露)-\d{4}\n瓶子 timeline-test · \d{2}-\d{2} \d{2}:\d{2}（北京时间）\z", timeline);
            Assert.Equal(0, (await store.GetProductAnalyticsAsync(clock.UtcNow, ct)).EngagementTimelineOpeners);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Expired_callback_still_sends_risk_report_options()
    {
        using var transport = new TelegramTransport { ExpireCallbacks = true };
        using var http = new HttpClient(transport);
        var telegram = new TelegramBotClient("123456:local_test_token", http);
        var callback = new CallbackCommand(null!, null!, null!, null!, null!);
        await callback.HandleAsync(telegram, new CallbackQuery
        {
            Id = "expired", Data = $"bxrm:{Guid.NewGuid():D}", From = new User { Id = 101 },
            Message = new Message { Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private } }
        }, CancellationToken.None);
        Assert.Contains(transport.Messages, m => m.ChatId == 101 && m.Text.Contains("风险原因"));
    }

    [Fact]
    public async Task Expired_callback_reports_validation_failure_in_private_chat()
    {
        using var transport = new TelegramTransport { ExpireCallbacks = true };
        using var http = new HttpClient(transport);
        var telegram = new TelegramBotClient("123456:local_test_token", http);
        var callback = new CallbackCommand(null!, null!, null!, null!, null!);
        await callback.HandleAsync(telegram, new CallbackQuery
        {
            Id = "expired", Data = "night.age.confirm", From = new User { Id = 101 },
            Message = new Message { Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private } }
        }, CancellationToken.None);
        Assert.Contains(transport.Messages, m => m.ChatId == 101 && m.Text.Contains("年龄确认按钮已失效"));
    }

    [Fact]
    public async Task Ordinary_photo_is_not_forwarded_for_blind_review()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-intent-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new SystemClock();
            var blind = new BlindExchangeService(store, clock, new BlindExchangeOptions { Enabled = true }, [900]);
            await blind.InviteAsync(900, 101, ct);
            await blind.InviteAsync(900, 102, ct);
            await blind.AcceptInviteAsync(101, true, ct);
            var id = (await blind.AcceptInviteAsync(102, true, ct))!.Value;
            var bottles = new BottleService(clock, store, store, store, store, store);
            var photo = new PhotoCommand(bottles, store, store, NullLogger<PhotoCommand>.Instance,
                blindExchange: blind, adminOptions: Options.Create(new AdminOptions { AdminUserIds = [900] }));
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await photo.HandleAsync(telegram, new Message
            {
                Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private },
                From = new User { Id = 101, FirstName = "test" },
                Photo = [new PhotoSize { FileId = "ordinary", FileUniqueId = "unique", Width = 10, Height = 10 }]
            }, ct);
            Assert.Contains(transport.Messages, m => m.ChatId == 101 && m.Text.Contains($"/blind_photo {id:D}"));
            Assert.Empty(transport.Photos);
            Assert.Null((await blind.GetCurrentAsync(101, ct))!.OwnPhotoStatus);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_photo_requires_matching_explicit_submission_and_goes_only_to_reviewer()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-submit-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new SystemClock();
            var blind = new BlindExchangeService(store, clock, new BlindExchangeOptions { Enabled = true }, [900]);
            await blind.InviteAsync(900, 101, ct);
            await blind.InviteAsync(900, 102, ct);
            await blind.AcceptInviteAsync(101, true, ct);
            var id = (await blind.AcceptInviteAsync(102, true, ct))!.Value;
            var bottles = new BottleService(clock, store, store, store, store, store);
            var photo = new PhotoCommand(bottles, store, store, NullLogger<PhotoCommand>.Instance,
                blindExchange: blind, adminOptions: Options.Create(new AdminOptions { AdminUserIds = [900] }));
            using var bitmap = new SKBitmap(32, 32);
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            using var transport = new TelegramTransport { DownloadBytes = encoded.ToArray() };
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            Message Upload(string caption, int messageId) => new()
            {
                Id = messageId, Chat = new Chat { Id = 101, Type = ChatType.Private },
                From = new User { Id = 101, FirstName = "test" }, Caption = caption,
                Photo = [new PhotoSize { FileId = "original", FileUniqueId = "unique", Width = 32, Height = 32 }]
            };
            await photo.HandleAsync(telegram, Upload($"/blind_photo {Guid.NewGuid():D}", 1), ct);
            Assert.Empty(transport.Photos);
            Assert.Equal(0, transport.DownloadAttempts);
            await photo.HandleAsync(telegram, Upload($"/blind_photo {id:D}", 2), ct);
            Assert.Equal(1, transport.DownloadAttempts);
            Assert.Equal(900L, Assert.Single(transport.Photos).ChatId);
            Assert.Equal("Pending", (await blind.GetCurrentAsync(101, ct))!.OwnPhotoStatus);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Ambiguous_blind_review_upload_does_not_forward_to_another_reviewer()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-timeout-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new SystemClock();
            var blind = new BlindExchangeService(store, clock, new BlindExchangeOptions { Enabled = true }, [900]);
            await blind.InviteAsync(900, 101, ct);
            await blind.InviteAsync(900, 102, ct);
            await blind.AcceptInviteAsync(101, true, ct);
            var id = (await blind.AcceptInviteAsync(102, true, ct))!.Value;
            var photo = new PhotoCommand(new BottleService(clock, store, store, store, store, store), store, store,
                NullLogger<PhotoCommand>.Instance, blindExchange: blind,
                adminOptions: Options.Create(new AdminOptions { AdminUserIds = [900, 901] }));
            using var bitmap = new SKBitmap(32, 32);
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            using var transport = new TelegramTransport { DownloadBytes = encoded.ToArray() };
            transport.ResetPhotoAttempts(1);
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await photo.HandleAsync(telegram, new Message
            {
                Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private },
                From = new User { Id = 101, FirstName = "test" }, Caption = $"/blind_photo {id:D}",
                Photo = [new PhotoSize { FileId = "original", FileUniqueId = "unique", Width = 32, Height = 32 }]
            }, ct);
            Assert.Equal(1, transport.PhotoAttempts);
            Assert.Null((await blind.GetCurrentAsync(101, ct))!.OwnPhotoStatus);
            Assert.Contains(transport.Messages, m => m.Text.Contains("结果不确定"));
            var attempt = Assert.Single(await store.ListReviewUploadAttemptsAsync(ct));
            Assert.Equal(900, attempt.ReviewerId);
            Assert.Null(await store.BeginReviewUploadAsync(id, 101, 901, clock.UtcNow, ct));
            Assert.False(await store.ResolveReviewUploadAttemptAsync(attempt.Id, 900, clock.UtcNow, ct));
            Assert.True(await store.ResolveReviewUploadAttemptAsync(attempt.Id, 900, clock.UtcNow.AddMinutes(6), ct));
            Assert.Contains(await store.ListAuditAsync(20, ct), entry => entry.Action == "blind.upload.reconciled");
            var secondAttempt = await store.BeginReviewUploadAsync(id, 101, 901, clock.UtcNow.AddMinutes(6), ct);
            Assert.NotNull(secondAttempt);
            await store.FinishReviewUploadAsync(secondAttempt.Value, 123, clock.UtcNow.AddMinutes(6), ct);
            Assert.True(await store.ResolveReviewUploadAttemptAsync(secondAttempt.Value, 900, clock.UtcNow.AddMinutes(12), ct));
            Assert.Null(await store.BeginReviewUploadAsync(id, 101, 900, clock.UtcNow.AddMinutes(12), ct));
            var copy = Assert.Single(await store.GetDueReviewCopiesAsync(clock.UtcNow.AddHours(47), ct));
            await store.FinishReviewCopyAsync(copy.Id, true, clock.UtcNow.AddHours(47), ct);
            // Once the copy is removed, a fresh attempt can be registered.
            Assert.NotNull(await store.BeginReviewUploadAsync(id, 101, 900, clock.UtcNow.AddMinutes(12), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Forbidden_blind_reviewer_allows_next_reviewer_without_leaving_a_lock()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-forbidden-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new SystemClock();
            var blind = new BlindExchangeService(store, clock, new BlindExchangeOptions { Enabled = true }, [900, 901]);
            await blind.InviteAsync(900, 101, ct);
            await blind.InviteAsync(900, 102, ct);
            await blind.AcceptInviteAsync(101, true, ct);
            var id = (await blind.AcceptInviteAsync(102, true, ct))!.Value;
            var command = new PhotoCommand(new BottleService(clock, store, store, store, store, store), store, store,
                NullLogger<PhotoCommand>.Instance, blindExchange: blind,
                adminOptions: Options.Create(new AdminOptions { AdminUserIds = [900, 901] }));
            using var bitmap = new SKBitmap(32, 32);
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            using var transport = new TelegramTransport { DownloadBytes = encoded.ToArray(), ForbidFirstPhoto = true };
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await command.HandleAsync(telegram, new Message
            {
                Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private },
                From = new User { Id = 101, FirstName = "test" }, Caption = $"/blind_photo {id:D}",
                Photo = [new PhotoSize { FileId = "original", FileUniqueId = "unique", Width = 32, Height = 32 }]
            }, ct);
            Assert.Equal(2, transport.PhotoAttempts);
            Assert.Equal("Pending", (await blind.GetCurrentAsync(101, ct))!.OwnPhotoStatus);
            Assert.Empty(await store.ListReviewUploadAttemptsAsync(ct));
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await db.OpenAsync(ct);
            await using var query = db.CreateCommand();
            query.CommandText = "SELECT ChatId FROM BlindReviewCopies WHERE ExchangeId=$e AND UserId=101";
            query.Parameters.AddWithValue("$e", id.ToString("D"));
            Assert.Equal(901L, await query.ExecuteScalarAsync(ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Blind_withdrawal_during_upload_deletes_uncommitted_review_message()
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-race-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new SystemClock();
            var blind = new BlindExchangeService(store, clock, new BlindExchangeOptions { Enabled = true }, [900]);
            await blind.InviteAsync(900, 101, ct);
            await blind.InviteAsync(900, 102, ct);
            await blind.AcceptInviteAsync(101, true, ct);
            var id = (await blind.AcceptInviteAsync(102, true, ct))!.Value;
            var photo = new PhotoCommand(new BottleService(clock, store, store, store, store, store), store, store,
                NullLogger<PhotoCommand>.Instance, blindExchange: blind,
                adminOptions: Options.Create(new AdminOptions { AdminUserIds = [900] }));
            using var bitmap = new SKBitmap(32, 32);
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            using var transport = new TelegramTransport
            {
                DownloadBytes = encoded.ToArray(),
                OnReviewUpload = () => blind.WithdrawAsync(101, id, ct)
            };
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            await photo.HandleAsync(telegram, new Message
            {
                Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private },
                From = new User { Id = 101, FirstName = "test" }, Caption = $"/blind_photo {id:D}",
                Photo = [new PhotoSize { FileId = "original", FileUniqueId = "unique", Width = 32, Height = 32 }]
            }, ct);
            Assert.Equal((900L, 1), Assert.Single(transport.DeletedMessages));
            Assert.False(await store.CanSubmitPhotoAsync(id, 101, clock.UtcNow, ct));
            Assert.Empty(await blind.ListReviewQueueAsync(900, ct));
            Assert.Empty(await store.ListReviewUploadAttemptsAsync(ct));
            Assert.Empty(await store.GetDueReviewCopiesAsync(clock.UtcNow.AddHours(1), ct));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Telegram_admin_can_review_feedback_without_allowing_users_to_resolve_it()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-feedback-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "test.db"), Pooling = false
            }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var admin = new AdminService(store, store, store, new SystemClock());
            var id = await admin.SubmitFeedbackAsync(101, "suggestion", "测试建议", ct);
            var handler = new AdminCallbackCommand(admin, Options.Create(new AdminOptions { AdminUserIds = [900] }));
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationManager(), [], [handler], store, telegram);
            var updateId = 1;
            async Task Click(long user, string data)
            {
                await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, CallbackQuery = new CallbackQuery
                {
                    Id = Guid.NewGuid().ToString(), Data = data, From = new User { Id = user, FirstName = "test" },
                    Message = new Message { Id = 1, Chat = new Chat { Id = user, Type = ChatType.Private } }
                } }, ct);
            }
            await Click(101, $"admin.feedback.resolve:{id}");
            Assert.Single(await admin.ListFeedbackAsync(1, 10, true, ct));
            await Click(900, "admin.feedback");
            Assert.Contains(transport.Messages, m => m.ChatId == 900 && m.Text.Contains("测试建议"));
            await Click(900, $"admin.feedback.resolve:{id}");
            Assert.Empty(await admin.ListFeedbackAsync(1, 10, true, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Blind_callbacks_require_both_confirmations_and_authorized_review()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-blind-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "test.db"), Pooling = false
            }.ToString();
            var store = new SqliteStore(connection);
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var clock = new SystemClock();
            var blind = new BlindExchangeService(store, clock, new BlindExchangeOptions
            { Enabled = true, ManualReviewOperationsConfirmed = true, ParticipantPortalUrl = "https://exchange.driftbottle.org/exchange" }, [900]);
            await blind.InviteAsync(900, 101, ct);
            await blind.InviteAsync(900, 102, ct);
            var bottles = new BottleService(clock, store, store, store, store, store);
            var conversations = new ConversationService(clock, store, store, store, store, store, store, store);
            var admin = new AdminService(store, store, store, clock);
            var options = Options.Create(new AdminOptions { AdminUserIds = [900] });
            var callback = new CallbackCommand(bottles, conversations, store,
                new Application.Risk.ModerationService(clock, store, store, store, store, store), admin, blindExchange: blind);
            var adminCallback = new AdminCallbackCommand(admin, options, blind);
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationManager(), [], [callback, adminCallback], store, telegram);
            var updateId = 1;
            async Task Click(long user, string data)
            {
                await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, CallbackQuery = new CallbackQuery
                {
                    Id = Guid.NewGuid().ToString(), Data = data, From = new User { Id = user, FirstName = "test" },
                    Message = new Message { Id = 1, Chat = new Chat { Id = user, Type = ChatType.Private } }
                } }, ct);
            }
            await Click(101, "blind.accept.v2");
            Assert.Null(await blind.GetCurrentAsync(101, ct));
            await Click(101, "ba3:" + await blind.GetInviteTokenAsync(101, ct));
            await Click(102, "ba3:" + await blind.GetInviteTokenAsync(102, ct));
            var id = (await blind.GetCurrentAsync(101, ct))!.Id;
            await blind.SubmitPhotoAsync(id, 101, "safe-a", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(TelegramTransport.ReviewJpeg)), ct);
            await blind.SubmitPhotoAsync(id, 102, "safe-b", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(TelegramTransport.ReviewJpegB)), ct);
            await Click(900, $"bxpr:{id:D}:101");
            Assert.DoesNotContain(transport.Callbacks, data => data.StartsWith("bxok2:", StringComparison.Ordinal));
            await Click(101, "admin.blind-photos");
            Assert.Empty(transport.Photos);
            await Click(900, "admin.blind-photos");
            Assert.Equal(2, transport.Photos.Count);
            var previewAudit = (await admin.ListAuditAsync(100, ct)).Where(a => a.Action == "blind.photo.preview").ToArray();
            Assert.Equal(2, previewAudit.Length);
            Assert.All(previewAudit, entry => Assert.Equal(900, entry.AdminUserId));
            transport.Photos.Clear();
            transport.ResetPhotoAttempts(0);
            await Click(101, $"bxcf2:{id}:101");
            Assert.Equal("Pending", (await blind.GetCurrentAsync(101, ct))!.OwnPhotoStatus);
            await Click(900, $"bxcf2:{id}:101");
            Assert.Equal("Pending", (await blind.GetCurrentAsync(101, ct))!.OwnPhotoStatus);
            foreach (var user in new long[] { 101, 102 })
            {
                await Click(900, $"bxpr:{id:D}:{user}");
                foreach (var step in new[] { "o", "p", "a", "c" })
                {
                    var check = transport.Callbacks.Last(data => data.StartsWith($"bxc:{step}:", StringComparison.Ordinal));
                    await Click(900, check);
                }
                var approval = transport.Callbacks.Last(data => data.StartsWith("bxok2:", StringComparison.Ordinal));
                await Click(900, "bxok:" + approval[6..]);
                Assert.Equal("Pending", (await blind.GetCurrentAsync(user, ct))!.OwnPhotoStatus);
                await Click(901, approval);
                await Click(900, approval);
                await Click(900, approval);
            }
            Assert.Equal("Ready", (await blind.GetCurrentAsync(101, ct))!.Status);
            await Click(101, $"bxrv:{id}");
            Assert.Empty(await store.GetDueDeliveriesAsync(clock.UtcNow, 10, ct));
            await Click(102, $"bxrv:{id}");
            Assert.Equal(2, (await store.GetDueDeliveriesAsync(clock.UtcNow, 10, ct)).Count);
            Assert.Contains(transport.Messages, m => m.ChatId == 101 && m.Text.Contains("只有双方都确认"));
            var dispatcher = new NotificationDispatcher(store, store, new NightSeaService(store, clock), store, store, store,
                Options.Create(new BlindExchangeOptions { Enabled = true, ParticipantPortalUrl = "https://exchange.driftbottle.org/exchange" }), new ConfigurationManager(),
                NullLogger<NotificationDispatcher>.Instance, telegram);
            await dispatcher.DispatchBlindExchangeDeliveriesAsync(ct);
            Assert.Empty(transport.Photos);
            Assert.Empty(await store.GetDueDeliveriesAsync(clock.UtcNow, 10, ct));
            Assert.Contains(transport.Messages, m => m.ChatId == 101 && m.Text.Contains("安全查看入口"));
            Assert.Contains(transport.Messages, m => m.ChatId == 102 && m.Text.Contains("安全查看入口"));
            var attempts = transport.PhotoAttempts;
            await dispatcher.DispatchBlindExchangeDeliveriesAsync(ct);
            Assert.Equal(attempts, transport.PhotoAttempts);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Night_sea_workflow_requires_consent_and_respects_open_window()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-night-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "test.db"), Pooling = false
            }.ToString());
            await store.InitializeAsync();
            var clock = new MutableClock { UtcNow = new DateTimeOffset(2026, 6, 30, 15, 0, 0, TimeSpan.Zero) };
            var night = new NightSeaService(store, clock);
            var bottles = new BottleService(clock, store, store, store, store, store, nightSea: night);
            var conversations = new ConversationService(clock, store, store, store, store, store, store, store);
            var admin = new AdminService(store, store, store, clock);
            ITelegramCommand[] commands = [new StartCommand(store), new MenuCommand(bottles, store, Options.Create(new BottleOptions()), store, night),
                new ComposeTextCommand(bottles, conversations, store, admin, Options.Create(new AdminOptions()), store)];
            var callbacks = new CallbackCommand(bottles, conversations, store,
                new Application.Risk.ModerationService(clock, store, store, store, store, store), admin, nightSea: night);
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationManager(), commands, [callbacks], store, telegram);
            var ct = CancellationToken.None;
            var updateId = 1;
            async Task Send(long user, string text)
            {
                var id = updateId++;
                await worker.HandleUpdateAsync(telegram, new Update { Id = id, Message = new Message
                {
                    Id = id, Chat = new Chat { Id = user, Type = ChatType.Private },
                    From = new User { Id = user, FirstName = "test" }, Text = text
                } }, ct);
            }
            async Task Confirm(long user)
            {
                await Send(user, BotMenus.NightSea);
                var token = await store.CreateAgeChallengeAsync(user, clock.UtcNow, ct);
                await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, CallbackQuery = new CallbackQuery
                {
                    Id = Guid.NewGuid().ToString(), Data = $"night.age:{token:D}", From = new User { Id = user, FirstName = "test" },
                    Message = new Message { Id = 1, Chat = new Chat { Id = user, Type = ChatType.Private } }
                } }, ct);
            }
            await Send(101, "/start");
            await Send(102, "/start");
            await Confirm(103);
            await Send(103, BotMenus.NightSeaSubscribe);
            await store.SaveAsync(new Application.Users.UserState { UserId = 103, IsProvidingFeedback = true }, ct);
            await Send(103, BotMenus.NightSeaUnsubscribe);
            Assert.False(await store.IsReminderActiveAsync(103, clock.UtcNow, ct));
            Assert.True((await store.GetAsync(103, ct)).IsProvidingFeedback);
            await Send(104, BotMenus.NightSeaUnsubscribe);
            Assert.Contains(transport.Messages, m => m.ChatId == 104 && m.Text.Contains("已取消开海提醒"));
            await Send(104, BotMenus.NightSeaSubscribe);
            Assert.False(await night.HasAdultConsentAsync(104, ct));
            foreach (var (user, state) in new[]
            {
                (105L, new Application.Users.UserState { UserId = 105, IsReplying = true, ReplyDraft = "reply" }),
                (106L, new Application.Users.UserState { UserId = 106, IsContinuingStory = true, StoryDraft = "story" })
            })
            {
                await Confirm(user);
                await Send(user, BotMenus.NightSeaSubscribe);
                await store.SaveAsync(state, ct);
                await Send(user, BotMenus.NightSeaUnsubscribe);
                Assert.False(await store.IsReminderActiveAsync(user, clock.UtcNow, ct));
                var after = await store.GetAsync(user, ct);
                Assert.Equal(state.ReplyDraft, after.ReplyDraft);
                Assert.Equal(state.StoryDraft, after.StoryDraft);
                Assert.Equal(state.IsReplying, after.IsReplying);
                Assert.Equal(state.IsContinuingStory, after.IsContinuingStory);
            }
            await Send(101, BotMenus.NightSea);
            Assert.False(await night.HasAdultConsentAsync(101, ct));
            Assert.Contains(transport.Messages, m => m.ChatId == 101 && m.Text.Contains("18 周岁"));
            await Confirm(101);
            await Send(101, BotMenus.NightSeaCompose);
            await Send(101, "夜海瓶子");
            var nightDraft = (await store.GetAsync(101, ct)).ComposeDraftId!.Value;
            await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, CallbackQuery = new CallbackQuery
            {
                Id = Guid.NewGuid().ToString(), Data = $"dp:{nightDraft:D}", From = new User { Id = 101 },
                Message = new Message { Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private } }
            } }, ct);
            Assert.True(Assert.Single(await store.ListByAuthorAsync(101, 0, 10, ct)).IsNightSea);
            await Confirm(102);
            await Send(102, BotMenus.NightSeaPickup);
            var bottle = Assert.Single(await store.ListByAuthorAsync(101, 0, 10, ct));
            Assert.True(await store.HasPickedAsync(102, bottle.Id, ct));
            var oldChallenge = await store.CreateAgeChallengeAsync(102, clock.UtcNow, ct);
            await Send(102, BotMenus.NightSeaRevoke);
            Assert.False(await night.HasAdultConsentAsync(102, ct));
            await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, CallbackQuery = new CallbackQuery
            {
                Id = Guid.NewGuid().ToString(), Data = $"night.age:{oldChallenge:D}", From = new User { Id = 102 },
                Message = new Message { Id = 1, Chat = new Chat { Id = 102, Type = ChatType.Private } }
            } }, ct);
            Assert.False(await night.HasAdultConsentAsync(102, ct));
            clock.UtcNow = new DateTimeOffset(2026, 6, 30, 19, 0, 0, TimeSpan.Zero);
            await Send(102, BotMenus.NightSeaPickup);
            Assert.Contains(transport.Messages, m => m.ChatId == 102 && m.Text.Contains("23:00 至次日 03:00"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class MutableClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }

    [Fact]
    public async Task Story_workflow_uses_real_commands_and_rejects_duplicate_submit_safely()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-story-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "test.db"), Pooling = false
            }.ToString());
            await store.InitializeAsync();
            var clock = new SystemClock();
            var bottles = new BottleService(clock, store, store, store, store, store);
            var stories = new StoryService(store, store, clock, store, store, store);
            var conversations = new ConversationService(clock, store, store, store, store, store, store, store);
            var admin = new AdminService(store, store, store, clock);
            var options = Options.Create(new AdminOptions());
            ITelegramCommand[] commands = [new StartCommand(store),
                new MenuCommand(bottles, store, Options.Create(new BottleOptions()), store, stories: stories),
                new ComposeTextCommand(bottles, conversations, store, admin, options, store, stories)];
            var callbacks = new CallbackCommand(bottles, conversations, store,
                new Application.Risk.ModerationService(clock, store, store, store, store, store), admin, stories: stories);
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationManager(), commands, [callbacks], store, telegram);
            var ct = CancellationToken.None;
            var updateId = 1;
            foreach (var (user, text) in new[]
            {
                (101, "/start"), (102, "/start"), (101, BotMenus.StartStoryCompose),
                (101, "故事开头")
            })
            {
                await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, Message = new Message
                {
                    Id = updateId, Chat = new Chat { Id = user, Type = ChatType.Private },
                    From = new User { Id = user, FirstName = "test" }, Text = text
                } }, ct);
            }
            var composeDraft = (await store.GetAsync(101, ct)).ComposeDraftId!.Value;
            await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, CallbackQuery = new CallbackQuery
            {
                Id = Guid.NewGuid().ToString(), Data = $"dp:{composeDraft:D}", From = new User { Id = 101 },
                Message = new Message { Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private } }
            } }, ct);
            await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, Message = new Message
            {
                Id = updateId, Chat = new Chat { Id = 102, Type = ChatType.Private }, From = new User { Id = 102 }, Text = BotMenus.Pickup
            } }, ct);
            var bottle = Assert.Single(await store.ListByAuthorAsync(101, 0, 10, ct));
            Assert.True(bottle.IsStoryBottle);
            Assert.True(await store.HasPickedAsync(102, bottle.Id, ct));
            async Task Click(string data)
            {
                await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, CallbackQuery = new CallbackQuery
                {
                    Id = Guid.NewGuid().ToString(), Data = data, From = new User { Id = 102, FirstName = "test" },
                    Message = new Message { Id = 1, Chat = new Chat { Id = 102, Type = ChatType.Private } }
                } }, ct);
            }
            await Click($"story.continue:{bottle.Id}");
            var draftId = Assert.IsType<Guid>((await store.GetAsync(102, ct)).StoryDraftId);
            await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, Message = new Message
            {
                Id = 100, Chat = new Chat { Id = 102, Type = ChatType.Private },
                From = new User { Id = 102, FirstName = "test" }, Text = "续写一段"
            } }, ct);
            await Click($"sp:{draftId:D}");
            Assert.Contains(transport.Messages, item => item.ChatId == 102 && item.Text.Contains("最新故事"));
            Assert.Contains(transport.Messages, item => item.ChatId == 102 && item.Text.Contains("续写一段"));
            await Click($"sv:{draftId:D}:1");
            Assert.Equal(1, (await store.GetAsync(102, ct)).StoryDraftSegmentCount);
            await Click($"ss:{draftId}");
            await Click($"ss:{draftId}");
            var story = Assert.IsType<StorySnapshot>(await store.GetAsync(bottle.Id, clock.UtcNow, ct));
            Assert.Equal(2, story.Segments.Count);
            Assert.Equal("续写一段", story.Segments[1].Content);
            Assert.Contains(transport.Messages, item => item.ChatId == 102 && item.Text.Contains("续写已加入"));
            for (var user = 103; user <= 105; user++)
            {
                await store.RecordPickupAsync(user, bottle.Id, clock.UtcNow, ct);
                await store.AppendAsync(bottle.Id, user, "续段", clock.UtcNow, ct);
            }
            await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, Message = new Message
            {
                Id = 101, Chat = new Chat { Id = 102, Type = ChatType.Private },
                From = new User { Id = 102 }, Text = BotMenus.MyStories
            } }, ct);
            Assert.Contains(transport.Messages, item => item.ChatId == 102 && item.Text.Contains("我的完结接龙"));
            await Click($"stories.page:1");
            await Click($"story.view:{bottle.Id:D}");
            Assert.Contains(transport.Messages, item => item.ChatId == 102 && item.Text.Contains("接龙故事完整记录"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Private_users_can_publish_and_pick_through_real_commands()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-bot-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "test.db"), Pooling = false
            }.ToString());
            await store.InitializeAsync();
            var clock = new SystemClock();
            var night = new NightSeaService(store, clock);
            var bottles = new BottleService(clock, store, store, store, store, store, nightSea: night);
            var conversations = new ConversationService(clock, store, store, store, store, store, store, store);
            var admin = new AdminService(store, store, store, clock);
            var options = Options.Create(new AdminOptions());
            ITelegramCommand[] commands = [new StartCommand(store),
                new MenuCommand(bottles, store, Options.Create(new BottleOptions()), store, night),
                new ComposeTextCommand(bottles, conversations, store, admin, options, store)];
            using var transport = new TelegramTransport();
            using var http = new HttpClient(transport);
            var telegram = new TelegramBotClient("123456:local_test_token", http);
            var callbacks = new CallbackCommand(bottles, conversations, store,
                new Application.Risk.ModerationService(clock, store, store, store, store, store), admin);
            var worker = new Worker(NullLogger<Worker>.Instance, new ConfigurationManager(), commands, [callbacks], store, telegram);
            var ct = CancellationToken.None;
            var updateId = 1;
            foreach (var (user, text) in new[]
            {
                (101, "/start"), (102, "/start"), (101, BotMenus.StartCompose),
                (101, "离线冒烟瓶")
            })
            {
                var message = new Message
                {
                    Id = updateId, Chat = new Chat { Id = user, Type = ChatType.Private },
                    From = new User { Id = user, FirstName = "test" }, Text = text
                };
                await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, Message = message }, ct);
            }
            var composeDraft = (await store.GetAsync(101, ct)).ComposeDraftId!.Value;
            await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, CallbackQuery = new CallbackQuery
            {
                Id = Guid.NewGuid().ToString(), Data = $"dp:{composeDraft:D}", From = new User { Id = 101 },
                Message = new Message { Id = 1, Chat = new Chat { Id = 101, Type = ChatType.Private } }
            } }, ct);
            await worker.HandleUpdateAsync(telegram, new Update { Id = updateId++, Message = new Message
            {
                Id = updateId, Chat = new Chat { Id = 102, Type = ChatType.Private }, From = new User { Id = 102 }, Text = BotMenus.Pickup
            } }, ct);
            var bottle = Assert.Single(await store.ListByAuthorAsync(101, 0, 10, ct));
            Assert.Equal("离线冒烟瓶", bottle.Content);
            Assert.True(await store.HasPickedAsync(102, bottle.Id, ct));
            Assert.Equal(2, (await store.GetAsync(102, ct)).PickupQuota);
            Assert.Contains(transport.Messages, item => item.ChatId == 102 && item.Text.Contains("离线冒烟瓶"));
            Assert.All(transport.Messages, item => Assert.Contains(item.ChatId, new long[] { 101, 102 }));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class TelegramTransport : HttpMessageHandler
    {
        public static readonly byte[] ReviewJpeg = [0xff, 0xd8, 0xff, 0xd9];
        public static readonly byte[] ReviewJpegB = [0xff, 0xd8, 0x01, 0xff, 0xd9];
        public List<(long ChatId, string Text)> Messages { get; } = [];
        public List<string> Callbacks { get; } = [];
        public List<(long ChatId, string FileId)> Photos { get; } = [];
        public int FailPhotoAttempt { get; private set; }
        public bool ForbidFirstPhoto { get; init; }
        public int PhotoAttempts { get; private set; }
        public void ResetPhotoAttempts(int failAt) { PhotoAttempts = 0; FailPhotoAttempt = failAt; }
        public byte[]? DownloadBytes { get; init; }
        public int DownloadAttempts { get; private set; }
        public Func<Task>? OnReviewUpload { get; init; }
        public bool ExpireCallbacks { get; init; }
        public bool FailSendMessage { get; set; }
        public List<(long ChatId, int MessageId)> DeletedMessages { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/deleteMessage", StringComparison.Ordinal))
            {
                using var deleteJson = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                DeletedMessages.Add((deleteJson.RootElement.GetProperty("chat_id").GetInt64(), deleteJson.RootElement.GetProperty("message_id").GetInt32()));
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"ok\":true,\"result\":true}", Encoding.UTF8, "application/json") };
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/getFile", StringComparison.Ordinal) && DownloadBytes is not null)
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"ok\":true,\"result\":{\"file_id\":\"original\",\"file_unique_id\":\"unique\",\"file_path\":\"photos/test.png\"}}", Encoding.UTF8, "application/json") };
            if (request.RequestUri.AbsolutePath.EndsWith("/getFile", StringComparison.Ordinal))
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                var suffix = body.Contains("safe-b", StringComparison.Ordinal) ? "b" : "a";
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent($"{{\"ok\":true,\"result\":{{\"file_id\":\"safe\",\"file_unique_id\":\"unique\",\"file_path\":\"documents/review-{suffix}.jpg\"}}}}", Encoding.UTF8, "application/json") };
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/documents/review-a.jpg", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ReviewJpeg) };
            if (request.RequestUri.AbsolutePath.EndsWith("/documents/review-b.jpg", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ReviewJpegB) };
            if (request.RequestUri.AbsolutePath.EndsWith("/photos/test.png", StringComparison.Ordinal) && DownloadBytes is not null)
            {
                DownloadAttempts++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(DownloadBytes) };
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/editMessageReplyMarkup", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1,\"date\":1,\"chat\":{\"id\":1,\"type\":\"private\"}}}", Encoding.UTF8, "application/json") };
            if (request.RequestUri.AbsolutePath.EndsWith("/answerCallbackQuery", StringComparison.Ordinal))
            {
                if (ExpireCallbacks)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    { Content = new StringContent("{\"ok\":false,\"error_code\":400,\"description\":\"Bad Request: query is too old and response timeout expired or query ID is invalid\"}", Encoding.UTF8, "application/json") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":true}", Encoding.UTF8, "application/json") };
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/sendPhoto", StringComparison.Ordinal) ||
                request.RequestUri.AbsolutePath.EndsWith("/sendDocument", StringComparison.Ordinal))
            {
                PhotoAttempts++;
                if (ForbidFirstPhoto && PhotoAttempts == 1)
                    return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    { Content = new StringContent("{\"ok\":false,\"error_code\":403,\"description\":\"Forbidden: bot was blocked by the user\"}", Encoding.UTF8, "application/json") };
                if (PhotoAttempts == FailPhotoAttempt) throw new HttpRequestException("Simulated ambiguous delivery failure.");
                if (request.Content is MultipartFormDataContent multipart)
                {
                    var chatPart = multipart.Single(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "chat_id");
                    var reviewerId = long.Parse(await chatPart.ReadAsStringAsync(ct));
                    Photos.Add((reviewerId, "sanitized"));
                    if (OnReviewUpload is not null) await OnReviewUpload();
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent($"{{\"ok\":true,\"result\":{{\"message_id\":{PhotoAttempts},\"date\":1,\"chat\":{{\"id\":{reviewerId},\"type\":\"private\"}},\"document\":{{\"file_id\":\"safe\",\"file_unique_id\":\"safe-u\"}}}}}}", Encoding.UTF8, "application/json") };
                }
                using var photoJson = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var photo = photoJson.RootElement;
                var chatId = photo.GetProperty("chat_id").GetInt64();
                Photos.Add((chatId, photo.GetProperty(photo.TryGetProperty("document", out _) ? "document" : "photo").GetString()!));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"ok\":true,\"result\":{{\"message_id\":1,\"date\":1,\"chat\":{{\"id\":{chatId},\"type\":\"private\"}}}}}}", Encoding.UTF8, "application/json")
                };
            }
            if (!request.RequestUri!.AbsolutePath.EndsWith("/sendMessage", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected Telegram request.");
            if (FailSendMessage) throw new HttpRequestException("Simulated message delivery failure.");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = json.RootElement;
            var chat = root.GetProperty("chat_id").GetInt64();
            var text = root.GetProperty("text").GetString()!;
            if (root.TryGetProperty("reply_markup", out var markup) && markup.TryGetProperty("inline_keyboard", out var keyboard))
                foreach (var row in keyboard.EnumerateArray())
                    foreach (var button in row.EnumerateArray())
                        if (button.TryGetProperty("callback_data", out var data)) Callbacks.Add(data.GetString()!);
            Messages.Add((chat, text));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"ok\":true,\"result\":{{\"message_id\":{Messages.Count},\"date\":1,\"chat\":{{\"id\":{chat},\"type\":\"private\"}}}}}}", Encoding.UTF8, "application/json")
            };
        }
    }
}
