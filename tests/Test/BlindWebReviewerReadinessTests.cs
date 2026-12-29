using Api;
using Application.Administration;
using Application.BlindExchange;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class BlindWebReviewerReadinessTests
{
    [Fact]
    public async Task Configured_reviewer_must_exist_and_be_enabled()
    {
        var dir = Directory.CreateTempSubdirectory("drift-reviewer-ready-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var options = new BlindExchangeOptions { Enabled = true, WebReviewerUsername = "reviewer" };
            Assert.False(await BlindWebReviewerReadiness.IsReadyAsync(store, options, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => BlindWebReviewerReadiness.ValidateAsync(store, options, ct));
            await store.BootstrapWebAdminAsync("reviewer", WebAdminPasswords.Hash("temporary-reviewer-password"), ct);
            await BlindWebReviewerReadiness.ValidateAsync(store, options, ct);
            Assert.True(await BlindWebReviewerReadiness.IsReadyAsync(store, options, ct));
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await db.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE WebAdminAccounts SET Enabled=0 WHERE Username='reviewer'";
            await cmd.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => BlindWebReviewerReadiness.ValidateAsync(store, options, ct));
            Assert.False(await BlindWebReviewerReadiness.IsReadyAsync(store, options, ct));
            options.Enabled = false;
            await BlindWebReviewerReadiness.ValidateAsync(store, options, ct);
        }
        finally { dir.Delete(recursive: true); }
    }
}
