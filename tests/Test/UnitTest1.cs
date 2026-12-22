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
        public async Task Photo_preflight_rejects_uploads_without_active_compose_state()
        {
            var fx = new Fixture();

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => fx.Service.ValidatePhotoSubmissionAsync(1001, "caption", Ct));

            Assert.Contains("开始编辑瓶子", error.Message);
        }

        [Fact]
        public async Task Photo_preflight_enforces_content_limit_before_download()
        {
            var fx = new Fixture();
            await fx.Service.StartComposeAsync(1001, Ct);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => fx.Service.ValidatePhotoSubmissionAsync(1001, new string('x', 501), Ct));

            Assert.Contains("最多 500 字", error.Message);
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

        [Fact]
        public async Task PickupAsync_does_not_return_expired_bottles()
        {
            var fx = new Fixture(new BottleOptions { ExpireDays = 1 });
            await PublishBottleAsync(fx, 2002, "expired bottle");
            fx.Clock.Advance(TimeSpan.FromDays(2));
            await PublishBottleAsync(fx, 1001, "picker bottle");

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => fx.Service.PickupAsync(1001, Ct));

            Assert.Contains("没有可捞的瓶子", ex.Message);
        }

        [Fact]
        public async Task PickupAsync_does_not_return_future_bottles()
        {
            var fx = new Fixture();
            await PublishBottleAsync(fx, 1001, "picker bottle");
            await fx.Bottles.AddAsync(new Domain.Bottles.Bottle
            {
                Id = Guid.NewGuid(),
                BottleNo = "20260916-future01",
                AuthorUserId = 2002,
                Content = "not published yet",
                CreatedAt = fx.Clock.UtcNow.AddMinutes(5)
            }, Ct);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fx.Service.PickupAsync(1001, Ct));

            Assert.Contains("没有可捞的瓶子", error.Message);
            Assert.Equal(1, (await fx.Users.GetAsync(1001, Ct)).PickupQuota);
        }

        [Fact]
        public async Task PickupAsync_excludes_bottles_by_currently_banned_authors()
        {
            var fx = new Fixture();
            await PublishBottleAsync(fx, 2002, "banned author's bottle");
            await fx.Bans.BanAsync(2002, fx.Clock.UtcNow.AddDays(1), "test", Ct);
            await PublishBottleAsync(fx, 1001, "picker bottle");

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fx.Service.PickupAsync(1001, Ct));

            Assert.Contains("没有可捞的瓶子", error.Message);
            Assert.Equal(1, (await fx.Users.GetAsync(1001, Ct)).PickupQuota);
        }

        [Fact]
        public async Task PickupAsync_stops_offering_bottles_at_configured_limit()
        {
            var fx = new Fixture(new BottleOptions { MaxPickupCount = 1 });
            await PublishBottleAsync(fx, 2002, "limited bottle");
            var bottle = (await fx.Bottles.ListByAuthorAsync(2002, 0, 1, Ct))[0];
            await PublishBottleAsync(fx, 1001, "first picker bottle");
            var firstPickerBottle = (await fx.Bottles.ListByAuthorAsync(1001, 0, 1, Ct))[0];
            await fx.Service.PickupAsync(1001, Ct);
            await fx.Service.DeleteMyBottleAsync(1001, firstPickerBottle.Id, Ct);

            await PublishBottleAsync(fx, 3003, "temporary bottle");
            var temporaryBottle = (await fx.Bottles.ListByAuthorAsync(3003, 0, 1, Ct))[0];
            await fx.Service.DeleteMyBottleAsync(3003, temporaryBottle.Id, Ct);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => fx.Service.PickupAsync(3003, Ct));

            Assert.Contains("没有可捞的瓶子", ex.Message);
            Assert.Equal(1, await fx.Pickups.CountPickupsAsync(bottle.Id, Ct));
        }

        [Fact]
        public async Task LikeBottleAsync_requires_pickup_and_rejects_duplicate_likes()
        {
            var fx = new Fixture();
            await PublishBottleAsync(fx, 2002, "liked bottle");
            await PublishBottleAsync(fx, 1001, "picker bottle");
            var bottleId = (await fx.Service.PickupAsync(1001, Ct)).bottleId;

            Assert.Equal(1, await fx.Service.LikeBottleAsync(1001, bottleId, Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => fx.Service.LikeBottleAsync(1001, bottleId, Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => fx.Service.LikeBottleAsync(3003, bottleId, Ct));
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

            public Fixture(BottleOptions? options = null)
            {
                Service = new BottleService(Clock, Bottles, Pickups, Users, Blocks, Bans, options);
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
