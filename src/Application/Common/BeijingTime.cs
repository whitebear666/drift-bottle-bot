namespace Application.Common;

public static class BeijingTime
{
    public static string Format(DateTimeOffset time)
        => time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + "（北京时间）";

    public static string BanMessage(DateTimeOffset until)
        => $"你已被封禁，解封时间：{Format(until)}";
}
