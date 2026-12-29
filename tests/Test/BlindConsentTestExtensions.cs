using Application.BlindExchange;
using Infrastructure.Sqlite;

namespace Test;

internal static class BlindConsentTestExtensions
{
    public static async Task CancelWaitingConsentAsync(this BlindExchangeService service, long userId, CancellationToken ct)
        => await service.CancelWaitingConsentAsync(userId, await service.GetInviteTokenAsync(userId, ct) ?? "", ct);

    public static async Task<Guid?> AcceptInviteAsync(this BlindExchangeService service, long userId, bool confirmed, CancellationToken ct)
        => await service.AcceptInviteAsync(userId, confirmed, await service.GetInviteTokenAsync(userId, ct) ?? "", ct);

    public static async Task<Guid?> AcceptInviteAsync(this SqliteStore store, long userId, string version, DateTimeOffset at,
        CancellationToken ct, IReadOnlyCollection<long>? moderators = null)
        => await store.AcceptInviteAsync(userId, version, at, ct, await store.GetInviteTokenAsync(userId, ct) ?? "", moderators);
}
