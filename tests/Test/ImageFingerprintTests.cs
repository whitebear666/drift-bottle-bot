using Bot.Telegram;
using Application.Common;
using SkiaSharp;
using System.Buffers.Binary;

namespace Test;

public sealed class ImageFingerprintTests
{
    [Fact]
    public async Task Compute_rejects_stream_larger_than_limit_before_decoding()
    {
        await using var stream = new MemoryStream(new byte[(int)ImageFingerprints.MaxImageBytes + 1]);

        var error = await Assert.ThrowsAsync<ImageTooLargeException>(
            () => ImageFingerprints.ComputeAsync(stream, CancellationToken.None));

        Assert.Contains("20 MB", error.Message);
    }

    [Fact]
    public async Task Compute_rejects_empty_and_unrecognized_images()
    {
        await using var empty = new MemoryStream();
        await using var invalid = new MemoryStream([1, 2, 3, 4]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ImageFingerprints.ComputeAsync(empty, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ImageFingerprints.ComputeAsync(invalid, CancellationToken.None));
    }

    [Fact]
    public async Task Compute_rejects_oversized_dimensions_from_header_before_bitmap_decode()
    {
        using var bitmap = new SKBitmap(32, 32);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        using var encodedStream = new MemoryStream();
        encoded.SaveTo(encodedStream);
        var bytes = encodedStream.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), 7000);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), 7000);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29, 4), PngCrc32(bytes.AsSpan(12, 17)));
        await using var stream = new MemoryStream(bytes);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ImageFingerprints.ComputeAsync(stream, CancellationToken.None));

        Assert.Contains("尺寸", error.Message);
    }

    private static uint PngCrc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xEDB88320;
        }
        return ~crc;
    }
}
