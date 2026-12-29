using Application.Common;
using System.Net;

namespace Test;

public sealed class AdminListenerPolicyTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.2")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("192.0.2.1")]
    public void Rejects_local_wildcard_and_proxy_as_admin_clients(string address)
        => Assert.Throws<InvalidOperationException>(() => AdminListenerPolicy.ValidateAccessIps(
            [IPAddress.Parse(address)], [IPAddress.Parse("192.0.2.1")]));

    [Fact]
    public void Accepts_distinct_client_and_proxy_addresses()
    {
        AdminListenerPolicy.ValidateAccessIps([IPAddress.Parse("198.51.100.1")], [IPAddress.Loopback]);
        Assert.Throws<InvalidOperationException>(() => AdminListenerPolicy.ValidateAccessIps([], []));
    }

    [Theory]
    [InlineData(null, "http://127.0.0.1:5080")]
    [InlineData("http://127.0.0.1:5080", "http://127.0.0.1:5080")]
    [InlineData("http://[::1]:5080", "http://[::1]:5080")]
    public void Accepts_only_explicit_loopback(string? address, string expected)
        => Assert.Equal(expected, AdminListenerPolicy.Validate(address, false, false));

    [Theory]
    [InlineData("http://0.0.0.0:5080")]
    [InlineData("http://[::]:5080")]
    [InlineData("http://localhost:5080")]
    [InlineData("http://127.0.0.1:5080;http://0.0.0.0:80")]
    [InlineData("https://127.0.0.1:5080")]
    [InlineData("http://127.0.0.1:5080/admin")]
    [InlineData("http://user@127.0.0.1:5080")]
    public void Rejects_unsafe_addresses(string address)
        => Assert.Throws<InvalidOperationException>(() => AdminListenerPolicy.Validate(address, false, false));

    [Fact]
    public void Rejects_other_endpoint_sources()
    {
        Assert.Throws<InvalidOperationException>(() => AdminListenerPolicy.Validate(null, true, false));
        Assert.Throws<InvalidOperationException>(() => AdminListenerPolicy.Validate(null, false, true));
    }
}
