using SkiaSharp;
using System.Security.Cryptography;
using Application.Common;

namespace Bot.Telegram;

public sealed record ImageFingerprintResult(string Sha256, IReadOnlyList<string> PerceptualHashes);

public static class ImageFingerprints
{
    public const long MaxImageBytes = 20 * 1024 * 1024;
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
        if (codec.Info.Width < 32 || codec.Info.Height < 32 || (long)codec.Info.Width * codec.Info.Height > 40_000_000)
            throw new InvalidOperationException("图片尺寸不受支持，请调整后重试。");
        using var source = SKBitmap.Decode(bytes)
            ?? throw new InvalidOperationException("图片格式无法识别，请发送常见格式的图片。");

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
