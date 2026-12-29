using Api;

namespace Test;

public sealed class TelegramPhotoDownloaderTests
{
    [Fact]
    public async Task Slots_are_bounded_and_released_after_failure_or_cancellation()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var tasks = Enumerable.Range(0, 8).Select(_ => TelegramPhotoDownloader.WithSlotAsync(async ct =>
        {
            if (Interlocked.Increment(ref count) == 8) entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return [1];
        }, CancellationToken.None)).ToArray();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<PhotoDownloadBusyException>(() =>
                TelegramPhotoDownloader.WithSlotAsync(_ => Task.FromResult<byte[]>([1]), CancellationToken.None));
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(tasks);
        await Assert.ThrowsAsync<InvalidOperationException>(() => TelegramPhotoDownloader.WithSlotAsync(
            _ => throw new InvalidOperationException(), CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TelegramPhotoDownloader.WithSlotAsync(
            _ => Task.FromResult<byte[]>([1]), cancelled.Token));
        Assert.Equal(new byte[] { 2 }, await TelegramPhotoDownloader.WithSlotAsync(
            _ => Task.FromResult<byte[]>([2]), CancellationToken.None));
    }
}
