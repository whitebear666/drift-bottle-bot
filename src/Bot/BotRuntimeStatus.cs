namespace Bot;

public sealed record BotHealthSnapshot(bool PollingStarted, DateTimeOffset? LastUpdateUtc, DateTimeOffset? LastErrorUtc, string? LastErrorType, int TotalPollingErrors, DateTimeOffset? LastPollUtc)
{
    public int? FailedUpdateId { get; init; }
    public int FailedUpdateAttempts { get; init; }
    public DateTimeOffset? FailedUpdateSinceUtc { get; init; }
    public bool HasRecentPollingError => LastErrorUtc is { } at && IsRecent(at, DateTimeOffset.UtcNow);
    public bool Ready => IsReadyAt(DateTimeOffset.UtcNow);

    public bool IsReadyAt(DateTimeOffset now)
        => PollingStarted && LastPollUtc is { } at && IsRecent(at, now) && LastErrorUtc is null && FailedUpdateId is null;

    private static bool IsRecent(DateTimeOffset at, DateTimeOffset now)
        => at <= now && now - at < TimeSpan.FromMinutes(2);
}

public sealed class BotRuntimeStatus(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private bool _pollingStarted;
    private DateTimeOffset? _lastUpdateUtc;
    private DateTimeOffset? _lastErrorUtc;
    private string? _lastErrorType;
    private int _totalPollingErrors;
    private DateTimeOffset? _lastPollUtc;
    private int? _failedUpdateId;
    private int _failedUpdateAttempts;
    private DateTimeOffset? _failedUpdateSinceUtc;

    public void MarkPollingStarted() { lock (_gate) _pollingStarted = true; }
    public void MarkPollSucceeded()
    {
        lock (_gate)
        {
            _lastPollUtc = _time.GetUtcNow();
            _lastErrorUtc = null;
            _lastErrorType = null;
        }
    }
    public void MarkUpdateHandled() { lock (_gate) _lastUpdateUtc = _time.GetUtcNow(); }
    public void MarkUpdateFailed(int updateId)
    {
        lock (_gate)
        {
            if (_failedUpdateId != updateId)
            {
                _failedUpdateId = updateId;
                _failedUpdateAttempts = 0;
                _failedUpdateSinceUtc = _time.GetUtcNow();
            }
            _failedUpdateAttempts++;
        }
    }

    public void MarkUpdateRecovered(int updateId)
    {
        lock (_gate)
        {
            if (_failedUpdateId != updateId) return;
            _failedUpdateId = null;
            _failedUpdateAttempts = 0;
            _failedUpdateSinceUtc = null;
        }
    }
    public void MarkPollingError(string errorType)
    {
        lock (_gate)
        {
            _lastErrorUtc = _time.GetUtcNow();
            _lastErrorType = errorType;
            _totalPollingErrors++;
        }
    }

    public BotHealthSnapshot GetSnapshot()
    {
        lock (_gate) return new BotHealthSnapshot(_pollingStarted, _lastUpdateUtc, _lastErrorUtc, _lastErrorType, _totalPollingErrors, _lastPollUtc)
        {
            FailedUpdateId = _failedUpdateId,
            FailedUpdateAttempts = _failedUpdateAttempts,
            FailedUpdateSinceUtc = _failedUpdateSinceUtc
        };
    }
}
