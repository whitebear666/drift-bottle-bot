using Application.NightSea;

namespace Bot;

internal sealed class NightReminderScanSchedule
{
    private DateTimeOffset? _lastScan;

    internal bool ShouldScan(DateTimeOffset now)
    {
        if (!NightSeaPolicy.IsOpen(now)) return false;
        return _lastScan is not { } last || now < last ||
            NightSeaPolicy.CycleDate(now) != NightSeaPolicy.CycleDate(last) ||
            now - last >= TimeSpan.FromMinutes(1);
    }

    internal void MarkScanned(DateTimeOffset now) => _lastScan = now;
}
