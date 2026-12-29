using Application.Common;
using Telegram.Bot;

namespace Bot.Telegram;

internal static class TelegramPhotoReader
{
    internal static Task<byte[]> ReadAsync(ITelegramBotClient bot, string fileId, CancellationToken ct)
        => WithDeadlineAsync(async token =>
        {
            var file = await bot.GetFile(fileId, token);
            if (file.FileSize is > ImageFingerprints.MaxImageBytes) throw new ImageTooLargeException();
            await using var buffer = new BoundedMemoryStream(ImageFingerprints.MaxImageBytes);
            await bot.DownloadFile(file, buffer, token);
            if (buffer.Length == 0) throw new InvalidDataException("Empty photo.");
            return buffer.ToArray();
        }, ct);

    internal static async Task<T> WithDeadlineAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct,
        TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        try { return await read(deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("Telegram photo download timed out."); }
    }
}
