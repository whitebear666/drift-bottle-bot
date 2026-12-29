namespace Application.Administration;

public static class DailyTopics
{
    private static readonly string[] Topics = [
        "今天有什么小事让你开心？", "最近学到了什么意外的知识？", "说一件今天没人知道的事。",
        "如果能给过去的自己一句话，你会说什么？", "最近有什么值得推荐的书或电影？", "描述一个让你放松的地方。",
        "今天你对什么有了新的看法？"
    ];

    public static DateOnly BeijingDate(DateTimeOffset now) => DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(8)).DateTime);
    public static string ForDate(DateOnly date) => Topics[date.DayNumber % Topics.Length];
}

public interface IDailySeedRepository
{
    Task<bool> PublishDailySeedAsync(long operatorId, DateOnly date, DateTimeOffset now, CancellationToken ct);
}
