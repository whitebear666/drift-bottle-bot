using Bot.Telegram;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;

namespace Test;

public sealed class PollingBackoffTests
{
    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(5, 80)]
    [InlineData(100, 80)]
    public void Repeated_failures_are_bounded(int failures, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), PollingBackoff.Delay(failures, new HttpRequestException()));

    [Fact]
    public void Telegram_rate_limit_respects_retry_after()
    {
        var error = new ApiRequestException("limited", 429, new ResponseParameters { RetryAfter = 120 });
        Assert.Equal(TimeSpan.FromSeconds(120), PollingBackoff.Delay(1, error));
        Assert.Equal(TimeSpan.FromSeconds(120), PollingBackoff.Delay(5, error));
    }
}
