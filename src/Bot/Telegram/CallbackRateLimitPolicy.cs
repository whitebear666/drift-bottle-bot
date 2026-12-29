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
        if (IsBlindWithdrawal(data))
            return new CallbackRateLimitRule("blind-withdraw", 20, TimeSpan.FromHours(1));
        if (IsUrgentReason(data))
            return new CallbackRateLimitRule("urgent-report", 30, TimeSpan.FromDays(1));
        if (IsReportNavigation(data))
            return new CallbackRateLimitRule("report-navigation", 60, TimeSpan.FromHours(1));
        if (StartsWithAny(data, "bottle.report:", "bottle.report.todo:", "br:", "thread.report", "message.report:", "mr:", "todo.report:", "todo.report.thread:", "bxrp:", "bxrm:", "story.report:", "sr:", "srr:"))
            return ReportRule;
        if (StartsWithAny(data, "story.continue:", "story.submit", "story.cancel", "ss:", "sc:", "sv:"))
            return new CallbackRateLimitRule("story-actions", 10, TimeSpan.FromHours(1));
        if (StartsWithAny(data, "story.view:", "story.read:", "stories.page:", "sp:"))
            return new CallbackRateLimitRule("story-view", 30, TimeSpan.FromHours(1));
        if (StartsWithAny(data, "bxrv:", "blind.accept", "ba3:"))
            return new CallbackRateLimitRule("blind-actions", 5, TimeSpan.FromHours(1));
        if (StartsWithAny(data, "bottle.block:", "bottle.block.todo:", "thread.block:", "thread.block.", "todo.block:", "todo.block.thread:", "user.block.permanent.confirm:", "ubp:"))
            return BlockRule;
        if (data.StartsWith("bottle.like:", StringComparison.OrdinalIgnoreCase))
            return LikeRule;
        return GeneralRule;
    }

    public static bool IsBlindWithdrawal(string? data)
        => (data?.StartsWith("bw3:", StringComparison.Ordinal) == true && data.Length == 36 && data[4..].All(Uri.IsHexDigit)) || (data?.StartsWith("bxwd:", StringComparison.Ordinal) == true &&
            Guid.TryParseExact(data[5..], "D", out var id) && id != Guid.Empty);

    // Only recognized report navigation and serious reasons bypass the general traffic bucket.
    public static bool IsUrgentReportPath(string? data)
        => data is not null && (IsUrgentReason(data) || IsReportNavigation(data));

    public static bool IsSafetyBlockPath(string? data)
    {
        if (string.IsNullOrEmpty(data)) return false;
        var parts = data.Split(':');
        return parts.Length == 2 && parts[0] is "thread.block.confirm" or "thread.block" or "ubp" or "bottle.block"
            && Guid.TryParseExact(parts[1], "D", out var id) && id != Guid.Empty;
    }

    private static bool IsReportNavigation(string? data)
    {
        if (string.IsNullOrEmpty(data)) return false;
        var parts = data.Split(':');
        if (parts.Length < 2 || !Guid.TryParseExact(parts[1], "D", out var id) || id == Guid.Empty) return false;
        return parts[0] switch
        {
            "bottle.report" or "message.report" or "story.report" or "bxrm" => parts.Length == 2,
            "sr" => parts.Length == 3 && int.TryParse(parts[2], out var sequence) && sequence is >= 1 and <= 5,
            _ => false
        };
    }

    private static bool IsUrgentReason(string data)
    {
        var parts = data.Split(':');
        if (parts.Length == 3 && parts[0] is "br" or "mr" &&
            Guid.TryParseExact(parts[1], "D", out var id) && id != Guid.Empty)
            return parts[2] is "minor" or "violence";
        if (parts.Length == 4 && parts[0] == "srr" && Guid.TryParseExact(parts[1], "D", out id) && id != Guid.Empty)
            return int.TryParse(parts[2], out var sequence) && sequence is >= 1 and <= 5 && parts[3] is "minor" or "violence";
        return parts.Length == 3 && parts[0] == "bxrp" && parts[1] is "m" or "c" &&
            Guid.TryParseExact(parts[2], "D", out id) && id != Guid.Empty;
    }

    private static bool StartsWithAny(string value, params string[] prefixes)
        => prefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
