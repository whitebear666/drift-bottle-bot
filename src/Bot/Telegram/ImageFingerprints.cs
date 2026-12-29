using SkiaSharp;
using System.Security.Cryptography;
using Application.Common;

namespace Bot.Telegram;

public sealed record ImageFingerprintResult(string Sha256, IReadOnlyList<string> PerceptualHashes);
public sealed record SanitizedImage(byte[] Bytes, ImageFingerprintResult Fingerprint);

public static class ImageFingerprints
{
    public const long MaxImageBytes = 20 * 1024 * 1024;
    public const int MaxImageDimension = 8192;
    public const long MaxImagePixels = 8_500_000;
    private static readonly double[,] DctCosines = BuildDctCosines();

    public static async Task<ImageFingerprintResult> ComputeAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0) break;
            if (buffer.Length + read > MaxImageBytes)
                throw new ImageTooLargeException();
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        if (buffer.Length == 0)
            throw new InvalidOperationException("图片文件无效或超过 20 MB。请发送常见格式的图片。");

        var bytes = buffer.ToArray();
        buffer.Position = 0;
        using var codec = SKCodec.Create(buffer)
            ?? throw new InvalidOperationException("图片格式无法识别，请发送常见格式的图片。");
        ValidateDimensions(codec.Info);
        if (codec.FrameCount > 1)
            throw new InvalidOperationException("不支持动态或多帧图片，请发送静态图片。");
        using var source = DecodeComplete(codec);

        var hashes = new HashSet<string>(StringComparer.Ordinal);
        AddHash(source, 0, 0, source.Width, source.Height, hashes);
        var cropWidth = Math.Max(32, (int)(source.Width * 0.88));
        var cropHeight = Math.Max(32, (int)(source.Height * 0.88));
        foreach (var (x, y) in new[]
        {
            ((source.Width - cropWidth) / 2, (source.Height - cropHeight) / 2),
            (0, 0), (source.Width - cropWidth, 0), (0, source.Height - cropHeight),
            (source.Width - cropWidth, source.Height - cropHeight)
        })
            AddHash(source, x, y, cropWidth, cropHeight, hashes);

        return new ImageFingerprintResult(Convert.ToHexString(SHA256.HashData(bytes)), hashes.ToArray());
    }

    public static async Task<SanitizedImage> SanitizeAsync(Stream stream, CancellationToken ct)
    {
        using var input = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0) break;
            if (input.Length + read > MaxImageBytes) throw new ImageTooLargeException();
            await input.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        var bytes = input.ToArray();
        using var header = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(header)
            ?? throw new InvalidOperationException("图片格式无法识别，请发送常见格式的图片。");
        ValidateDimensions(codec.Info);
        if (codec.FrameCount > 1)
            throw new InvalidOperationException("不支持动态或多帧图片，请发送静态图片。");
        using var bitmap = DecodeComplete(codec);
        // Render into a fresh sRGB surface so source metadata and color profiles are not copied.
        using var colorSpace = SKColorSpace.CreateSrgb();
        using var surface = SKSurface.Create(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Opaque, colorSpace))
            ?? throw new InvalidOperationException("图片无法安全处理，请换一张常见格式的照片。");
        surface.Canvas.Clear(SKColors.White);
        using var sourceImage = SKImage.FromBitmap(bitmap);
        surface.Canvas.DrawImage(sourceImage, 0, 0, new SKSamplingOptions());
        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 90)
            ?? throw new InvalidOperationException("图片无法安全处理，请换一张常见格式的照片。");
        if (encoded.Size is 0 or > MaxImageBytes) throw new ImageTooLargeException();
        var sanitized = encoded.ToArray();
        using var sanitizedStream = new MemoryStream(sanitized, writable: false);
        var fingerprint = await ComputeAsync(sanitizedStream, ct);
        return new SanitizedImage(sanitized, fingerprint);
    }

    private static SKBitmap DecodeComplete(SKCodec codec)
    {
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        try
        {
            if (bitmap.GetPixels() == IntPtr.Zero || codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
                throw new InvalidOperationException("图片数据不完整或已损坏，请重新发送。");
            var origin = codec.EncodedOrigin;
            if (origin == SKEncodedOrigin.TopLeft) return bitmap;
            // Normalize EXIF orientation before hashing or stripping metadata.
            var w = bitmap.Width;
            var h = bitmap.Height;
            var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            var oriented = new SKBitmap(swap ? h : w, swap ? w : h, SKColorType.Rgba8888, SKAlphaType.Premul);
            try
            {
                var (a, b, x, c, d, y) = origin switch
                {
                    SKEncodedOrigin.TopRight => (-1f, 0f, (float)w, 0f, 1f, 0f),
                    SKEncodedOrigin.BottomRight => (-1f, 0f, (float)w, 0f, -1f, (float)h),
                    SKEncodedOrigin.BottomLeft => (1f, 0f, 0f, 0f, -1f, (float)h),
                    SKEncodedOrigin.LeftTop => (0f, 1f, 0f, 1f, 0f, 0f),
                    SKEncodedOrigin.RightTop => (0f, -1f, (float)h, 1f, 0f, 0f),
                    SKEncodedOrigin.RightBottom => (0f, -1f, (float)h, -1f, 0f, (float)w),
                    SKEncodedOrigin.LeftBottom => (0f, 1f, 0f, -1f, 0f, (float)w),
                    _ => throw new InvalidOperationException("图片方向无效。")
                };
                using var canvas = new SKCanvas(oriented);
                canvas.SetMatrix(new SKMatrix { ScaleX = a, SkewX = b, TransX = x, SkewY = c, ScaleY = d, TransY = y, Persp2 = 1 });
                using var image = SKImage.FromBitmap(bitmap);
                canvas.DrawImage(image, 0, 0, new SKSamplingOptions());
                canvas.Flush();
                bitmap.Dispose();
                return oriented;
            }
            catch
            {
                oriented.Dispose();
                throw;
            }
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static void ValidateDimensions(SKImageInfo info)
    {
        if (info.Width < 32 || info.Height < 32 || info.Width > MaxImageDimension || info.Height > MaxImageDimension ||
            (long)info.Width * info.Height > MaxImagePixels)
            throw new InvalidOperationException("图片尺寸不受支持，请调整后重试。");
    }

    private static void AddHash(SKBitmap image, int cropX, int cropY, int cropWidth, int cropHeight, HashSet<string> hashes)
    {
        var gray = new double[32, 32];
        long red = 0, green = 0, blue = 0;
        double minGray = double.MaxValue, maxGray = double.MinValue;
        for (var y = 0; y < 32; y++)
            for (var x = 0; x < 32; x++)
            {
                var px = image.GetPixel(cropX + Math.Min(cropWidth - 1, (2 * x + 1) * cropWidth / 64),
                    cropY + Math.Min(cropHeight - 1, (2 * y + 1) * cropHeight / 64));
                gray[x, y] = 0.299 * px.Red + 0.587 * px.Green + 0.114 * px.Blue;
                minGray = Math.Min(minGray, gray[x, y]);
                maxGray = Math.Max(maxGray, gray[x, y]);
                red += px.Red;
                green += px.Green;
                blue += px.Blue;
            }

        if (maxGray - minGray < 2)
        {
            hashes.Add($"{0UL:X16}{red / 1024:X2}{green / 1024:X2}{blue / 1024:X2}");
            return;
        }

        var coefficients = new double[63];
        var index = 0;
        for (var v = 0; v < 8; v++)
            for (var u = 0; u < 8; u++)
            {
                if (u == 0 && v == 0) continue;
                double sum = 0;
                for (var y = 0; y < 32; y++)
                    for (var x = 0; x < 32; x++)
                        sum += gray[x, y] * DctCosines[x, u] * DctCosines[y, v];
                coefficients[index++] = sum;
            }

        var sortedCoefficients = (double[])coefficients.Clone();
        Array.Sort(sortedCoefficients);
        var median = sortedCoefficients[sortedCoefficients.Length / 2];
        ulong bits = 0;
        for (var i = 0; i < coefficients.Length; i++)
            if (coefficients[i] >= median) bits |= 1UL << i;
        hashes.Add($"{bits:X16}{red / 1024:X2}{green / 1024:X2}{blue / 1024:X2}");
    }

    private static double[,] BuildDctCosines()
    {
        var table = new double[32, 8];
        for (var x = 0; x < 32; x++)
            for (var u = 0; u < 8; u++)
                table[x, u] = Math.Cos((2 * x + 1) * u * Math.PI / 64);
        return table;
    }
}
