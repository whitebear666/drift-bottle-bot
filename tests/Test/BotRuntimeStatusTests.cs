using Bot;

namespace Test;

public sealed class BotRuntimeStatusTests
{
    [Fact]
    public void Failed_update_remains_unready_until_that_update_recovers()
    {
        var status = new BotRuntimeStatus();
        status.MarkPollingStarted();
        status.MarkPollSucceeded();
        status.MarkUpdateFailed(42);
        var first = status.GetSnapshot();
        Assert.False(first.Ready);
        Assert.Equal(42, first.FailedUpdateId);
        Assert.Equal(1, first.FailedUpdateAttempts);
        Assert.NotNull(first.FailedUpdateSinceUtc);
        status.MarkUpdateFailed(42);
        status.MarkUpdateRecovered(41);
        status.MarkPollSucceeded();
        Assert.False(status.GetSnapshot().Ready);
        Assert.Equal(2, status.GetSnapshot().FailedUpdateAttempts);
        Assert.Equal(first.FailedUpdateSinceUtc, status.GetSnapshot().FailedUpdateSinceUtc);
        status.MarkUpdateRecovered(42);
        Assert.True(status.GetSnapshot().Ready);
        Assert.Null(status.GetSnapshot().FailedUpdateId);
    }

    [Fact]
    public void Polling_status_exposes_safe_error_metadata_and_update_progress()
    {
        var status = new BotRuntimeStatus();
        Assert.False(status.GetSnapshot().Ready);
        status.MarkPollingStarted();
        Assert.False(status.GetSnapshot().Ready);
        status.MarkPollSucceeded();
        Assert.True(status.GetSnapshot().Ready);
        status.MarkPollingError("TelegramApiRequestException");
        var failed = status.GetSnapshot();
        Assert.False(failed.Ready);
        Assert.True(failed.HasRecentPollingError);
        Assert.Equal(1, failed.TotalPollingErrors);
        Assert.Equal("TelegramApiRequestException", failed.LastErrorType);
        status.MarkPollSucceeded();
        Assert.True(status.GetSnapshot().Ready);
        Assert.Equal(1, status.GetSnapshot().TotalPollingErrors);

        status.MarkUpdateHandled();
        Assert.NotNull(status.GetSnapshot().LastUpdateUtc);
    }

    [Fact]
    public void Stale_poll_is_not_ready_even_without_an_error()
    {
        var snapshot = new BotHealthSnapshot(true, null, null, null, 0, DateTimeOffset.UtcNow.AddMinutes(-3));
        Assert.False(snapshot.Ready);
    }

    [Fact]
    public void Poll_from_the_future_is_not_ready_after_clock_rollback()
    {
        var now = new DateTimeOffset(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);
        var snapshot = new BotHealthSnapshot(true, null, null, null, 0, now.AddSeconds(1));
        Assert.False(snapshot.IsReadyAt(now));
        Assert.True(snapshot.IsReadyAt(now.AddSeconds(1)));
        Assert.False(snapshot.IsReadyAt(now.AddMinutes(2).AddSeconds(1)));
        Assert.False((snapshot with { LastErrorUtc = now.AddMinutes(-3) }).IsReadyAt(now.AddSeconds(2)));
    }
}
