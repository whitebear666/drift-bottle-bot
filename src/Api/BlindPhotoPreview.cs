using Application.BlindExchange;
using Application.Common;

namespace Api;

internal static class BlindPhotoPreview
{
    public static async Task<byte[]?> ReadAsync(IBlindExchangeRepository blind, Guid exchangeId, long userId,
        long reviewerId, Func<string, CancellationToken, Task<byte[]>> download,
        Func<CancellationToken, Task> audit, CancellationToken ct)
    {
        var photo = await blind.GetReviewPhotoAsync(exchangeId, userId, ct, reviewerId);
        if (photo is null) return null;
        var bytes = await download(photo.FileId, ct);
        if (!JpegIntegrity.Matches(bytes, photo.Sha256)) return null;
        if (await blind.GetReviewPhotoAsync(exchangeId, userId, ct, reviewerId) != photo) return null;
        await audit(ct);
        return bytes;
    }
}
