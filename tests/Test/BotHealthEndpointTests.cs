using Application.Common;
using Bot;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Sockets;

namespace Test;

public sealed class BotHealthEndpointTests
{
    [Fact]
    public async Task Private_listener_ignores_configured_public_endpoints()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var builder = BotHealthEndpoint.CreatePrivateBuilder(port, config =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["urls"] = "http://0.0.0.0:1",
                ["Kestrel:Endpoints:Public:Url"] = "http://0.0.0.0:1"
            }));
        await using var app = builder.Build();
        app.MapGet("/probe", () => "private");
        await app.StartAsync();
        try
        {
            var addresses = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses;
            Assert.Equal($"http://127.0.0.1:{port}", Assert.Single(addresses));
            using var client = new HttpClient();
            Assert.Equal("private", await client.GetStringAsync($"http://127.0.0.1:{port}/probe"));
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task Http_readiness_tracks_polling_and_overdue_work()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bot:HealthPort"] = port.ToString(),
            ["Ops:MaxPendingOutboxDeliveries"] = "10"
        }).Build();
        var status = new BotRuntimeStatus();
        var health = new HealthStub();
        using var endpoint = new BotHealthEndpoint(config, status, health, NullLogger<BotHealthEndpoint>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await endpoint.StartAsync(timeout.Token);
        try
        {
            HttpResponseMessage? live = null;
            while (live is null)
            {
                try { live = await client.GetAsync("/health/live", timeout.Token); }
                catch (HttpRequestException) { await Task.Delay(100, timeout.Token); }
            }
            using (live) Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            async Task Check(HttpStatusCode expected)
            {
                using var response = await client.GetAsync("/health/ready", timeout.Token);
                Assert.Equal(expected, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
            }
            await Check(HttpStatusCode.ServiceUnavailable);
            status.MarkPollingStarted();
            status.MarkPollSucceeded();
            await Check(HttpStatusCode.OK);
            health.DatabaseReady = false;
            await Check(HttpStatusCode.ServiceUnavailable);
            health.DatabaseReady = true;
            health.UncertainBlind = 1;
            await Check(HttpStatusCode.ServiceUnavailable);
            health.UncertainBlind = 0;
            health.ExpiredCopies = 1;
            await Check(HttpStatusCode.ServiceUnavailable);
            health.ExpiredCopies = 0;
            health.StalledCopies = 1;
            await Check(HttpStatusCode.ServiceUnavailable);
            health.StalledCopies = 0;
            health.OverdueUploads = 1;
            await Check(HttpStatusCode.ServiceUnavailable);
            health.OverdueUploads = 0;
            health.ModeratorExchanges = 1;
            await Check(HttpStatusCode.ServiceUnavailable);
            health.ModeratorExchanges = 0;
            health.SevereAlerts = 1;
            await Check(HttpStatusCode.ServiceUnavailable);
            health.SevereAlerts = 0;
            health.FailedNotifications = 1;
            await Check(HttpStatusCode.ServiceUnavailable);
            health.FailedNotifications = 0;
            health.Overdue = 10;
            await Check(HttpStatusCode.ServiceUnavailable);
            health.Overdue = 0;
            status.MarkPollingError("network");
            await Check(HttpStatusCode.ServiceUnavailable);
            status.MarkPollSucceeded();
            await Check(HttpStatusCode.OK);
        }
        finally { await endpoint.StopAsync(CancellationToken.None); }
    }

    private sealed class HealthStub : IDatabaseHealthRepository
    {
        public int SevereAlerts { get; set; }
        public int FailedNotifications { get; set; }
        public int Overdue { get; set; }
        public bool DatabaseReady { get; set; } = true;
        public int UncertainBlind { get; set; }
        public int ExpiredCopies { get; set; }
        public int StalledCopies { get; set; }
        public int OverdueUploads { get; set; }
        public int ModeratorExchanges { get; set; }
        public Task<int> GetModeratorBlindExchangesAsync(IReadOnlyCollection<long> moderatorIds, CancellationToken ct) => Task.FromResult(ModeratorExchanges);
        public Task<int> GetOverdueBlindUploadAttemptsAsync(DateTimeOffset cutoffUtc, CancellationToken ct) => Task.FromResult(OverdueUploads);
        public Task<int> GetExpiredBlindReviewCopiesAsync(DateTimeOffset nowUtc, CancellationToken ct) => Task.FromResult(ExpiredCopies);
        public Task<int> GetStalledBlindReviewCopiesAsync(DateTimeOffset nowUtc, CancellationToken ct) => Task.FromResult(StalledCopies);
        public Task<bool> IsDatabaseReadyAsync(CancellationToken ct) => Task.FromResult(DatabaseReady);
        public Task<int> GetPendingOutboxDeliveriesAsync(CancellationToken ct) => Task.FromResult(Overdue);
        public Task<int> GetDueOutboxDeliveriesAsync(DateTimeOffset nowUtc, CancellationToken ct) => Task.FromResult(Overdue);
        public Task<int> GetUncertainBlindExchangesAsync(CancellationToken ct) => Task.FromResult(UncertainBlind);
        public Task<int> GetFailedBlindPortalNoticesAsync(DateTimeOffset nowUtc, CancellationToken ct) => Task.FromResult(0);
        public Task<int> GetOverdueSevereReportAlertsAsync(DateTimeOffset cutoffUtc, CancellationToken ct) => Task.FromResult(SevereAlerts);
        public Task<int> GetFailedNotificationDeliveriesAsync(CancellationToken ct) => Task.FromResult(FailedNotifications);
    }
}
