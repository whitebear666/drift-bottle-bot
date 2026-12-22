using Bot.Telegram;

namespace Test;

public sealed class CallbackRateLimitPolicyTests
{
    [Fact]
    public void Every_report_and_block_callback_variant_uses_its_strict_action_bucket()
    {
        var cases = new (string Data, string Action, int Limit, TimeSpan Window)[]
        {
            ("bottle.report:abc", "reports", 10, TimeSpan.FromDays(1)),
            ("bottle.report.todo:abc", "reports", 10, TimeSpan.FromDays(1)),
            ("thread.report.todo:abc", "reports", 10, TimeSpan.FromDays(1)),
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
}
