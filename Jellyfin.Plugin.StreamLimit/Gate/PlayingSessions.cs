using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Session;

namespace Jellyfin.Plugin.StreamLimit.Gate;

/// <summary>
/// Single definition of "a device currently streaming" shared by the HTTP gate and
/// the reactive PlaybackStart limiter, so both enforcement layers count the same way.
/// </summary>
public static class PlayingSessions
{
    /// <summary>
    /// How long a playing session may go without a playback check-in before it stops counting.
    /// A crashed client's session keeps NowPlayingItem set (and IsActive stays true for clients
    /// without a remote-control channel) until Jellyfin's 5-10 minute reaper runs; it must not
    /// lock the user out that long.
    /// </summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Gets the distinct device ids of the user's sessions that are actively playing.
    /// </summary>
    /// <param name="sessions">All server sessions.</param>
    /// <param name="userId">The user.</param>
    /// <param name="utcNow">Current UTC time.</param>
    /// <param name="isExcluded">Optional filter for sessions that must not count (devices the limiter just stopped).</param>
    /// <returns>Distinct device ids (case-insensitive).</returns>
    public static IReadOnlyCollection<string> GetPlayingDeviceIds(
        IEnumerable<SessionInfo> sessions,
        Guid userId,
        DateTime utcNow,
        Func<SessionInfo, bool>? isExcluded = null)
        => Playing(sessions, userId, utcNow, isExcluded)
            .Where(s => !string.IsNullOrEmpty(s.DeviceId))
            .Select(s => s.DeviceId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>
    /// Gets one key per stream the user is actively playing: the device id, or the session id
    /// for a session without a device id (so it is never silently left out of the count).
    /// </summary>
    /// <param name="sessions">All server sessions.</param>
    /// <param name="userId">The user.</param>
    /// <param name="utcNow">Current UTC time.</param>
    /// <param name="isExcluded">Optional filter for sessions that must not count (devices the limiter just stopped).</param>
    /// <returns>Distinct stream keys (case-insensitive).</returns>
    public static HashSet<string> GetPlayingStreamKeys(
        IEnumerable<SessionInfo> sessions,
        Guid userId,
        DateTime utcNow,
        Func<SessionInfo, bool>? isExcluded = null)
        => Playing(sessions, userId, utcNow, isExcluded)
            .Select(StreamKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the network each playing stream of the user comes from (see
    /// <see cref="ClientNetwork"/>), by stream key. Streams with an unknown network are left out;
    /// with several sessions on one key, the last one that checked in wins.
    /// </summary>
    /// <param name="sessions">All server sessions.</param>
    /// <param name="userId">The user.</param>
    /// <param name="utcNow">Current UTC time.</param>
    /// <param name="isExcluded">Optional filter for sessions that must not count (devices the limiter just stopped).</param>
    /// <returns>The networks by stream key (case-insensitive).</returns>
    public static IReadOnlyDictionary<string, string> GetPlayingNetworks(
        IEnumerable<SessionInfo> sessions,
        Guid userId,
        DateTime utcNow,
        Func<SessionInfo, bool>? isExcluded = null)
    {
        var networks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in Playing(sessions, userId, utcNow, isExcluded).OrderBy(s => s.LastPlaybackCheckIn))
        {
            var network = ClientNetwork.FromEndPoint(session.RemoteEndPoint);
            if (network is not null)
            {
                networks[StreamKey(session)] = network;
            }
        }

        return networks;
    }

    /// <summary>
    /// Gets the key a session counts under: its device id, or its session id when it has none.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <returns>The stream key.</returns>
    public static string StreamKey(SessionInfo session)
        => string.IsNullOrEmpty(session.DeviceId) ? session.Id : session.DeviceId;

    /// <summary>
    /// Gets the user's sessions that count as actively playing.
    /// </summary>
    /// <param name="sessions">All server sessions.</param>
    /// <param name="userId">The user.</param>
    /// <param name="utcNow">Current UTC time.</param>
    /// <returns>The playing sessions.</returns>
    public static IEnumerable<SessionInfo> GetPlayingSessions(IEnumerable<SessionInfo> sessions, Guid userId, DateTime utcNow)
        => Playing(sessions, userId, utcNow, null);

    private static IEnumerable<SessionInfo> Playing(
        IEnumerable<SessionInfo> sessions,
        Guid userId,
        DateTime utcNow,
        Func<SessionInfo, bool>? isExcluded)
    {
        var staleBefore = utcNow - StaleAfter;
        return sessions.Where(s => s.UserId.Equals(userId)
                                   && s.NowPlayingItem is not null
                                   && s.IsActive
                                   && s.LastPlaybackCheckIn >= staleBefore
                                   && (isExcluded is null || !isExcluded(s)));
    }
}
