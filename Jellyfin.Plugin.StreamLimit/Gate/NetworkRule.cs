using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.StreamLimit.Configuration;

namespace Jellyfin.Plugin.StreamLimit.Gate;

/// <summary>
/// The answer of the slot tracker to a device that wants to stream.
/// </summary>
public enum SlotDecision
{
    /// <summary>
    /// The device may stream.
    /// </summary>
    Allowed,

    /// <summary>
    /// The user is at their stream limit.
    /// </summary>
    LimitReached,

    /// <summary>
    /// The user is already streaming from another network.
    /// </summary>
    OtherNetwork,

    /// <summary>
    /// Like <see cref="OtherNetwork"/>, for a device that was streaming and changed network
    /// while another device of the user kept streaming. Its own stream no longer counts.
    /// </summary>
    MovedToOtherNetwork,
}

/// <summary>
/// What the slot tracker needs to apply the "one network at a time" rule to a request.
/// </summary>
/// <param name="Enforce">Whether the rule applies to the user.</param>
/// <param name="Current">The network of the request (see <see cref="ClientNetwork"/>), null when unknown.</param>
/// <param name="Playing">The network of each device the session manager reports as playing.</param>
public sealed record NetworkCheck(bool Enforce, string? Current, IReadOnlyDictionary<string, string> Playing)
{
    /// <summary>
    /// Gets the check that never refuses anything.
    /// </summary>
    public static NetworkCheck None { get; } = new(false, null, new Dictionary<string, string>());
}

/// <summary>
/// The "one network at a time" rule: all the simultaneous streams of a user must come from
/// the same network. The stream limit still applies within it.
/// </summary>
public static class NetworkRule
{
    /// <summary>
    /// Whether the rule applies to a user.
    /// </summary>
    /// <param name="configuration">The configuration.</param>
    /// <param name="hasOwnLimit">Whether the user has their own stream limit.</param>
    /// <param name="isExempt">Whether the user is exempt from every limit.</param>
    /// <returns>True when the user's streams must share one network.</returns>
    public static bool Applies(PluginConfiguration configuration, bool hasOwnLimit, bool isExempt)
        => configuration.SingleNetworkPerUser
           && !isExempt
           && !(configuration.SingleNetworkExemptsOwnLimits && hasOwnLimit);

    /// <summary>
    /// Whether a stream is on another network than a request, from every network known for it.
    /// One match is enough to say no: a phone that left home while paused must not count against
    /// the devices that stayed there, nor against those of the place it is in now. Nothing known
    /// never conflicts.
    /// </summary>
    /// <param name="current">The network of the request.</param>
    /// <param name="known">The networks known for the other stream (where it started, where its session is).</param>
    /// <returns>True when at least one network is known and none is the request's.</returns>
    public static bool IsElsewhere(string current, params string?[] known)
        => known.Any(n => n is not null)
           && !known.Contains(current, StringComparer.Ordinal);

    /// <summary>
    /// Whether a stream that just started is on a different network than another one of the
    /// user. An unknown network never conflicts.
    /// </summary>
    /// <param name="startingKey">The stream key of the starting session.</param>
    /// <param name="startingNetwork">Its network.</param>
    /// <param name="playing">The network of each playing stream of the user.</param>
    /// <param name="getStartNetwork">Gets the network a stream started from, null when unknown.</param>
    /// <returns>True when another stream is on another network.</returns>
    public static bool ConflictsWithPlaying(
        string startingKey,
        string? startingNetwork,
        IReadOnlyDictionary<string, string> playing,
        Func<string, string?> getStartNetwork)
        => startingNetwork is not null
           && playing.Any(p => !string.Equals(p.Key, startingKey, StringComparison.OrdinalIgnoreCase)
                               && IsElsewhere(startingNetwork, p.Value, getStartNetwork(p.Key)));
}
