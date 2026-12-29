using Infrastructure.Risk;

namespace Test;

public sealed class BlockRepositoryTests
{
    [Fact]
    public async Task Invalid_and_concurrent_blocks_do_not_inflate_counts()
    {
        var store = new InMemoryUserBlockRepository();
        var ct = CancellationToken.None;
        var now = DateTimeOffset.UtcNow;
        Assert.False(await store.AddBlockAsync(0, 10, now, ct));
        Assert.False(await store.AddBlockAsync(20, 0, now, ct));
        Assert.False(await store.AddBlockAsync(20, 20, now, ct));
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => store.AddBlockAsync(20, 10, now, ct))));
        Assert.Single(results.Where(added => added));
        Assert.True(await store.IsBlockedAsync(20, 10, ct));
        Assert.Equal(1, await store.CountDistinctBlockersAsync(10, ct));
        Assert.Equal(0, await store.CountDistinctBlockersAsync(20, ct));
    }
}
