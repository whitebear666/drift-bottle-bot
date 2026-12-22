namespace Application.Common;

public sealed class ImageTooLargeException() : InvalidOperationException("图片文件无效或超过 20 MB。请发送常见格式的图片。");

public sealed class BoundedMemoryStream : MemoryStream
{
    private readonly long _maxLength;

    public BoundedMemoryStream(long maxLength)
    {
        if (maxLength < 1) throw new ArgumentOutOfRangeException(nameof(maxLength));
        _maxLength = maxLength;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        EnsureWithinLimit(count);
        base.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureWithinLimit(buffer.Length);
        base.Write(buffer);
    }

    public override void WriteByte(byte value)
    {
        EnsureWithinLimit(1);
        base.WriteByte(value);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        EnsureWithinLimit(count);
        return base.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnsureWithinLimit(buffer.Length);
        return base.WriteAsync(buffer, cancellationToken);
    }

    public override void SetLength(long value)
    {
        if (value > _maxLength) throw new ImageTooLargeException();
        base.SetLength(value);
    }

    private void EnsureWithinLimit(int count)
    {
        if (count < 0 || Position > _maxLength - count) throw new ImageTooLargeException();
    }
}
