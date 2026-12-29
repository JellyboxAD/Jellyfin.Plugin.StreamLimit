using System.Net;
using Jellyfin.Plugin.StreamLimit.Gate;
using Xunit;

namespace Jellyfin.Plugin.StreamLimit.Tests;

public class ClientNetworkTests
{
    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("203.0.113.7:51820", "203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:bbbb::9", "2001:db8:1:2::/64")]
    [InlineData("[2001:db8:1:2:aaaa::1]:443", "2001:db8:1:2::/64")]
    [InlineData("100.64.3.2", "100.64.3.2")]
    [InlineData("172.32.0.1", "172.32.0.1")]
    public void PublicAddresses(string endPoint, string expected)
        => Assert.Equal(expected, ClientNetwork.FromEndPoint(endPoint));

    [Theory]
    [InlineData("192.168.1.20")]
    [InlineData("192.168.7.3")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.1")]
    [InlineData("169.254.1.1")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:192.168.1.20")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    public void LocalAddresses_AreOneNetwork(string endPoint)
        => Assert.Equal(ClientNetwork.Local, ClientNetwork.FromEndPoint(endPoint));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("not an address")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    public void UnknownAddresses_GiveNull(string? endPoint)
        => Assert.Null(ClientNetwork.FromEndPoint(endPoint));

    [Fact]
    public void NullAddress_GivesNull() => Assert.Null(ClientNetwork.FromAddress((IPAddress?)null));
}
