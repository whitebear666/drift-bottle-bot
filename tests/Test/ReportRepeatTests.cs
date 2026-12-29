using Application.Common;
using Infrastructure.Risk;
using Domain.Bottles;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class ReportRepeatTests
{
    [Fact]
    public async Task In_memory_reports_upgrade_only_once_under_contention()
    {
        var reports = new InMemoryReportRepository();
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var ct = CancellationToken.None;
        Assert.True(await reports.AddReportAsync(11, 21, id, now, ct));
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => reports.AddReportAsync(11, 21, id, now.AddMinutes(1), ct, "minor"))));
        Assert.Single(results.Where(added => added));
        Assert.Equal(1, await reports.CountDistinctReportersAsync(21, id, ct));
    }

    [Fact]
    public async Task Reviewed_report_cannot_reopen_hold_by_repeating()
    {
        var dir = Directory.CreateTempSubdirectory("report-repeat-");
        try
        {
            var cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString();
            var store = new SqliteStore(cs);
            await store.InitializeAsync();
            var id = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var ct = CancellationToken.None;
            await store.AddAsync(new Bottle { Id = id, BottleNo = "repeat-test", AuthorUserId = 21, Content = "test", CreatedAt = now }, ct);
            Assert.True(await store.AddReportAsync(11, 21, id, now, ct));
            Assert.True(await store.ReviewReportAsync(id, 21, 90, now.AddMinutes(1), ct));
            Assert.False(await store.AddReportAsync(11, 21, id, now.AddMinutes(2), ct));
            Assert.False(await store.AddReportAsync(11, 21, id, now.AddMinutes(3), ct, "minor"));
            Assert.Empty(await store.ListReportsAsync(0, 10, ct));
            Assert.Single(await store.ListEligibleForPickupAsync(now.AddMinutes(3), now.AddDays(-1), false, ct));
            Assert.True(await store.AddReportAsync(12, 21, id, now.AddMinutes(4), ct));
            Assert.Empty(await store.ListEligibleForPickupAsync(now.AddMinutes(4), now.AddDays(-1), false, ct));
            Assert.Single(await store.ListReportsAsync(0, 10, ct));
            Assert.Equal(1, await store.CountDistinctReportersAsync(21, id, ct));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Ban_time_uses_beijing_date_rollover()
        => Assert.Contains("2026-07-01 07:30（北京时间）", BeijingTime.BanMessage(new DateTimeOffset(2026, 6, 30, 23, 30, 0, TimeSpan.Zero)));
}
