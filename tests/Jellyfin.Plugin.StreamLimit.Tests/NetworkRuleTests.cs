using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using Jellyfin.Plugin.StreamLimit.Configuration;
using Jellyfin.Plugin.StreamLimit.Gate;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamLimit.Tests;

public class NetworkRuleTests
{
    private const string Home = "203.0.113.7";
    private const string Other = "198.51.100.4";

    private static readonly Guid User = Guid.Parse("38a5a5bb-90ab-4590-837d-16bcb0b1c1f0");

    private readonly TestClock _clock = new();
    private readonly StreamSlotTracker _tracker;

    public NetworkRuleTests()
    {
        _tracker = new StreamSlotTracker(_clock);
    }

    private static NetworkCheck From(string? network, params (string Device, string Network)[] playing)
        => new(true, network, playing.ToDictionary(p => p.Device, p => p.Network, StringComparer.OrdinalIgnoreCase));

    private SlotDecision Enter(string device, string? network, int limit = 3)
        => _tracker.Enter(User, device, limit, [], From(network));

    // -------------------------------- the requested behaviour --------------------------------
    [Fact]
    public void SameNetwork_UpToTheLimit()
    {
        Assert.Equal(SlotDecision.Allowed, Enter("tv", Home));
        Assert.Equal(SlotDecision.Allowed, Enter("phone", Home));
        Assert.Equal(SlotDecision.Allowed, Enter("tablet", Home));

        Assert.Equal(SlotDecision.LimitReached, Enter("laptop", Home));
    }

    [Fact]
    public void OtherNetwork_IsRefusedFromTheSecondStream()
    {
        Assert.Equal(SlotDecision.Allowed, Enter("tv", Home));

        Assert.Equal(SlotDecision.OtherNetwork, Enter("phone", Other));
        // The refused device took nothing: home still has its other two streams.
        Assert.Equal(SlotDecision.Allowed, Enter("tablet", Home));
        Assert.Equal(SlotDecision.Allowed, Enter("laptop", Home));
    }

    [Fact]
    public void OtherNetwork_IsAllowedOnceTheFirstStops()
    {
        Enter("tv", Home);
        _tracker.ReleaseDevice(User, "tv");

        Assert.Equal(SlotDecision.Allowed, Enter("phone", Other));
        Assert.Equal(SlotDecision.OtherNetwork, Enter("tv", Home));
    }

    [Fact]
    public void OtherUsers_AreNotCompared()
    {
        Enter("tv", Home);

        Assert.Equal(SlotDecision.Allowed, _tracker.Enter(Guid.NewGuid(), "phone", 3, [], From(Other)));
    }

    // ------------------------------------ changing network -----------------------------------
    [Fact]
    public void SingleDevice_MayChangeNetwork()
    {
        Enter("phone", Home);

        Assert.Equal(SlotDecision.Allowed, Enter("phone", Other));
        // Its network followed: the old one is now the other place.
        Assert.Equal(SlotDecision.OtherNetwork, Enter("tv", Home));
        Assert.Equal(SlotDecision.Allowed, Enter("tv", Other));
    }

    [Fact]
    public void DeviceThatMoves_IsRefused_AndTheOneThatStaysIsNot()
    {
        Enter("tv", Home);
        Enter("phone", Home);

        Assert.Equal(SlotDecision.MovedToOtherNetwork, Enter("phone", Other));

        Assert.Equal(SlotDecision.Allowed, Enter("tv", Home));
        Assert.Equal(["tv"], _tracker.GetHeldDevices(User, []));
        Assert.Equal(SlotDecision.OtherNetwork, Enter("phone", Other));
        // Back home, it plays again.
        Assert.Equal(SlotDecision.Allowed, Enter("phone", Home));
    }

    [Fact]
    public void HomeAddressChange_RecoversByItself()
    {
        // The router got a new address: every device of the home shows up from it.
        Enter("tv", Home);
        Enter("phone", Home);

        Assert.Equal(SlotDecision.MovedToOtherNetwork, Enter("tv", Other));
        Assert.Equal(SlotDecision.Allowed, Enter("phone", Other));
        Assert.Equal(SlotDecision.Allowed, Enter("tv", Other));
    }

    [Fact]
    public void DeviceThatMoves_WhileItsOldResponseStillWrites_KeepsItsSlot()
    {
        Enter("tv", Home);
        Enter("phone", Home);
        _tracker.BeginRequest(User, "phone", network: Home);

        Assert.Equal(SlotDecision.MovedToOtherNetwork, Enter("phone", Other));
        Assert.Equal(["phone", "tv"], _tracker.GetHeldDevices(User, []).Order());
        Assert.Equal(SlotDecision.Allowed, Enter("tv", Home));
    }

    // ----------------------------- devices known from their session ---------------------------
    [Fact]
    public void PausedDevice_WithoutTraffic_StillHoldsItsNetwork()
    {
        var check = From(Other, ("tv", Home));

        Assert.Equal(SlotDecision.OtherNetwork, _tracker.Enter(User, "phone", 3, ["tv"], check));
        Assert.Equal(SlotDecision.OtherNetwork, _tracker.Check(User, "phone", 3, ["tv"], check));
        Assert.Equal(SlotDecision.Allowed, _tracker.Enter(User, "phone", 3, ["tv"], From(Home, ("tv", Home))));
    }

    [Fact]
    public void DeviceResumedElsewhere_AfterItsSlotExpired_IsRefused()
    {
        // The session already carries the new address, so it must not pass as "did not move".
        Enter("tv", Home);

        var decision = _tracker.Enter(User, "phone", 3, ["phone"], From(Other, ("phone", Other)));

        Assert.Equal(SlotDecision.MovedToOtherNetwork, decision);
    }

    [Fact]
    public void PausedDevice_Resumes_WhenNothingElsePlays()
        => Assert.Equal(SlotDecision.Allowed, _tracker.Enter(User, "tv", 3, ["tv"], From(Home, ("tv", Home))));

    [Fact]
    public void SlotNetwork_WinsOverTheSessionOne()
    {
        Enter("tv", Home);

        Assert.Equal(SlotDecision.Allowed, _tracker.Enter(User, "phone", 3, ["tv"], From(Home, ("tv", Other))));
    }

    // ------------ a device that left home without asking for media (paused, on its buffer) -----
    // Its session already carries the new address; only its next media request can be refused.
    private void TvAndPhoneAtHome_PhoneLeavesWhilePaused()
    {
        Enter("tv", Home);
        Enter("phone", Home);
        _clock.Advance(TimeSpan.FromSeconds(80));
    }

    private SlotDecision EnterAfterPhoneLeft(string device, string network)
        => _tracker.Enter(User, device, 3, ["tv", "phone"], From(network, ("tv", Home), ("phone", Other)));

    [Fact]
    public void PhoneLeftWhilePaused_DevicesAtHomeAreNotBlocked()
    {
        TvAndPhoneAtHome_PhoneLeavesWhilePaused();

        Assert.Equal(SlotDecision.Allowed, _tracker.Check(User, "tv", 3, ["tv", "phone"], From(Home, ("tv", Home), ("phone", Other))));
        // The TV resumes after its slot expired, and a new device starts at home.
        Assert.Equal(SlotDecision.Allowed, EnterAfterPhoneLeft("tv", Home));
        Assert.Equal(SlotDecision.Allowed, EnterAfterPhoneLeft("tablet", Home));
    }

    [Fact]
    public void PhoneLeftWhilePaused_IsRefusedWhenItAsksForMedia()
    {
        TvAndPhoneAtHome_PhoneLeavesWhilePaused();

        Assert.Equal(SlotDecision.MovedToOtherNetwork, EnterAfterPhoneLeft("phone", Other));
        Assert.Equal(SlotDecision.OtherNetwork, EnterAfterPhoneLeft("laptop", Other));
        // The refusal must not have moved its start network.
        Assert.Equal(Home, _tracker.GetStartNetwork(User, "phone"));
    }

    [Fact]
    public void PhoneAloneLeftWhilePaused_DoesNotBlockWhereItIsNow()
    {
        Enter("phone", Home);
        _clock.Advance(TimeSpan.FromSeconds(80));

        Assert.Equal(SlotDecision.Allowed, _tracker.Enter(User, "laptop", 3, ["phone"], From(Other, ("phone", Other))));
    }

    [Fact]
    public void PausedDevice_StillRefusesAThirdNetwork()
    {
        Enter("phone", Home);
        _clock.Advance(TimeSpan.FromSeconds(80));

        Assert.Equal(SlotDecision.OtherNetwork, _tracker.Enter(User, "laptop", 3, ["phone"], From("192.0.2.9", ("phone", Other))));
    }

    [Fact]
    public void StartNetwork_FollowsAdmissions_AndIsForgottenAfterItsLifetime()
    {
        Enter("phone", Home);
        Enter("phone", null);
        Assert.Equal(Home, _tracker.GetStartNetwork(User, "PHONE"));
        Enter("phone", Other);
        Assert.Equal(Other, _tracker.GetStartNetwork(User, "phone"));
        Assert.Null(_tracker.GetStartNetwork(Guid.NewGuid(), "phone"));

        _clock.Advance(StreamSlotTracker.StartNetworkLifetime);
        _tracker.Sweep();
        Assert.Equal(Other, _tracker.GetStartNetwork(User, "phone"));

        _clock.Advance(TimeSpan.FromSeconds(1));
        _tracker.Sweep();
        Assert.Null(_tracker.GetStartNetwork(User, "phone"));
    }

    // -------------------------------------- never on a guess ----------------------------------
    [Fact]
    public void UnknownNetworks_NeverConflict()
    {
        Enter("tv", null);
        Assert.Equal(SlotDecision.Allowed, Enter("phone", Home));
        Assert.Equal(SlotDecision.Allowed, Enter("tablet", null));
        Assert.Equal(SlotDecision.LimitReached, Enter("laptop", null));
    }

    [Fact]
    public void AbandonedSlot_DoesNotHoldItsNetwork()
    {
        Enter("closed-tab", Home);
        _clock.Advance(StreamSlotTracker.AbandonedAfter + TimeSpan.FromSeconds(1));

        Assert.Equal(SlotDecision.Allowed, _tracker.Check(User, "phone", 3, [], From(Other)));
        Assert.Equal(SlotDecision.Allowed, Enter("phone", Other));
    }

    [Fact]
    public void RuleOff_IgnoresNetworks_ButRemembersThem()
    {
        var off = NetworkCheck.None;
        _tracker.Enter(User, "tv", 3, [], off with { Current = Home });
        Assert.Equal(SlotDecision.Allowed, _tracker.Enter(User, "phone", 3, [], off with { Current = Other }));
        _tracker.ReleaseDevice(User, "phone");

        // Turned on while the TV plays: its network is already known.
        Assert.Equal(SlotDecision.OtherNetwork, Enter("phone", Other));
    }

    [Fact]
    public void Check_ClaimsAndReleasesNothing()
    {
        Enter("tv", Home);
        Enter("phone", Home);

        Assert.Equal(SlotDecision.MovedToOtherNetwork, _tracker.Check(User, "phone", 3, [], From(Other)));
        Assert.Equal(["phone", "tv"], _tracker.GetHeldDevices(User, []).Order());
        Assert.Equal(SlotDecision.Allowed, _tracker.Check(User, "tablet", 3, [], From(Home)));
        Assert.Equal(SlotDecision.LimitReached, _tracker.Check(User, "tablet", 2, [], From(Home)));
    }

    // ------------------------------------- who it applies to ----------------------------------
    [Theory]
    [InlineData(false, true, false, false, false)] // rule off
    [InlineData(true, true, false, false, true)] // default limit
    [InlineData(true, true, true, false, false)] // own limit, excepted
    [InlineData(true, false, true, false, true)] // own limit, not excepted
    [InlineData(true, false, false, true, false)] // administrator
    public void Applies(bool enabled, bool exemptOwnLimits, bool hasOwnLimit, bool isExempt, bool expected)
    {
        var configuration = new PluginConfiguration
        {
            SingleNetworkPerUser = enabled,
            SingleNetworkExemptsOwnLimits = exemptOwnLimits,
        };

        Assert.Equal(expected, NetworkRule.Applies(configuration, hasOwnLimit, isExempt));
    }

    // ------------------------------------- playback start -------------------------------------
    [Fact]
    public void ConflictsWithPlaying_ComparesWithTheOtherStreamsOnly()
    {
        bool Conflicts(string key, string? network, IReadOnlyDictionary<string, string> others)
            => NetworkRule.ConflictsWithPlaying(key, network, others, _ => null);

        var playing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["tv"] = Home, ["phone"] = Other };

        Assert.True(Conflicts("phone", Other, playing));
        Assert.True(Conflicts("tablet", Home, playing));
        Assert.False(Conflicts("tablet", null, playing));

        playing.Remove("phone");
        Assert.False(Conflicts("tablet", Home, playing));
        Assert.False(Conflicts("TV", Other, playing));
    }

    [Fact]
    public void ConflictsWithPlaying_NextEpisodeAtHome_AfterThePhoneLeft()
    {
        _tracker.RememberNetwork(User, "tv", Home);
        _tracker.RememberNetwork(User, "phone", Home);
        var playing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["tv"] = Home, ["phone"] = Other };
        bool Conflicts(string key, string network)
            => NetworkRule.ConflictsWithPlaying(key, network, playing, k => _tracker.GetStartNetwork(User, k));

        Assert.False(Conflicts("tv", Home));
        Assert.False(Conflicts("tablet", Home));
        // The one that left is stopped at its own next start.
        Assert.True(Conflicts("phone", Other));
    }

    [Fact]
    public void GetPlayingNetworks_UsesPlayingSessionsWithAKnownAddress()
    {
        var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        SessionInfo Session(string device, string? endPoint, DateTime checkIn) => new(null!, NullLogger.Instance)
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = User,
            DeviceId = device,
            RemoteEndPoint = endPoint,
            NowPlayingItem = new BaseItemDto(),
            LastPlaybackCheckIn = checkIn,
        };

        var networks = PlayingSessions.GetPlayingNetworks(
            [
                Session("tv", Home, now),
                Session("TV", Other, now.AddSeconds(-20)),
                Session("unknown", null, now),
                Session("ghost", Other, now - PlayingSessions.StaleAfter - TimeSpan.FromSeconds(1)),
                Session("stopped", Other, now),
            ],
            User,
            now,
            s => s.DeviceId == "stopped");

        Assert.Equal(Home, Assert.Single(networks).Value);
    }

    // ---------------------------------------- reporting ----------------------------------------
    [Fact]
    public void Block_IsReportedWithItsOwnReasonAndText()
    {
        var blocked = new BlockedStream(User, "alice", "dev", "Phone", "Web", Other, 3, "HTTP gate", 1, "TV", OtherNetwork: true);
        Assert.Equal("Already playing from another IP address", BlockActivityLogger.Describe(blocked).ShortOverview);

        var configuration = new PluginConfiguration { MessageText = "limit", NetworkMessageText = "elsewhere" };
        Assert.Equal("elsewhere", configuration.GetMessageText(otherNetwork: true));
        Assert.Equal("limit", configuration.GetMessageText(otherNetwork: false));

        configuration.NetworkMessageText = " ";
        Assert.Equal(PluginConfiguration.DefaultNetworkMessageText, configuration.GetMessageText(otherNetwork: true));
    }

    [Fact]
    public void ExistingSettings_LoadWithTheRuleOff()
    {
        const string Xml = "<StreamLimiterConfiguration><ConfigVersion>1</ConfigVersion>"
                           + "<UserStreamLimits>{\"38a5a5bb90ab4590837d16bcb0b1c1f0\":10}</UserStreamLimits>"
                           + "<DefaultMaxStreams>1</DefaultMaxStreams></StreamLimiterConfiguration>";
        using var reader = new StringReader(Xml);
        var configuration = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader)!;

        Assert.Equal(1, configuration.DefaultMaxStreams);
        Assert.False(configuration.SingleNetworkPerUser);
        Assert.True(configuration.SingleNetworkExemptsOwnLimits);
        Assert.Equal(PluginConfiguration.DefaultNetworkMessageText, configuration.NetworkMessageText);
    }
}
