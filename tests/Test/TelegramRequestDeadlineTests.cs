using Bot.Telegram;

namespace Test;

public sealed class TelegramRequestDeadlineTests
{
    [Fact]
    public async Task Deadline_distinguishes_timeout_from_shutdown()
    {
        static async Task<int> Request(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 1;
        }
        await Assert.ThrowsAsync<TimeoutException>(() => TelegramRequestDeadline.RunAsync(Request,
            TimeSpan.FromMilliseconds(30), CancellationToken.None));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TelegramRequestDeadline.RunAsync(Request,
            TimeSpan.FromSeconds(1), stop.Token));
        Assert.Equal(7, await TelegramRequestDeadline.RunAsync(_ => Task.FromResult(7), TimeSpan.FromSeconds(1), CancellationToken.None));
    }
}
