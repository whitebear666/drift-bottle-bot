using Bot.Commands;
using Bot.Telegram;
using Telegram.Bot.Types;

namespace Test;

public sealed class CallbackRoutingTests
{
    [Fact]
    public void Story_review_buttons_reach_admin_handler_and_fit_telegram_limit()
    {
        var buttons = TelegramButtons.AdminStoryReport(long.MaxValue, "5.7FFFFFFFFFFFFFFF.7FFFFFFFFFFFFFFF")
            .InlineKeyboard.SelectMany(row => row).ToArray();
        var command = new AdminCallbackCommand(null!, Microsoft.Extensions.Options.Options.Create(new Bot.Moderation.AdminOptions()));
        Assert.Equal(2, buttons.Length);
        Assert.All(buttons, button =>
        {
            Assert.NotNull(button.CallbackData);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(button.CallbackData!) <= 64);
            Assert.True(command.CanHandle(new CallbackQuery { Data = button.CallbackData }));
        });
    }

    [Fact]
    public void Reply_buttons_are_bound_to_the_draft_and_routed_to_the_callback_handler()
    {
        var draftId = Guid.NewGuid();
        var buttons = TelegramButtons.ReplySendCancel(draftId).InlineKeyboard.SelectMany(row => row).ToArray();
        var command = new CallbackCommand(null!, null!, null!, null!, null!);
        Assert.Equal(new[] { $"rs:{draftId:D}", $"rc:{draftId:D}" }, buttons.Select(button => button.CallbackData));
        Assert.All(buttons, button => Assert.True(command.CanHandle(new CallbackQuery { Data = button.CallbackData })));
    }

    [Theory]
    [InlineData("reports")]
    [InlineData("photos")]
    [InlineData("messages")]
    [InlineData("stories")]
    [InlineData("feedback")]
    public void Admin_queue_navigation_reaches_admin_handler(string queue)
    {
        var buttons = TelegramButtons.AdminQueuePage(queue, 2, true).InlineKeyboard.SelectMany(row => row).ToArray();
        var command = new AdminCallbackCommand(null!, Microsoft.Extensions.Options.Options.Create(new Bot.Moderation.AdminOptions()));
        Assert.Contains(buttons, button => button.CallbackData == $"admin.queue:{queue}:1");
        Assert.Contains(buttons, button => button.CallbackData == $"admin.queue:{queue}:3");
        Assert.All(buttons, button => Assert.True(command.CanHandle(new CallbackQuery { Data = button.CallbackData })));
    }

    [Theory]
    [InlineData("story.report:123")]
    [InlineData("sr:123:1")]
    [InlineData("srr:minor:123:1")]
    [InlineData("story.read:123")]
    [InlineData("story.continue:123")]
    [InlineData("story.view:123")]
    [InlineData("sp:123")]
    [InlineData("sv:123:2")]
    [InlineData("bxrm:123")]
    [InlineData("bxrp:m:123")]
    public void Story_and_risk_buttons_reach_callback_handler(string data)
    {
        var command = new CallbackCommand(null!, null!, null!, null!, null!);
        Assert.True(command.CanHandle(new CallbackQuery { Data = data }));
    }
}
