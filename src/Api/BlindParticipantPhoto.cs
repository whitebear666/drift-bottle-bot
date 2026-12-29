using Application.BlindExchange;
using Application.Common;

namespace Api;

internal static class BlindParticipantPhoto
{
    public static async Task<byte[]?> ReadAsync(IBlindExchangeRepository store, Guid exchangeId, long viewerId,
        IReadOnlyCollection<long> moderators, Func<string, CancellationToken, Task<byte[]>> download,
        Func<DateTimeOffset> utcNow, CancellationToken ct, Func<bool>? sessionValid = null)
    {
        var photo = await store.GetMutuallyAuthorizedPhotoAsync(exchangeId, viewerId, utcNow(), moderators, false, ct);
        if (photo is null) return null;
        var bytes = await download(photo.FileId, ct);
        if (!JpegIntegrity.Matches(bytes, photo.Sha256)) return null;
        if (sessionValid is not null && !sessionValid()) return null;
        var current = await store.GetMutuallyAuthorizedPhotoAsync(exchangeId, viewerId, utcNow(), moderators, true, ct);
        return current == photo ? bytes : null;
    }
}
