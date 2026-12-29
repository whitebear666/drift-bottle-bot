using Bot.Telegram;
using Application.Common;
using SkiaSharp;
using System.Buffers.Binary;

namespace Test;

public sealed class ImageFingerprintTests
{
    [Theory]
    [InlineData(1, "RGBY")]
    [InlineData(2, "GRYB")]
    [InlineData(3, "YBGR")]
    [InlineData(4, "BYRG")]
    [InlineData(5, "RBGY")]
    [InlineData(6, "BRYG")]
    [InlineData(7, "YGBR")]
    [InlineData(8, "GYRB")]
    public async Task Sanitization_applies_exif_orientation_before_removing_metadata(int orientation, string expected)
    {
        using var bitmap = new SKBitmap(96, 64);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint())
        {
            var colors = new[] { SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.Yellow };
            for (var i = 0; i < 4; i++)
            {
                paint.Color = colors[i];
                canvas.DrawRect(i % 2 * 48, i / 2 * 32, 48, 32, paint);
            }
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        var jpeg = encoded.ToArray();
        // Little-endian TIFF IFD containing the EXIF orientation tag.
        byte[] exif = [0x45,0x78,0x69,0x66,0,0, 0x49,0x49,42,0,8,0,0,0, 1,0,
            0x12,1,3,0,1,0,0,0,(byte)orientation,0,0,0, 0,0,0,0];
        using var input = new MemoryStream();
        input.Write(jpeg, 0, 2);
        input.Write([0xff, 0xe1, 0, (byte)(exif.Length + 2)]);
        input.Write(exif);
        input.Write(jpeg, 2, jpeg.Length - 2);
        input.Position = 0;
        var result = await ImageFingerprints.SanitizeAsync(input, CancellationToken.None);
        using var output = SKBitmap.Decode(result.Bytes);
        Assert.Equal(orientation >= 5 ? 64 : 96, output.Width);
        Assert.Equal(orientation >= 5 ? 96 : 64, output.Height);
        var actual = "";
        for (var i = 0; i < 4; i++)
        {
            var color = output.GetPixel((i % 2 * 2 + 1) * output.Width / 4, (i / 2 * 2 + 1) * output.Height / 4);
            actual += color.Red > 180 ? (color.Green > 180 ? "Y" : "R") : color.Green > 180 ? "G" : "B";
        }
        Assert.Equal(expected, actual);
        using var outputStream = new SKMemoryStream(result.Bytes);
        using var codec = SKCodec.Create(outputStream);
        Assert.Equal(SKEncodedOrigin.TopLeft, codec.EncodedOrigin);
    }

    [Fact]
    public async Task Truncated_jpeg_is_rejected_by_both_image_paths()
    {
        using var bitmap = new SKBitmap(128, 128);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black };
            for (var i = 0; i < 128; i += 4) canvas.DrawRect(i, 0, 2, 128, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        var bytes = encoded.ToArray();
        using var input = new MemoryStream(bytes[..(bytes.Length / 2)]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ImageFingerprints.ComputeAsync(input, CancellationToken.None));
        input.Position = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ImageFingerprints.SanitizeAsync(input, CancellationToken.None));
    }

    [Fact]
    public async Task Animated_gif_is_rejected_before_fingerprinting_or_sanitizing()
    {
        // Two 1x1 frames on a 32x32 canvas.
        byte[] gif = [
            0x47,0x49,0x46,0x38,0x39,0x61, 32,0,32,0, 0x80,0,0,
            0,0,0, 255,255,255,
            0x2c,0,0,0,0,1,0,1,0,0, 2,2,0x44,0x01,0,
            0x2c,0,0,0,0,1,0,1,0,0, 2,2,0x44,0x01,0, 0x3b
        ];
        using (var codec = SKCodec.Create(new SKMemoryStream(gif)))
            Assert.Equal(2, codec!.FrameCount);
        using var input = new MemoryStream(gif);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ImageFingerprints.ComputeAsync(input, CancellationToken.None));
        Assert.Contains("多帧", error.Message);
        input.Position = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ImageFingerprints.SanitizeAsync(input, CancellationToken.None));
    }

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
    public async Task Sanitize_reencodes_upload_as_jpeg_and_fingerprints_sanitized_bytes()
    {
        using var bitmap = new SKBitmap(32, 32);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        using var input = new MemoryStream();
        encoded.SaveTo(input);
        input.Position = 0;

        var result = await ImageFingerprints.SanitizeAsync(input, CancellationToken.None);

        Assert.Equal(0xFF, result.Bytes[0]);
        Assert.Equal(0xD8, result.Bytes[1]);
        await using var sanitized = new MemoryStream(result.Bytes);
        var fingerprint = await ImageFingerprints.ComputeAsync(sanitized, CancellationToken.None);
        Assert.Equal(fingerprint.Sha256, result.Fingerprint.Sha256);
    }

    [Fact]
    public async Task Sanitize_does_not_copy_source_jpeg_metadata_or_trailing_bytes()
    {
        using var bitmap = new SKBitmap(64, 64);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        var jpeg = encoded.ToArray();
        var marker = System.Text.Encoding.ASCII.GetBytes("Exif\0\0private-location-and-device");
        var trailing = System.Text.Encoding.ASCII.GetBytes("private-trailing-payload");
        using var input = new MemoryStream();
        input.Write(jpeg, 0, 2);
        input.WriteByte(0xff);
        input.WriteByte(0xe1);
        input.WriteByte((byte)((marker.Length + 2) >> 8));
        input.WriteByte((byte)(marker.Length + 2));
        input.Write(marker);
        input.Write(jpeg, 2, jpeg.Length - 2);
        input.Write(trailing);
        input.Position = 0;

        var result = await ImageFingerprints.SanitizeAsync(input, CancellationToken.None);
        Assert.DoesNotContain("private-location-and-device", System.Text.Encoding.ASCII.GetString(result.Bytes));
        Assert.DoesNotContain("private-trailing-payload", System.Text.Encoding.ASCII.GetString(result.Bytes));
        Assert.Equal(0xff, result.Bytes[0]);
        Assert.Equal(0xd8, result.Bytes[1]);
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

    [Fact]
    public async Task Sanitize_rejects_oversized_dimensions_from_header_before_bitmap_decode()
    {
        using var bitmap = new SKBitmap(32, 32);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        using var encodedStream = new MemoryStream();
        encoded.SaveTo(encodedStream);
        var bytes = encodedStream.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), 9000);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), 9000);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29, 4), PngCrc32(bytes.AsSpan(12, 17)));
        await using var stream = new MemoryStream(bytes);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ImageFingerprints.SanitizeAsync(stream, CancellationToken.None));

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
