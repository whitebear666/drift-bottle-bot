using Telegram.Bot.Exceptions;

namespace Bot.Telegram;

internal static class PollingBackoff
{
    public static TimeSpan Delay(int consecutiveFailures, Exception error)
    {
        var seconds = 5 * (1 << Math.Clamp(consecutiveFailures - 1, 0, 4));
        if (error is ApiRequestException { ErrorCode: 429, Parameters.RetryAfter: > 0 } limited)
            seconds = Math.Max(seconds, Math.Min(limited.Parameters!.RetryAfter!.Value, 86400));
        return TimeSpan.FromSeconds(seconds);
    }
}
