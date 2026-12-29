using Api;
using System.Net;

namespace Test;

public sealed class TurnstileVerifierTests
{
    [Fact]
    public void Production_requires_an_explicit_challenge_or_network_decision()
    {
        var disabled = new TurnstileSettings(false, "", "", "");
        Assert.Throws<InvalidOperationException>(() => disabled.ValidateProductionDecision(false));
        disabled.ValidateProductionDecision(true);
        Settings.ValidateProductionDecision(false);
        Assert.Throws<InvalidOperationException>(() => (Settings with { SecretKey = "" }).ValidateProductionDecision(true));
    }

    private static readonly TurnstileSettings Settings = new(true, "site", "secret", "admin.example.com");

    [Theory]
    [InlineData("""{"success":true,"hostname":"admin.example.com","action":"admin_login"}""", true)]
    [InlineData("""{"success":false}""", false)]
    [InlineData("""{"success":true,"hostname":"other.example.com","action":"admin_login"}""", false)]
    [InlineData("""{"success":true,"hostname":"admin.example.com","action":"other"}""", false)]
    [InlineData("not json", false)]
    public async Task Requires_success_expected_hostname_and_action(string json, bool expected)
    {
        using var client = new HttpClient(new StubHandler(json));
        Assert.Equal(expected, await new TurnstileVerifier(client, Settings).VerifyAsync("token", CancellationToken.None));
    }

    [Fact]
    public async Task Network_failure_and_missing_token_fail_closed()
    {
        using var client = new HttpClient(new StubHandler(null));
        var verifier = new TurnstileVerifier(client, Settings);
        Assert.False(await verifier.VerifyAsync("", CancellationToken.None));
        Assert.False(await verifier.VerifyAsync("token", CancellationToken.None));
        Assert.True(await new TurnstileVerifier(client, Settings with { Enabled = false }).VerifyAsync("", CancellationToken.None));
    }

    [Fact]
    public void Enabled_configuration_requires_all_keys_and_hostname()
    {
        Assert.Throws<InvalidOperationException>(() => (Settings with { SecretKey = "" }).Validate());
        Assert.Throws<InvalidOperationException>(() => (Settings with { Hostname = "https://bad" }).Validate());
        Settings.Validate();
    }

    private sealed class StubHandler(string? json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("challenges.cloudflare.com", request.RequestUri?.Host);
            if (json is null) throw new HttpRequestException("offline");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
