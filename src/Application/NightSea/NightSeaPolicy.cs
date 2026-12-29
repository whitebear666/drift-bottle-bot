namespace Application.NightSea;

public static class NightSeaPolicy
{
    public static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    public static readonly TimeSpan OpensAt = TimeSpan.FromHours(23);
    public static readonly TimeSpan ClosesAt = TimeSpan.FromHours(3);

    public static bool IsOpen(DateTimeOffset utcNow)
    {
        var localTime = utcNow.ToOffset(BeijingOffset).TimeOfDay;
        return localTime >= OpensAt || localTime < ClosesAt;
    }

    public static DateOnly CycleDate(DateTimeOffset utcNow)
    {
        var local = utcNow.ToOffset(BeijingOffset);
        var date = DateOnly.FromDateTime(local.DateTime);
        return local.TimeOfDay < ClosesAt ? date.AddDays(-1) : date;
    }

    public static DateTimeOffset CycleStartUtc(DateOnly cycleDate)
        => new DateTimeOffset(cycleDate.ToDateTime(TimeOnly.FromTimeSpan(OpensAt), DateTimeKind.Unspecified), BeijingOffset).ToUniversalTime();
}
