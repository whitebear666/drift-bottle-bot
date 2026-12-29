using Api;
using Application.BlindExchange;
using Application.Common;
using Infrastructure.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Test;

public sealed class BlindPortalHttpTests
{
    [Fact]
    public async Task Portal_serves_only_mutually_confirmed_participants_and_revokes_access()
    {
        var directory = Directory.CreateTempSubdirectory("drift-portal-http-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            var ct = CancellationToken.None;
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            byte[] jpeg = [0xff, 0xd8, 0xff, 0xd9];
            byte[] otherJpeg = [0xff, 0xd8, 0x01, 0xff, 0xd9];
            var hash = Convert.ToHexString(SHA256.HashData(jpeg));
            var otherHash = Convert.ToHexString(SHA256.HashData(otherJpeg));
            await store.SubmitPhotoAsync(id, 101, "a", otherHash, now, ct);
            await store.SubmitPhotoAsync(id, 102, "b", hash, now, ct);
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 101, true, now, ct));
            Assert.True(await store.ApproveTestPhotoAsync(900, id, 102, true, now, ct));

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton<IBlindExchangeRepository>(store);
            builder.Services.AddSingleton<IUserRateLimitRepository>(store);
            builder.Services.AddRateLimiter(o => o.AddFixedWindowLimiter("blind-portal", p =>
            { p.PermitLimit = 100; p.Window = TimeSpan.FromMinutes(1); }));
            await using var app = builder.Build();
            app.UseRateLimiter();
            var downloads = 0;
            var clock = new MutableTimeProvider(now);
            var expireDuringDownload = false;
            BlindParticipantPortal.Map(app, new BlindExchangeOptions { Enabled = true, ParticipantPortalUrl = "https://example.com/exchange" }, [900], "123:TEST",
                (file, _) =>
                {
                    Assert.Contains(file, new[] { "a", "b" });
                    downloads++;
                    if (expireDuringDownload) clock.Now = clock.Now.AddMinutes(6);
                    return Task.FromResult(file == "a" ? otherJpeg : jpeg);
                }, clock);
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            using (var page = await client.GetAsync("/exchange"))
            {
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                var html = await page.Content.ReadAsStringAsync();
                var csp = page.Headers.GetValues("Content-Security-Policy").Single();
                var nonce = System.Text.RegularExpressions.Regex.Match(csp, "'nonce-([^']+)'").Groups[1].Value;
                Assert.NotEmpty(nonce);
                Assert.DoesNotContain("'unsafe-inline'", csp.Split(';').Single(d => d.TrimStart().StartsWith("script-src")));
                Assert.Contains($"<script nonce=\"{nonce}\">", html);
                using var secondPage = await client.GetAsync("/exchange");
                Assert.DoesNotContain($"'nonce-{nonce}'", secondPage.Headers.GetValues("Content-Security-Policy").Single());
                Assert.Contains("visibilitychange", html);
                Assert.Contains("pagehide", html);
                Assert.Contains("addEventListener('blur', clearPhoto)", html);
                Assert.Contains("展示已结束，请重新验证后查看。", html);
                Assert.Contains("}, 30000)", html);
                Assert.Contains("URL.revokeObjectURL", html);
                Assert.Contains("signal:controller.signal", html);
                Assert.True(page.Headers.CacheControl?.NoStore);
            }
            async Task<HttpResponseMessage> Request(long user)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"/exchange/photo/{id}");
                request.Headers.Add("X-Telegram-Init-Data", Sign(user, clock.Now));
                return await client.SendAsync(request);
            }
            using (var response = await Request(101)) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(await store.ConfirmRevealAsync(101, id, now, ct));
            using (var response = await Request(101)) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(await store.ConfirmRevealAsync(102, id, now, ct));
            using (var response = await Request(999)) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using (var response = await Request(900)) Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            using (var response = await Request(101))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
                Assert.Equal(jpeg, await response.Content.ReadAsByteArrayAsync());
                Assert.True(response.Headers.CacheControl?.NoStore);
            }
            using (var response = await Request(102))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(otherJpeg, await response.Content.ReadAsByteArrayAsync());
            }
            expireDuringDownload = true;
            using (var response = await Request(101))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                Assert.NotEqual("image/jpeg", response.Content.Headers.ContentType?.MediaType);
            }
            expireDuringDownload = false;
            clock.Now = now.AddMinutes(7);
            for (var i = 0; i < 10; i++)
            {
                using var response = await Request(101);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            using (var limited = await Request(101)) Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            using (var other = await Request(102)) Assert.Equal(HttpStatusCode.OK, other.StatusCode);
            Assert.True(await store.WithdrawAsync(102, id, now, ct));
            clock.Now = clock.Now.AddMinutes(1);
            using (var response = await Request(101)) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using (var response = await Request(102)) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(14, downloads);
            await app.StopAsync();
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static string Sign(long userId, DateTimeOffset now)
    {
        var date = now.ToUnixTimeSeconds();
        var user = $"{{\"id\":{userId}}}";
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes("123:TEST"));
        var hash = Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"auth_date={date}\nuser={user}"))).ToLowerInvariant();
        return $"auth_date={date}&user={Uri.EscapeDataString(user)}&hash={hash}";
    }
}
