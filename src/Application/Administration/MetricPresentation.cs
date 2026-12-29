using System.Globalization;

namespace Application.Administration;

public static class MetricPresentation
{
    public static string TargetObservation(int numerator, int denominator, double targetPercent, bool atMost = false)
    {
        if (denominator <= 0) return "无样本，无法判断";
        var observed = 100d * numerator / denominator;
        var meets = atMost ? observed <= targetPercent : observed >= targetPercent;
        return $"{Ratio(numerator, denominator)}；目标{(atMost ? "≤" : "≥")}{targetPercent.ToString("0.#", CultureInfo.InvariantCulture)}%：{(meets ? "观察值达标" : "观察值未达标")}";
    }

    public static string ReturnTarget(AuthorReturnComparison? comparison)
        => comparison?.ChangePercentagePoints is not { } change ? "无可比较样本，无法判断" :
            $"{change.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture)} 个百分点；目标≥10 个百分点：{(change >= 10 ? "观察值达标" : "观察值未达标")}";

    public static string TelegramSummary(ProductAnalytics p)
        => $"产品指标（UTC 日期，近 7 日除特别说明）\n" +
           $"今日活跃：{p.DailyActiveUsers}\n" +
           $"近 7 日发布瓶子举报率：{Ratio(p.ReportedBottlesInReportWindow, p.PublishedBottlesInReportWindow)}\n" +
           $"次日留存：{Ratio(p.DayOneRetainedUsers, p.DayOneCohortUsers)}\n" +
           $"7 日留存：{Ratio(p.DaySevenRetainedUsers, p.DaySevenCohortUsers)}\n" +
           $"捞后回复率（成熟 7 日观察）：{Ratio(p.MatureReplyConverters, p.MatureReplyPickups, "无成熟样本")}\n" +
           $"发瓶作者次日回访：{Ratio(p.FirstPublishNextDayAuthors, p.FirstPublishMatureAuthors)}\n" +
           $"通知后查看轨迹（30 日）：{Ratio(p.EngagementTimelineOpeners, p.EngagementNotificationRecipients)}\n" +
           $"夜海池发布/捞取占比：{Ratio(p.SevenDayNightSeaEvents, p.SevenDayBottleActivityEvents)}\n" +
           $"深夜时段互动占比：{Ratio(p.SevenDayNightWindowActions, p.SevenDayInteractionActions)}\n" +
           $"夜池捞空率：{Ratio(p.SevenDayNightSeaEmptyPickups, p.SevenDayNightSeaPickupAttempts)}\n" +
           $"接龙续写率（成熟 7 日队列，按用户去重）：{Ratio(p.MatureStoryContinuers, p.MatureStoryPickups)}";

    public static string Ratio(int numerator, int denominator, string emptyLabel = "无样本")
    {
        if (denominator == 0) return emptyLabel;
        var percent = (100d * numerator / denominator).ToString("0.0", CultureInfo.InvariantCulture);
        return $"{numerator}/{denominator} · {percent}%";
    }
}
