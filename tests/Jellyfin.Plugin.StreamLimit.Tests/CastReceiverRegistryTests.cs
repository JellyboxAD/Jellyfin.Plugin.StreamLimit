using System;
using Jellyfin.Plugin.StreamLimit.Gate;
using Xunit;

namespace Jellyfin.Plugin.StreamLimit.Tests;

public class CastReceiverRegistryTests
{
    private static readonly Guid User = Guid.Parse("38a5a5bb-90ab-4590-837d-16bcb0b1c1f0");
    private static readonly Guid OtherUser = Guid.Parse("6c3f7c1e-2d4b-4a8f-9e01-abcdefabcdef");
    private static readonly Guid Movie = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherMovie = Guid.Parse("99999999-2222-3333-4444-555555555555");

    private readonly TestClock _clock = new();

    [Fact]
    public void FirstBytes_BeforeThePlaybackReport_BelongToTheReceiver()
    {
        var registry = new CastReceiverRegistry(_clock);
        registry.Remember(User, "phone", "tv", Movie);

        Assert.Equal("tv", registry.Resolve(User, "PHONE", Movie, _ => false));
    }

    [Fact]
    public void LaterBytes_BelongToTheReceiver_OnlyWhileItPlaysTheItem()
    {
        var registry = new CastReceiverRegistry(_clock);
        registry.Remember(User, "phone", "tv", Movie);
        _clock.Advance(TimeSpan.FromHours(2));

        Assert.Equal("tv", registry.Resolve(User, "phone", Movie, id => id == "tv"));
        Assert.Equal("phone", registry.Resolve(User, "phone", Movie, _ => false));
    }

    [Fact]
    public void OtherItemsUsersAndTokens_AreLeftAlone()
    {
        var registry = new CastReceiverRegistry(_clock);
        registry.Remember(User, "phone", "tv", Movie);

        Assert.Equal("phone", registry.Resolve(User, "phone", OtherMovie, _ => true));
        Assert.Equal("phone", registry.Resolve(OtherUser, "phone", Movie, _ => true));
        Assert.Equal("laptop", registry.Resolve(User, "laptop", Movie, _ => true));
    }

    [Fact]
    public void ThePhonePlayingTheItemItself_ForgetsTheReceiver()
    {
        var registry = new CastReceiverRegistry(_clock);
        registry.Remember(User, "phone", "tv", Movie);
        registry.Remember(User, "phone", "Phone", Movie);

        Assert.Equal("phone", registry.Resolve(User, "phone", Movie, _ => true));
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public void ANewCast_ReplacesTheReceiver()
    {
        var registry = new CastReceiverRegistry(_clock);
        registry.Remember(User, "phone", "bedroom", Movie);
        registry.Remember(User, "phone", "tv", Movie);

        Assert.Equal("tv", registry.Resolve(User, "phone", Movie, _ => false));
    }

    [Theory]
    [InlineData(null, "tv")]
    [InlineData("phone", null)]
    [InlineData("", "")]
    public void UnknownDevices_AreNotRemembered(string? tokenDevice, string? requestDevice)
    {
        var registry = new CastReceiverRegistry(_clock);
        registry.Remember(User, tokenDevice, requestDevice, Movie);

        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public void OldNegotiations_Expire_AndArePruned()
    {
        var registry = new CastReceiverRegistry(_clock);
        registry.Remember(User, "phone", "tv", Movie);
        _clock.Advance(CastReceiverRegistry.Lifetime + TimeSpan.FromSeconds(1));

        Assert.Equal("phone", registry.Resolve(User, "phone", Movie, _ => true));

        registry.Remember(User, "phone", "tv", OtherMovie);
        Assert.Equal(1, registry.Count);
    }
}
