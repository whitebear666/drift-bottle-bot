using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Test;

public sealed class ReferralTests
{
    [Fact]
    public async Task Registration_rewards_both_once_even_when_retried_concurrently()
    {
        var dir = Directory.CreateTempSubdirectory("drift-referral-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            Assert.True(await store.RegisterUserAsync(10, now, 3, ct));
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
                Task.Run(() => store.RegisterWithReferralAsync(20, 10, now, 3, ct))));
            Assert.Single(results.Where(x => x));
            Assert.Equal(6, (await store.GetAsync(10, ct)).PickupQuota);
            Assert.Equal(6, (await store.GetAsync(20, ct)).PickupQuota);
            await store.RegisterWithReferralAsync(30, 30, now, 3, ct);
            await store.RegisterWithReferralAsync(40, 999, now, 3, ct);
            Assert.Equal(3, (await store.GetAsync(30, ct)).PickupQuota);
            Assert.Equal(3, (await store.GetAsync(40, ct)).PickupQuota);
        }
        finally { dir.Delete(recursive: true); }
    }
}
