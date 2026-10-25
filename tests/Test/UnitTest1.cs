using Application.Bottles;
using Application.Common;
using Infrastructure.Bottles;
using Infrastructure.Risk;
using Infrastructure.Users;

namespace Test
{
    public class BottleServiceTests
    {
        private static readonly CancellationToken Ct = CancellationToken.None;

        [Fact]
        public async Task PublishAsync_adds_pickup_quota_and_clears_draft()
        {
            var fx = new Fixture();

            await fx.Service.StartComposeAsync(1001, Ct);
            await fx.Service.AppendDraftAsync(1001, "hello bottle", Ct);

            var published = await fx.Service.PublishAsync(1001, Ct);
            var state = await fx.Users.GetAsync(1001, Ct);

            Assert.NotEqual(Guid.Empty, published.bottleId);
            Assert.Matches(@"^\d{8}-[a-z0-9]{8}$", published.bottleNo);
            Assert.Equal(1, published.pickupQuota);
            Assert.Equal(1, state.PickupQuota);
            Assert.False(state.IsComposing);
            Assert.Equal("", state.Draft);
        }

        [Fact]
        public async Task PickupAsync_does_not_return_own_bottle()
        {
            var fx = new Fixture();

            await PublishBottleAsync(fx, 1001, "my own bottle");

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => fx.Service.PickupAsync(1001, Ct));

            Assert.Contains("没有可捞的瓶子", ex.Message);
        }

        [Fact]
        public async Task PickupAsync_consumes_quota_and_prevents_duplicate_pickup()
        {
            var fx = new Fixture();

            await PublishBottleAsync(fx, 1001, "from picker");
            await PublishBottleAsync(fx, 2002, "from author");

            var picked = await fx.Service.PickupAsync(1001, Ct);
            Assert.Equal("from author", picked.content);
            Assert.Equal(0, picked.pickupQuota);

            fx.Clock.Advance(TimeSpan.FromMinutes(1));
            await PublishBottleAsync(fx, 1001, "another picker bottle");

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => fx.Service.PickupAsync(1001, Ct));

            Assert.Contains("没有可捞的瓶子", ex.Message);
        }

        [Fact]
        public async Task PickupAsync_filters_blocked_authors()
        {
            var fx = new Fixture();

            await PublishBottleAsync(fx, 1001, "from picker");
            await PublishBottleAsync(fx, 2002, "blocked author bottle");
            await fx.Blocks.AddBlockAsync(1001, 2002, fx.Clock.UtcNow, Ct);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => fx.Service.PickupAsync(1001, Ct));

            Assert.Contains("没有可捞的瓶子", ex.Message);
            var state = await fx.Users.GetAsync(1001, Ct);
            Assert.Equal(1, state.PickupQuota);
        }

        private static async Task PublishBottleAsync(Fixture fx, long userId, string content)
        {
            await fx.Service.StartComposeAsync(userId, Ct);
            await fx.Service.AppendDraftAsync(userId, content, Ct);
            await fx.Service.PublishAsync(userId, Ct);
            fx.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        private sealed class Fixture
        {
            public FakeClock Clock { get; } = new();
            public InMemoryBottleRepository Bottles { get; } = new();
            public InMemoryPickupRepository Pickups { get; } = new();
            public InMemoryUserStateRepository Users { get; } = new();
            public InMemoryUserBlockRepository Blocks { get; } = new();
            public InMemoryBanRepository Bans { get; } = new();
            public BottleService Service { get; }

            public Fixture()
            {
                Service = new BottleService(Clock, Bottles, Pickups, Users, Blocks, Bans);
            }
        }

        private sealed class FakeClock : IClock
        {
            public DateTimeOffset UtcNow { get; private set; } =
                new(2026, 09, 16, 0, 0, 0, TimeSpan.Zero);

            public void Advance(TimeSpan time)
            {
                UtcNow = UtcNow.Add(time);
            }
        }
    }
}
