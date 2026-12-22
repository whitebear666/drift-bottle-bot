using Application.Common;

namespace Test;

public sealed class BoundedMemoryStreamTests
{
    [Fact]
    public async Task Async_download_writes_cannot_exceed_limit_or_partially_write_the_overflowing_chunk()
    {
        await using var stream = new BoundedMemoryStream(4);
        await stream.WriteAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);

        await Assert.ThrowsAsync<ImageTooLargeException>(
            async () => await stream.WriteAsync(new byte[] { 4, 5 }, CancellationToken.None));

        Assert.Equal(3, stream.Length);
        Assert.Equal(new byte[] { 1, 2, 3 }, stream.ToArray());
    }

    [Fact]
    public void Sync_writes_and_set_length_obey_limit()
    {
        using var stream = new BoundedMemoryStream(4);
        stream.Write(new byte[] { 1, 2 }, 0, 2);

        Assert.Throws<ImageTooLargeException>(() => stream.Write(new byte[] { 3, 4, 5 }, 0, 3));
        Assert.Throws<ImageTooLargeException>(() => stream.SetLength(5));
        Assert.Equal(2, stream.Length);
        stream.Write(new byte[] { 3, 4 }, 0, 2);
        Assert.Throws<ImageTooLargeException>(() => stream.WriteByte(5));
        Assert.Equal(4, stream.Length);
    }
}
