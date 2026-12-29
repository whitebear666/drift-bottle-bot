namespace Application.Administration;

public sealed record IdentityUnlockResult(bool Ready, string? OtherUsername);

public interface IIdentityUnlockRepository
{
    Task<IdentityUnlockResult> ConsentToUnlockAsync(long userId, Guid threadId, string username, CancellationToken ct);
}
