using Api;

namespace Test;

public sealed class TelegramInitDataVerifierTests
{
    // Independently generated HMAC-SHA256 vector, including UTF-8 user data.
    private const string Data = "user=%7B%22id%22%3A123456789%2C%22first_name%22%3A%22%E6%B5%8B%E8%AF%95%22%7D" +
        "&query_id=AAE&auth_date=1800000000&hash=c68f9c1cae209d65b743795245f42b1780d69aa550558dd010d9476cd3b91586";

    private static TelegramInitDataVerifier Verifier(long now = 1800000000, string token = "123:TEST") =>
        new(token, new FixedClock(DateTimeOffset.FromUnixTimeSeconds(now)));

    [Fact]
    public void Accepts_signed_data_in_any_order() => Assert.Equal(123456789L, Verifier().Verify(Data));

    [Fact]
    public void Rejects_tampering_wrong_token_and_duplicate_fields()
    {
        Assert.Null(Verifier().Verify(Data.Replace("123456789", "123456788")));
        Assert.Null(Verifier(token: "wrong").Verify(Data));
        Assert.Null(Verifier().Verify(Data + "&auth_date=1800000000"));
        Assert.Null(Verifier().Verify(Data + "&user=other"));
    }

    [Theory]
    [InlineData(1799999969L)]
    [InlineData(1800000301L)]
    public void Rejects_future_or_expired_data(long now) => Assert.Null(Verifier(now).Verify(Data));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hash=zz&auth_date=1")]
    [InlineData("hash=000000000000000000000000000000000000000000000000000000000000000z&auth_date=1800000000")]
    public void Rejects_malformed_data(string? data) => Assert.Null(Verifier().Verify(data));

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
