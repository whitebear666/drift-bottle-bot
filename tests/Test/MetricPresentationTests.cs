using Application.Administration;

namespace Test;

public sealed class MetricPresentationTests
{
    [Fact]
    public void Targets_compare_unrounded_values_and_do_not_treat_missing_data_as_success()
    {
        Assert.Contains("无法判断", MetricPresentation.TargetObservation(0, 0, 10, true));
        Assert.Contains("观察值达标", MetricPresentation.TargetObservation(1, 10, 10, true));
        Assert.Contains("观察值未达标", MetricPresentation.TargetObservation(101, 1000, 10, true));
        Assert.Contains("观察值未达标", MetricPresentation.TargetObservation(299, 1000, 30));
        Assert.Contains("观察值达标", MetricPresentation.TargetObservation(35, 100, 35));
        Assert.Contains("无法判断", MetricPresentation.ReturnTarget(new(new DateOnly(2026, 1, 1), new(0, 0), new(10, 3))));
        Assert.Contains("观察值达标", MetricPresentation.ReturnTarget(new(new DateOnly(2026, 1, 1), new(10, 2), new(10, 3))));
        Assert.Contains("观察值未达标", MetricPresentation.ReturnTarget(new(new DateOnly(2026, 1, 1), new(10, 3), new(10, 3))));
    }

    [Fact]
    public async Task Night_window_uses_beijing_boundaries_across_utc_midnight()
    {
        var directory = Directory.CreateTempSubdirectory("drift-night-metrics-");
        try
        {
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var opening = DateTimeOffset.Parse("2026-06-30T15:00:00Z");
            var times = new[]
            {
                opening.AddTicks(-1), opening, opening.AddHours(1),
                opening.AddHours(4).AddTicks(-1), opening.AddHours(4)
            };
            foreach (var time in times)
                await store.RecordEventAsync(42, "like", null, time, ct);
            await store.RecordEventAsync(42, "registration", null, opening, ct);
            await store.RecordEventAsync(42, "pickup_empty", null, opening, ct);
            await store.RecordEventAsync(42, "night_sea_pool_empty", null, opening.AddHours(5), ct);
            await store.RecordEventAsync(42, "like", null, opening.AddDays(-8), ct);
            await store.RecordEventAsync(42, "like", null, opening.AddHours(5), ct);

            var metrics = await store.GetProductAnalyticsAsync(opening.AddHours(4), ct);
            Assert.Equal(6, metrics.SevenDayInteractionActions);
            Assert.Equal(4, metrics.SevenDayNightWindowActions);
            Assert.Equal(100d * 4 / 6, metrics.NightWindowActionPercent);
            Assert.Equal(0, metrics.SevenDayNightSeaEvents);
            Assert.Equal(0, metrics.SevenDayBottleActivityEvents);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Empty_cohorts_are_distinct_from_observed_zero_conversions()
    {
        Assert.Equal("无成熟样本", MetricPresentation.Ratio(0, 0, "无成熟样本"));
        Assert.Equal("无样本", MetricPresentation.Ratio(0, 0));
        Assert.Equal("0/5 · 0.0%", MetricPresentation.Ratio(0, 5));
        Assert.Equal("1/3 · 33.3%", MetricPresentation.Ratio(1, 3));
    }

    [Fact]
    public async Task Telegram_summary_distinguishes_night_pool_and_time_window()
    {
        var directory = Directory.CreateTempSubdirectory("drift-metrics-");
        try
        {
            var store = new Infrastructure.Sqlite.SqliteStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var metrics = await store.GetProductAnalyticsAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            var summary = MetricPresentation.TelegramSummary(metrics with
            {
                SevenDayNightSeaEvents = 1, SevenDayBottleActivityEvents = 4,
                SevenDayNightWindowActions = 3, SevenDayInteractionActions = 5,
                MatureReplyConverters = 2, MatureReplyPickups = 5
            });
            Assert.Contains("捞后回复率（成熟 7 日观察）：2/5 · 40.0%", summary);
            Assert.Contains("捞后回复率（成熟 7 日观察）：无成熟样本", MetricPresentation.TelegramSummary(metrics));
            Assert.Contains("夜海池发布/捞取占比：1/4 · 25.0%", summary);
            Assert.Contains("深夜时段互动占比：3/5 · 60.0%", summary);
            Assert.Contains("夜池捞空率：无样本", summary);
            Assert.Contains("近 7 日发布瓶子举报率：无样本", summary);
            Assert.Contains("近 7 日发布瓶子举报率：0/4 · 0.0%", MetricPresentation.TelegramSummary(metrics with
            { PublishedBottlesInReportWindow = 4, ReportedBottlesInReportWindow = 0 }));
        }
        finally { directory.Delete(recursive: true); }
    }
}
