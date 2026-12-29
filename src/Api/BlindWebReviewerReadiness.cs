using Application.BlindExchange;
using Infrastructure.Sqlite;

namespace Api;

internal static class BlindWebReviewerReadiness
{
    internal static async Task ValidateAsync(SqliteStore store, BlindExchangeOptions options, CancellationToken ct)
    {
        if (!await IsReadyAsync(store, options, ct))
            throw new InvalidOperationException("The configured blind web reviewer must be an enabled web admin account.");
    }

    internal static async Task<bool> IsReadyAsync(SqliteStore store, BlindExchangeOptions options, CancellationToken ct)
    {
        if (!options.Enabled || string.IsNullOrWhiteSpace(options.WebReviewerUsername)) return true;
        var account = await store.FindWebAdminAsync(options.WebReviewerUsername, ct);
        return account is { Enabled: true } && account.Username == options.WebReviewerUsername;
    }
}
