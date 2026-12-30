using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Application.Common;
using System.Net;

namespace Bot;

public sealed class BotHealthEndpoint(IConfiguration configuration, BotRuntimeStatus status, IDatabaseHealthRepository health, ILogger<BotHealthEndpoint> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var port = configuration.GetValue("Bot:HealthPort", 5061);
        if (port is < 1 or > 65535) throw new InvalidOperationException("Bot:HealthPort must be between 1 and 65535.");
        var app = CreatePrivateBuilder(port).Build();
        MapHealthEndpoints(app, configuration, status, health, logger);
        try
        {
            await app.StartAsync(stoppingToken);
            logger.LogInformation("Bot health endpoint listening on loopback port {Port}", port);
            await app.WaitForShutdownAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }
    }

    internal static void MapHealthEndpoints(WebApplication app, IConfiguration configuration, BotRuntimeStatus status,
        IDatabaseHealthRepository health, ILogger<BotHealthEndpoint> logger)
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "alive" }));
        app.MapGet("/health/ready", async (HttpContext context, CancellationToken ct) =>
        {
            var snapshot = status.GetSnapshot();
            context.Response.Headers.CacheControl = "no-store";
            int? overdue = null;
            int? severeAlerts = null;
            int? uncertainBlind = null;
            int? expiredReviewCopies = null;
            int? stalledReviewCopies = null;
            int? overdueBlindUploads = null;
            int? moderatorExchanges = null;
            int? failedPortalNotices = null;
            int? failedNotifications = null;
            var databaseReady = false;
            try
            {
                databaseReady = await health.IsDatabaseReadyAsync(ct);
                if (databaseReady)
                {
                    var grace = Math.Clamp(configuration.GetValue("Ops:OutboxGraceMinutes", 5), 0, 60);
                    var cutoff = DateTimeOffset.UtcNow.AddMinutes(-grace);
                    overdue = await health.GetDueOutboxDeliveriesAsync(cutoff, ct);
                    severeAlerts = await health.GetOverdueSevereReportAlertsAsync(cutoff, ct);
                    failedNotifications = await health.GetFailedNotificationDeliveriesAsync(ct);
                    uncertainBlind = await health.GetUncertainBlindExchangesAsync(ct);
                    failedPortalNotices = await health.GetFailedBlindPortalNoticesAsync(DateTimeOffset.UtcNow, ct);
                    expiredReviewCopies = await health.GetExpiredBlindReviewCopiesAsync(DateTimeOffset.UtcNow, ct);
                    stalledReviewCopies = await health.GetStalledBlindReviewCopiesAsync(DateTimeOffset.UtcNow, ct);
                    overdueBlindUploads = await health.GetOverdueBlindUploadAttemptsAsync(DateTimeOffset.UtcNow.AddMinutes(-5), ct);
                    moderatorExchanges = await health.GetModeratorBlindExchangesAsync(
                        configuration.GetSection("Moderation:AdminUserIds").Get<long[]>() ?? [], ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogWarning("Bot outbox health check failed ({ErrorType})", ex.GetType().Name); }
            var limit = configuration.GetValue("Ops:MaxPendingOutboxDeliveries", 100);
            var ready = snapshot.Ready && databaseReady && overdue is not null && severeAlerts == 0 && failedNotifications == 0 && uncertainBlind == 0 && failedPortalNotices == 0 && expiredReviewCopies == 0 && stalledReviewCopies == 0 && overdueBlindUploads == 0 && moderatorExchanges == 0 && (limit <= 0 || overdue < limit);
            return Results.Json(new
            {
                status = ready ? "ready" : "degraded",
                databaseReady,
                uncertainBlindExchanges = uncertainBlind,
                failedPortalNotices,
                failedNotifications,
                expiredBlindReviewCopies = expiredReviewCopies,
                stalledBlindReviewCopies = stalledReviewCopies,
                overdueBlindUploads,
                moderatorExchanges,
                overdueOutboxDeliveries = overdue,
                overdueSevereReportAlerts = severeAlerts,
                snapshot.PollingStarted,
                snapshot.LastPollUtc,
                snapshot.LastUpdateUtc,
                snapshot.LastErrorUtc,
                snapshot.LastErrorType,
                snapshot.TotalPollingErrors,
                snapshot.FailedUpdateId,
                snapshot.FailedUpdateAttempts,
                snapshot.FailedUpdateSinceUtc,
                snapshot.HasRecentPollingError
            }, statusCode: ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        });
    }

    internal static WebApplicationBuilder CreatePrivateBuilder(int port, Action<ConfigurationManager>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        configure?.Invoke(builder.Configuration);
        // Do not inherit Kestrel endpoints or URL settings for the private probe listener.
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        return builder;
    }
}
