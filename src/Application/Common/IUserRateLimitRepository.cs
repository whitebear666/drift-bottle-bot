namespace Application.Common;

public interface IUserRateLimitRepository
{
    Task<bool> TryAcquireAsync(long userId, string action, DateTimeOffset nowUtc, int limit, TimeSpan window, CancellationToken ct);
}
