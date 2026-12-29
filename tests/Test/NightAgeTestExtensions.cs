using Application.NightSea;

namespace Test;

internal static class NightAgeTestExtensions
{
    internal static async Task ConfirmAgeForTestAsync(this INightSeaRepository store, long userId, DateTimeOffset now, CancellationToken ct)
    {
        var token = await store.CreateAgeChallengeAsync(userId, now, ct);
        Assert.True(await store.ConfirmAgeChallengeAsync(userId, token, now, ct));
    }

    internal static async Task ConfirmAgeForTestAsync(this NightSeaService service, long userId, CancellationToken ct)
    {
        var token = await service.CreateAgeChallengeAsync(userId, ct);
        Assert.True(await service.ConfirmAgeChallengeAsync(userId, token, ct));
    }
}
