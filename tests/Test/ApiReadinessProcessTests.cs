using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Test;

public sealed class ApiReadinessProcessTests
{
    [Fact]
    public async Task Api_reports_stalled_review_copies_until_cleanup()
    {
        var directory = Directory.CreateTempSubdirectory("drift-api-readiness-");
        Process? process = null;
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var store = new SqliteStore(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            await store.SubmitPhotoAsync(id, 101, "safe-a", new string('A', 64), now, ct);
            await store.RecordReviewCopyAsync(id, 101, 900, 123, now.AddMinutes(-11), ct);
            Assert.True(await store.WithdrawAsync(101, id, now, ct));

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Api.dll"));
            start.Environment.Clear();
            // Preserve runtime discovery on Windows and Linux, but not application secrets or overrides.
            foreach (var key in new[] { "PATH", "SystemRoot", "DOTNET_ROOT", "HOME", "USERPROFILE", "TEMP", "TMP" })
                if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
            start.Environment["Database__Path"] = path;
            start.Environment["AdminWeb__KeyRingPath"] = Path.Combine(directory.FullName, "keys");
            start.Environment["AdminWeb__Username"] = "smoke-admin";
            start.Environment["AdminWeb__Password"] = "temporary-smoke-password";
            process = Process.Start(start) ?? throw new InvalidOperationException("API process did not start.");
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(2) };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            HttpResponseMessage? response = null;
            while (response is null)
            {
                if (process.HasExited) throw new InvalidOperationException($"API exited with code {process.ExitCode}.");
                try { response = await client.GetAsync("/health/ready", deadline.Token); }
                catch (HttpRequestException) { await Task.Delay(100, deadline.Token); }
                catch (TaskCanceledException) when (!deadline.IsCancellationRequested) { }
            }
            using (response)
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal("blind_review_copy_cleanup_stalled", body.RootElement.GetProperty("reason").GetString());
                Assert.Equal(1, body.RootElement.GetProperty("stalledBlindReviewCopies").GetInt32());
            }
            var copy = Assert.Single(await store.GetDueReviewCopiesAsync(now, ct));
            await store.FinishReviewCopyAsync(copy.Id, true, now, ct);
            using var ready = await client.GetAsync("/health/ready", deadline.Token);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
                process.Dispose();
            }
            // Windows may release SQLite's WAL handles shortly after the process exits.
            for (var attempt = 0; ; attempt++)
            {
                try { directory.Delete(recursive: true); break; }
                catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(100);
                }
            }
        }
    }
}
