using Bot.Telegram;

namespace Test;

public sealed class CallbackRateLimitPolicyTests
{
    [Fact]
    public void Only_valid_block_actions_bypass_general_traffic_limit()
    {
        var id = Guid.NewGuid();
        foreach (var prefix in new[] { "thread.block.confirm", "thread.block", "ubp", "bottle.block" })
        {
            var data = $"{prefix}:{id:D}";
            Assert.True(CallbackRateLimitPolicy.IsSafetyBlockPath(data));
            Assert.Equal("blocks", CallbackRateLimitPolicy.For(data).Action);
            Assert.False(CallbackRateLimitPolicy.IsSafetyBlockPath($"{prefix}:{Guid.Empty:D}"));
            Assert.False(CallbackRateLimitPolicy.IsSafetyBlockPath(data + ":extra"));
        }
        Assert.False(CallbackRateLimitPolicy.IsSafetyBlockPath("ubp:invalid"));
        Assert.False(CallbackRateLimitPolicy.IsSafetyBlockPath($"todo.block:{id:D}"));
    }

    [Fact]
    public void Serious_reports_and_navigation_have_separate_bounded_limits()
    {
        var id = Guid.NewGuid();
        foreach (var data in new[] { $"br:{id:D}:minor", $"mr:{id:D}:violence", $"srr:{id:D}:2:minor", $"bxrp:c:{id:D}" })
        {
            Assert.True(CallbackRateLimitPolicy.IsUrgentReportPath(data));
            Assert.Equal(new CallbackRateLimitRule("urgent-report", 30, TimeSpan.FromDays(1)), CallbackRateLimitPolicy.For(data));
        }
        foreach (var data in new[] { $"bottle.report:{id:D}", $"message.report:{id:D}", $"story.report:{id:D}", $"sr:{id:D}:2", $"bxrm:{id:D}" })
        {
            Assert.True(CallbackRateLimitPolicy.IsUrgentReportPath(data));
            Assert.Equal("report-navigation", CallbackRateLimitPolicy.For(data).Action);
        }
        foreach (var data in new[] { $"br:{id:D}:other", "br:invalid:minor", $"srr:{id:D}:9:minor", $"bxrp:m:{Guid.Empty:D}", "bottle.like:abc" })
            Assert.False(CallbackRateLimitPolicy.IsUrgentReportPath(data));
    }

    [Fact]
    public void Blind_withdrawal_has_an_independent_limit_and_rejects_malformed_bypass()
    {
        foreach (var data in new[] { "bw3:" + new string('a', 32), $"bxwd:{Guid.NewGuid():D}" })
        {
            Assert.True(CallbackRateLimitPolicy.IsBlindWithdrawal(data));
            Assert.Equal("blind-withdraw", CallbackRateLimitPolicy.For(data).Action);
        }
        Assert.False(CallbackRateLimitPolicy.IsBlindWithdrawal("bxwd:not-a-guid"));
        Assert.False(CallbackRateLimitPolicy.IsBlindWithdrawal($"bxwd:{Guid.Empty:D}"));
        Assert.False(CallbackRateLimitPolicy.IsBlindWithdrawal("blind.accept.v2"));
        Assert.False(CallbackRateLimitPolicy.IsBlindWithdrawal("blind.cancel-wait"));
        Assert.False(CallbackRateLimitPolicy.IsBlindWithdrawal("bw3:invalid"));
    }

    [Fact]
    public void Versioned_admin_report_buttons_are_routed_and_fit_telegram_limits()
    {
        var command = new Bot.Commands.AdminCallbackCommand(null!, Microsoft.Extensions.Options.Options.Create(new Bot.Moderation.AdminOptions()));
        var buttons = TelegramButtons.AdminReport(Guid.NewGuid(), long.MaxValue, int.MaxValue).InlineKeyboard.SelectMany(row => row).ToArray();
        var review = Assert.Single(buttons.Where(b => b.CallbackData?.StartsWith("ar2:") == true));
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(review.CallbackData!), 1, 64);
        Assert.True(command.CanHandle(new Telegram.Bot.Types.CallbackQuery { Data = review.CallbackData }));
        Assert.True(command.CanHandle(new Telegram.Bot.Types.CallbackQuery { Data = "arv:legacy" }));
    }

    [Fact]
    public void Every_report_and_block_callback_variant_uses_its_strict_action_bucket()
    {
        var cases = new (string Data, string Action, int Limit, TimeSpan Window)[]
        {
            ($"bottle.report:{Guid.NewGuid():D}", "report-navigation", 60, TimeSpan.FromHours(1)),
            ("bottle.report.todo:abc", "reports", 10, TimeSpan.FromDays(1)),
            ($"br:{Guid.NewGuid():D}:violence", "urgent-report", 30, TimeSpan.FromDays(1)),
            ($"story.continue:{Guid.NewGuid():D}", "story-actions", 10, TimeSpan.FromHours(1)),
            ($"ss:{Guid.NewGuid():D}", "story-actions", 10, TimeSpan.FromHours(1)),
            ($"sc:{Guid.NewGuid():D}", "story-actions", 10, TimeSpan.FromHours(1)),
            ($"sv:{Guid.NewGuid():D}:2", "story-actions", 10, TimeSpan.FromHours(1)),
            ($"sp:{Guid.NewGuid():D}", "story-view", 30, TimeSpan.FromHours(1)),
            ($"story.view:{Guid.NewGuid():D}", "story-view", 30, TimeSpan.FromHours(1)),
            ($"story.report:{Guid.NewGuid():D}", "report-navigation", 60, TimeSpan.FromHours(1)),
            ($"sr:{Guid.NewGuid():D}:1", "report-navigation", 60, TimeSpan.FromHours(1)),
            ($"srr:{Guid.NewGuid():D}:1:minor", "urgent-report", 30, TimeSpan.FromDays(1)),
            ("thread.report.todo:abc", "reports", 10, TimeSpan.FromDays(1)),
            ($"message.report:{Guid.NewGuid():D}", "report-navigation", 60, TimeSpan.FromHours(1)),
            ($"mr:{Guid.NewGuid():D}:minor", "urgent-report", 30, TimeSpan.FromDays(1)),
            ("todo.report:abc", "reports", 10, TimeSpan.FromDays(1)),
            ("todo.report.thread:abc", "reports", 10, TimeSpan.FromDays(1)),
            ("BOTTLE.REPORT:abc", "reports", 10, TimeSpan.FromDays(1)),
            ("bottle.block:abc", "blocks", 20, TimeSpan.FromDays(1)),
            ("bottle.block.todo:abc", "blocks", 20, TimeSpan.FromDays(1)),
            ("thread.block.confirm:abc", "blocks", 20, TimeSpan.FromDays(1)),
            ("thread.block:abc", "blocks", 20, TimeSpan.FromDays(1)),
            ("todo.block:abc", "blocks", 20, TimeSpan.FromDays(1)),
            ("todo.block.thread:abc", "blocks", 20, TimeSpan.FromDays(1)),
            ("user.block.permanent.confirm:abc", "blocks", 20, TimeSpan.FromDays(1)),
            ($"ubp:{Guid.NewGuid():D}", "blocks", 20, TimeSpan.FromDays(1)),
            ("bottle.like:abc", "likes", 60, TimeSpan.FromHours(1)),
            ("admin.dashboard", "callbacks", 120, TimeSpan.FromHours(1))
        };

        foreach (var item in cases)
        {
            var rule = CallbackRateLimitPolicy.For(item.Data);
            Assert.Equal(item.Action, rule.Action);
            Assert.Equal(item.Limit, rule.Limit);
            Assert.Equal(item.Window, rule.Window);
        }
    }

    [Fact]
    public void Only_story_pickups_offer_segment_reporting()
    {
        var id = Guid.NewGuid();
        var story = TelegramButtons.PickedBottleActions(id, true).InlineKeyboard.SelectMany(row => row);
        var regular = TelegramButtons.PickedBottleActions(id).InlineKeyboard.SelectMany(row => row);
        Assert.Contains(story, button => button.CallbackData == $"story.report:{id:D}");
        Assert.DoesNotContain(regular, button => button.CallbackData?.StartsWith("story.report:", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Message_report_reason_buttons_stay_within_telegram_callback_limit()
    {
        var threadId = Guid.NewGuid();
        var buttons = TelegramButtons.MessageReportReasons(Guid.NewGuid()).InlineKeyboard
            .Concat(TelegramButtons.BottleReportReasons(Guid.NewGuid()).InlineKeyboard)
            .Concat(TelegramButtons.PickedBottleActions(Guid.NewGuid(), true).InlineKeyboard)
            .Concat(TelegramButtons.StoryCompletedActions(Guid.NewGuid()).InlineKeyboard)
            .Concat(TelegramButtons.StoryDraftActions(Guid.NewGuid()).InlineKeyboard)
            .Concat(TelegramButtons.StoryVersionConfirmation(Guid.NewGuid(), 4).InlineKeyboard)
            .Concat(TelegramButtons.ReplySendCancel(Guid.NewGuid()).InlineKeyboard)
            .Concat(TelegramButtons.IncomingAnonymousMessage(threadId, Guid.NewGuid()).InlineKeyboard)
            .Concat(TelegramButtons.ConfirmBlock(threadId).InlineKeyboard)
            .Concat(TelegramButtons.AdminReport(Guid.NewGuid(), long.MaxValue).InlineKeyboard).SelectMany(row => row);
        Assert.All(buttons, button => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(button.CallbackData ?? ""), 1, 64));
    }

    [Fact]
    public void Blind_approval_and_consent_buttons_use_current_versions_and_fit_telegram_limits()
    {
        var id = Guid.NewGuid();
        var inviteToken = new string('a', 32);
        var consent = Assert.Single(TelegramButtons.BlindInvite(inviteToken).InlineKeyboard.SelectMany(row => row));
        Assert.Equal($"ba3:{inviteToken}", consent.CallbackData);
        var token = new string('A', 40);
        var review = TelegramButtons.ConfirmBlindReview(id, long.MaxValue, token).InlineKeyboard.SelectMany(row => row).ToArray();
        Assert.Contains(review, button => button.CallbackData == $"bxc:o:{token}");
        Assert.DoesNotContain(review, button => button.CallbackData == $"bxok2:{token}");
        Assert.DoesNotContain(review, button => button.CallbackData?.StartsWith("bxcf:", StringComparison.Ordinal) == true);
        Assert.All(review.Append(consent), button => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(button.CallbackData ?? ""), 1, 64));
    }
}
