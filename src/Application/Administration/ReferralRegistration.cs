namespace Application.Administration;

public interface IReferralRegistration
{
    Task<string> GetOrCreateReferralCodeAsync(long userId, CancellationToken ct);
    Task<long?> ResolveReferralCodeAsync(string code, CancellationToken ct);
    Task<bool> RegisterWithReferralAsync(long userId, long? inviterId, DateTimeOffset now, int starterQuota, CancellationToken ct);
}
