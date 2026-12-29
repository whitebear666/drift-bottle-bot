using Application.Bottles.Contracts;
using Application.Common;

namespace Application.Bottles;

public static class PendingPhotoReader
{
    public static async Task<byte[]?> ReadAsync(IPhotoBottleRepository photos, Guid bottleId,
        Func<string, CancellationToken, Task<byte[]>> download, CancellationToken ct)
    {
        var photo = await photos.GetPendingPhotoFileAsync(bottleId, ct);
        if (photo is null) return null;
        var bytes = await download(photo.FileId, ct);
        if (PhotoMediaType.Detect(bytes) is null || !JpegIntegrity.MatchesHash(bytes, photo.Sha256)) return null;
        return await photos.GetPendingPhotoFileAsync(bottleId, ct) == photo ? bytes : null;
    }
}
