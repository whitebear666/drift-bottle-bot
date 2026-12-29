using Application.Bottles.Contracts;
using Application.Bottles;

namespace Api;

internal static class PendingPhotoPreview
{
    public static async Task<byte[]?> ReadAsync(IPhotoBottleRepository photos, Guid bottleId,
        Func<string, CancellationToken, Task<byte[]>> download,
        Func<CancellationToken, Task> audit, CancellationToken ct)
    {
        var bytes = await PendingPhotoReader.ReadAsync(photos, bottleId, download, ct);
        if (bytes is null) return null;
        await audit(ct);
        return bytes;
    }
}
