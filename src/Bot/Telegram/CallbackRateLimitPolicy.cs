namespace Bot.Telegram;

public sealed record CallbackRateLimitRule(string Action, int Limit, TimeSpan Window);

public static class CallbackRateLimitPolicy
{
    private static readonly CallbackRateLimitRule ReportRule = new("reports", 10, TimeSpan.FromDays(1));
    private static readonly CallbackRateLimitRule BlockRule = new("blocks", 20, TimeSpan.FromDays(1));
    private static readonly CallbackRateLimitRule LikeRule = new("likes", 60, TimeSpan.FromHours(1));
    private static readonly CallbackRateLimitRule GeneralRule = new("callbacks", 120, TimeSpan.FromHours(1));

    public static CallbackRateLimitRule For(string? callbackData)
    {
        var data = callbackData ?? "";
        if (StartsWithAny(data, "bottle.report:", "bottle.report.todo:", "thread.report", "todo.report:", "todo.report.thread:"))
            return ReportRule;
        if (StartsWithAny(data, "bottle.block:", "bottle.block.todo:", "thread.block:", "thread.block.", "todo.block:", "todo.block.thread:", "user.block.permanent.confirm:"))
            return BlockRule;
        if (data.StartsWith("bottle.like:", StringComparison.OrdinalIgnoreCase))
            return LikeRule;
        return GeneralRule;
    }

    private static bool StartsWithAny(string value, params string[] prefixes)
        => prefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
