using Bot.Telegram;

namespace Test;

public sealed class TelegramPhotoReaderTests
{
    [Fact]
    public async Task Download_deadline_is_retryable_but_caller_cancellation_is_preserved()
    {
        static async Task<int> Wait(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 0;
        }

        await Assert.ThrowsAsync<TimeoutException>(() => TelegramPhotoReader.WithDeadlineAsync(Wait,
            CancellationToken.None, TimeSpan.FromMilliseconds(30)));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TelegramPhotoReader.WithDeadlineAsync(Wait, cancelled.Token));
        Assert.Equal(42, await TelegramPhotoReader.WithDeadlineAsync(_ => Task.FromResult(42), CancellationToken.None));
    }
}
