namespace Application.Administration;

public sealed record IdentityUnlockResult(bool Ready, string? OtherUsername, long? OtherUserId);

public interface IIdentityUnlockRepository
{
    Task<IdentityUnlockResult> ConsentToUnlockAsync(long userId, Guid threadId, string username, CancellationToken ct);
    Task RevokeUnlockConsentAsync(long userId, Guid threadId, CancellationToken ct);
    Task<bool> HasUnlockConsentAsync(long userId, Guid threadId, string username, CancellationToken ct);
    Task RevokeStaleUnlockConsentAsync(long userId, Guid threadId, string username, CancellationToken ct);
}
