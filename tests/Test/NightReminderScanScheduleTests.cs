using Bot;

namespace Test;

public sealed class NightReminderScanScheduleTests
{
    [Fact]
    public void Scans_on_open_then_at_most_once_per_minute_and_resumes_after_clock_rollback()
    {
        var schedule = new NightReminderScanSchedule();
        var open = DateTimeOffset.Parse("2026-06-30T15:00:00Z");
        Assert.False(schedule.ShouldScan(open.AddSeconds(-1)));
        Assert.True(schedule.ShouldScan(open));
        Assert.True(schedule.ShouldScan(open.AddSeconds(15))); // Failed scans are not marked.
        schedule.MarkScanned(open);
        Assert.False(schedule.ShouldScan(open.AddSeconds(59)));
        Assert.True(schedule.ShouldScan(open.AddMinutes(1)));
        schedule.MarkScanned(open.AddMinutes(1));
        Assert.True(schedule.ShouldScan(open.AddSeconds(30)));
        Assert.False(schedule.ShouldScan(open.AddHours(4)));
        Assert.True(schedule.ShouldScan(open.AddDays(1)));
        Assert.True(new NightReminderScanSchedule().ShouldScan(open));
    }
}
