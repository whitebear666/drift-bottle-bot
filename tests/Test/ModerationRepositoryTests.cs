using Infrastructure.Risk;

namespace Test;

public sealed class ModerationRepositoryTests
{
    [Fact]
    public async Task Report_counts_are_per_bottle_and_distinct_reporter()
    {
        var repository = new InMemoryReportRepository();
        var bottleA = Guid.NewGuid();
        var bottleB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        Assert.True(await repository.AddReportAsync(10, 20, bottleA, now, CancellationToken.None));
        Assert.True(await repository.AddReportAsync(10, 20, bottleB, now.AddSeconds(1), CancellationToken.None));
        Assert.True(await repository.AddReportAsync(11, 20, bottleA, now.AddSeconds(2), CancellationToken.None));
        Assert.Equal(2, await repository.CountDistinctReportersAsync(20, bottleA, CancellationToken.None));
        Assert.Equal(1, await repository.CountDistinctReportersAsync(20, bottleB, CancellationToken.None));
        Assert.Equal(2, await repository.CountDistinctReportersAsync(20, CancellationToken.None));
    }
}
