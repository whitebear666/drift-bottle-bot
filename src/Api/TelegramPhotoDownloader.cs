using Application.Common;
using Telegram.Bot;

namespace Api;

internal static class TelegramPhotoDownloader
{
    private static readonly SemaphoreSlim Slots = new(8, 8);
    private const int MaxBytes = 20 * 1024 * 1024;

    public static Task<byte[]> DownloadAsync(string botToken, string fileId, CancellationToken ct)
        => WithSlotAsync(async token =>
        {
            var bot = new TelegramBotClient(botToken);
            var file = await bot.GetFile(fileId, token);
            if (file.FileSize is > MaxBytes) throw new ImageTooLargeException();
            await using var stream = new BoundedMemoryStream(MaxBytes);
            await bot.DownloadFile(file, stream, token);
            if (stream.Length == 0) throw new InvalidDataException("Empty photo.");
            return stream.ToArray();
        }, ct);

    internal static async Task<byte[]> WithSlotAsync(Func<CancellationToken, Task<byte[]>> download, CancellationToken ct)
    {
        if (!await Slots.WaitAsync(0, ct)) throw new PhotoDownloadBusyException();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                return await download(deadline.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            { throw new TimeoutException("Telegram photo download timed out."); }
        }
        finally { Slots.Release(); }
    }
}

internal sealed class PhotoDownloadBusyException : Exception;
